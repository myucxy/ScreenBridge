using ScreenBridge;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;

var processEntry = System.Diagnostics.Stopwatch.GetTimestamp();
Console.OutputEncoding=Encoding.UTF8;

if (args is ["--gpu-inventory"])
{
    var hardware = HostGpuPolicy.Read();
    foreach (var a in hardware) Console.WriteLine($"{a.Name} ({a.VendorId}:{a.DeviceId}) {a.DedicatedMiB} MiB {a.Kind}, H.264 MFT={a.HasHardwareEncoder}, unique={a.UniqueName}");
    Console.WriteLine($"Auto = {HostGpuPolicy.Resolve("auto", hardware) ?? "driver default"}");
    return;
}

if (args is ["--gpu-policy"])
{
    TestGpuPolicy();
    TestGpuMaintenance();
    return;
}

if (args is ["--connect-preparation"])
{
    await TestConnectPreparation();
    return;
}

if (args is ["--hold-test-display-session", var sessionTestId] && Guid.TryParseExact(sessionTestId, "N", out _))
{
    var name = @"Global\ScreenBridgeConnectTest-" + sessionTestId;
    using var session = DisplayMaintenance.TryEnter(name, name + "-maintenance");
    Console.WriteLine(session != null ? "ready" : "failed");
    await Console.In.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(30));
    return;
}

static async Task TestConnectPreparation()
{
    var originalLanguage = UiLanguage.Current;
    var custom = new Mode(960,1080,60);
    var second = new Mode(1280,1440,45);
    Mode[] desired = [new(1920,1080,60), custom, second, custom];
    Mode[] Missing(Mode[] modes) => MainWindow.MissingVirtualModes(modes, [new(1920,1080,59)]);
    var ready = WindowsDisplay.DriverState.Ready;
    var activated = false;
    var requests = new List<ConnectDisplayPreparation>();
    var authorization = new ConnectDisplayAuthorization();
    var starts = 0;
    var idle = true;
    var command = new DesktopCommand("connect-plan");
    Task<DesktopReply> Send(ConnectDisplayPreparation need, bool confirm = false, bool allow = true, Func<bool>? check = null) =>
        MainWindow.DispatchDesktopAction(command with { ConfirmElevation = confirm }, async request =>
        {
            await authorization.RunAsync(need, allow, request.ConfirmElevation, _ => Task.FromResult(check?.Invoke() ?? idle),
                setup => { requests.Add(setup); return Task.CompletedTask; }, CancellationToken.None);
            starts++;
            return new DesktopReply();
        });
    async Task Busy(ConnectDisplayPreparation need, bool confirm, Func<bool>? check = null)
    {
        try { await Send(need, confirm, check: check); throw new Exception("Busy connect returned a prompt or started streaming"); }
        catch (InvalidOperationException error) when (error.Message == DisplayMaintenance.DisconnectMessage) { }
    }
    try
    {
        Require(JsonSerializer.Deserialize<DesktopCommand>("{\"Action\":\"connect\"}") is { ConfirmElevation:false } &&
            JsonSerializer.Deserialize<DesktopReply>("{}")?.ElevationPrompt == null, "Old IPC requests must not authorize setup");
        foreach (var action in new[] { "connect", "connect-plan", "connect-default", "connect-device", "region-connect", "retry-output",
            "settings-apply-gpu", "list", "config-resume", "refresh-all", "region-release" })
        {
            await MainWindow.DispatchDesktopAction(new(action, ConfirmElevation:true), request =>
            {
                Require(request.ConfirmElevation == (action is "connect" or "connect-plan" or "connect-default" or "connect-device" or "region-connect" or "retry-output"),
                    "Only interactive connections can authorize setup");
                return Task.FromResult(new DesktopReply());
            });
        }
        Require(ConnectDisplayPreparation.Inspect(ready, 2, [], () => true, () => throw new Exception("Capacity read before attachment"), Missing) == null,
            "Attached displays must not require maintenance");
        var capacity = ConnectDisplayPreparation.Inspect(ready, 2, [], () => { activated=true; return false; },
            () => activated ? 1 : throw new Exception("Did not try existing paths first"), Missing)!;
        Require(ConnectDisplayPreparation.Inspect(ready, 2, desired, () => false, () => 2,
            _ => throw new Exception("Queried modes on unattached displays")) == null,
            "An activation delay is not insufficient capacity or missing modes");
        var modes = ConnectDisplayPreparation.Inspect(ready, 2, desired, () => true, () => 2, Missing)!;
        var enable = ConnectDisplayPreparation.Inspect(WindowsDisplay.DriverState.Disabled, 1, [custom],
            () => throw new Exception("Disabled adapter activated"), () => 1, Missing)!;
        var install = ConnectDisplayPreparation.Inspect(WindowsDisplay.DriverState.Missing, 1, [],
            () => throw new Exception("Missing adapter activated"), () => 0, Missing)!;
        Require(modes.Missing.SequenceEqual([custom,second]) && enable.Missing.SequenceEqual([custom]), "Exact mode filtering or enable preparation failed");
        foreach (var language in new[] { "zh-CN", "en" })
        {
            UiLanguage.Current = language;
            foreach (var (need, reason) in new[] { (enable,"enable"), (install,"install"), (capacity,"capacity"), (modes,"modes") })
            {
                idle = true;
                var reply = await Send(need);
                var prompt = reply.ElevationPrompt ?? throw new Exception("Missing confirmation");
                Require(reply == new DesktopReply(ElevationPrompt:prompt) && prompt.Reason == reason && prompt.Title.Length > 0 &&
                    prompt.ConfirmText == (language == "en" ? "Authorize and continue" : "授权并继续") && prompt.Message.Contains("UAC") &&
                    prompt.Message.Contains(language == "en" ? "reconnect" : "重连") &&
                    JsonSerializer.Deserialize<DesktopReply>(JsonSerializer.Serialize(reply)) == reply, "Elevation prompt protocol or translation failed");
                if (reason == "modes") Require(prompt.Message.Contains("960 × 1080 @ 60 Hz") && prompt.Message.Contains("1280 × 1440 @ 45 Hz") &&
                    !prompt.Message.Contains("1920"), "Missing or spurious exact modes");
                if (reason == "capacity") Require(prompt.Message.Contains('2'), "Capacity prompt omitted count");
                idle = false; // A stream appeared while the user was reading the dialog.
                foreach (var confirm in new[] { false,true })
                {
                    await Busy(need, confirm);
                    try { await Send(need, confirm, allow:false, check:() => true); throw new Exception("Background setup allowed"); }
                    catch (InvalidOperationException error) when (error.Message == DriverSetup.PreparationRequired().Message) { }
                }
                Require(requests.Count == 0 && starts == 0, "Unconfirmed, background or busy preparation had side effects");
            }
        }
        var id = Guid.NewGuid().ToString("N");
        var name = @"Global\ScreenBridgeConnectTest-" + id;
        bool CrossProcessIdle() { using var guard = DisplayMaintenance.TryEnter(name + "-maintenance", name); return guard != null; }
        var start = new System.Diagnostics.ProcessStartInfo(Environment.ProcessPath!)
            { UseShellExecute=false, RedirectStandardOutput=true, RedirectStandardInput=true, CreateNoWindow=true };
        if (Path.GetFileNameWithoutExtension(start.FileName).Equals("dotnet",StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(System.Reflection.Assembly.GetExecutingAssembly().Location);
        start.ArgumentList.Add("--hold-test-display-session");
        start.ArgumentList.Add(id);
        using (var child = System.Diagnostics.Process.Start(start)!)
        {
            try
            {
                Require(await child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10)) == "ready", "Test session did not start");
                await Busy(modes, false, CrossProcessIdle);
                await Busy(capacity, true, CrossProcessIdle);
            }
            finally { child.StandardInput.Close(); await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10)); }
        }
        Require(requests.Count == 0 && starts == 0 && CrossProcessIdle(), "Cross-process guard failed or leaked");
        idle = true;
        await Send(modes);
        try { await Send(install, confirm:true); throw new Exception("Mode approval permitted driver installation"); }
        catch (InvalidOperationException error) when (error.Message.Contains("changed")) { }
        foreach (var need in new[] { install,enable,capacity,modes })
        {
            await Send(need);
            await Send(need, confirm:true);
            try { await Send(need, confirm:true); throw new Exception("Authorization was reusable"); }
            catch (InvalidOperationException error) when (error.Message.Contains("changed")) { }
        }
        Require(requests.SequenceEqual([install,enable,capacity,modes]) && starts == 4, "Authorized setup must run once before connecting");

        const string gpuXml = "<gpu><friendlyname>Intel(R) UHD Graphics 620</friendlyname></gpu>";
        var document = XDocument.Parse($"<vdd_settings><monitors><count>1</count></monitors>{gpuXml}<resolutions/></vdd_settings>",LoadOptions.PreserveWhitespace);
        var gpu = document.Root!.Element("gpu")!;
        VirtualDisplaySetup.Apply(document, 2, modes.Missing);
        VirtualDisplaySetup.Apply(document, 1, [custom]);
        Require(ReferenceEquals(document.Root.Elements("gpu").Single(), gpu) && gpu.ToString(SaveOptions.DisableFormatting) == gpuXml &&
            (int?)document.Descendants("count").Single() == 2 && document.Descendants("resolution").Count() == 3,
            "Display preparation changed the render GPU or lost capacity/modes");
        Console.WriteLine("Passed: Connect install/enable/capacity/modes, zh/en IPC, confirmation replay, busy and cross-process guards, silent recovery and GPU preservation.");
    }
    finally { UiLanguage.Current = originalLanguage; }
}

static void TestGpuPolicy()
{
    const string intel = "Intel(R) UHD Graphics 620", amd = "Radeon (TM) 535";
    static DxgiInventory.Adapter Gpu(string name, string vendor, string device, ulong memory, string luid = "1") =>
        new() { Name = name, VendorId = vendor, DeviceId = device, DedicatedMiB = memory, Luid = luid };
    var uhd = Gpu(intel,"8086","3EA0",128);
    var radeon = Gpu(amd,"1002","6900",2038);
    var mx = Gpu("MX250","10DE","1D13",2048);
    var rtx = Gpu("RTX","10DE","1234",8192);
    var apu = Gpu("AMD APU","1002","1111",512);
    var arc = Gpu("Arc","8086","2222",4096);
    var rx = Gpu("RX","1002","3333",4096);
    var software = Gpu("Software","1414","008C",16384);
    software.Software = true;
    var duplicate = Gpu(intel, "8086", "3EA0",128,"2");
    var inventory = HostGpuPolicy.Classify([uhd, duplicate, radeon, software], ["8086", "1414"]);
    Require(inventory is [{ Name:intel, Kind:HostGpuKind.Integrated, UniqueName:true, HasHardwareEncoder:true },
        { Name:amd, Kind:HostGpuKind.Discrete, UniqueName:true, HasHardwareEncoder:false }], "Duplicate LUID, software or vendor matching error");
    Require(HostGpuPolicy.RecommendAutoRenderGpu(inventory)?.Name == intel && HostGpuPolicy.Resolve("discrete", inventory) == amd &&
        HostGpuPolicy.FreshInstallPreference(inventory) == intel, "Radeon 535 must yield to Quick Sync unless explicitly requested");
    var both = HostGpuPolicy.Classify([uhd,rtx], ["8086","10de"]);
    Require(HostGpuPolicy.Resolve("auto", both) == rtx.Name && HostGpuPolicy.Resolve("integrated", both) == intel &&
        HostGpuPolicy.Resolve("discrete", both) == rtx.Name && HostGpuPolicy.Resolve("default", both) == null &&
        HostGpuPolicy.FreshInstallPreference(both) == null, "Manual integrated override or normal discrete default failed");
    Require(HostGpuPolicy.Resolve("auto", HostGpuPolicy.Classify([mx,uhd], ["8086"])) == intel &&
        HostGpuPolicy.Resolve("auto", HostGpuPolicy.Classify([uhd,rtx], [])) == null && HostGpuPolicy.Resolve("auto", []) == null,
        "Missing hardware encoder must fall back to integrated or driver default");
    foreach (var single in new[] { uhd, rtx, arc, rx, apu })
    {
        var one = HostGpuPolicy.Classify([single], [single.VendorId]);
        Require(HostGpuPolicy.Resolve("auto", one) == single.Name && HostGpuPolicy.FreshInstallPreference(one) == null &&
            one.Single().Kind == (single == apu || single == uhd ? HostGpuKind.Integrated : HostGpuKind.Discrete), "Single GPU classification or seeding failed");
    }
    var boundary = HostGpuPolicy.Classify([Gpu("NVIDIA","10de","0011",64),Gpu("AMD","1002","1111",513),Gpu("Intel","8086","2222",512)], []);
    Require(boundary.Select(g => g.Kind).SequenceEqual([HostGpuKind.Discrete,HostGpuKind.Discrete,HostGpuKind.Integrated]), "512 MiB boundary or NVIDIA classification failed");
    var multiple = HostGpuPolicy.Classify([apu,uhd,rtx,rx,arc], ["8086","1002"]);
    var tied = HostGpuPolicy.Classify([rx,arc], ["8086"]);
    Require(HostGpuPolicy.FreshInstallPreference(tied) == null && HostGpuPolicy.FreshInstallPreference(tied.Reverse().ToArray()) == null,
        "Equal max VRAM must not depend on enumeration order when seeding");
    Require(HostGpuPolicy.Resolve("auto", multiple) == "Arc" && HostGpuPolicy.Resolve("discrete", multiple.Reverse().ToArray()) == "Arc" &&
        HostGpuPolicy.Resolve("integrated", multiple) == apu.Name && HostGpuPolicy.Resolve("integrated", HostGpuPolicy.Classify([apu,uhd], ["8086"])) == intel &&
        HostGpuPolicy.Resolve("auto", HostGpuPolicy.Classify([arc,rtx,rx], ["10DE","1002","8086"])) == rtx.Name, "GPU ranking must prefer hardware, then VRAM and stable names");
    var ambiguous = HostGpuPolicy.Classify([uhd, Gpu(intel.ToLowerInvariant(), "8086", "FFFF", 4096)], ["8086"]);
    Require(ambiguous.Length == 2 && ambiguous.All(a => !a.UniqueName) && HostGpuPolicy.Resolve("auto", ambiguous) == null &&
        HostGpuPolicy.Resolve("integrated", ambiguous) == null, "A case-insensitive name collision must not select a device");
    var invalid = HostGpuPolicy.Classify([Gpu(" Intel ","8086","3EA0",128),Gpu("GPU\u0001","10DE","2222",4096)], ["8086","10DE"]);
    Require(invalid.All(a => a.UniqueName && !a.Selectable) && HostGpuPolicy.RecommendAutoRenderGpu(invalid) == null &&
        HostGpuPolicy.Resolve("discrete", invalid) == null && HostGpuPolicy.FreshInstallPreference(invalid) == null,
        "Invalid DXGI names must be excluded before recommendation or selection");
    uhd.Outputs.Add("DISPLAY43");
    Require(WindowsDisplay.OutputOwner([duplicate,uhd], "display43") == intel, "Ownership lost during LUID deduplication");
    duplicate.Outputs.Add("DISPLAY43");
    Require(WindowsDisplay.OutputOwner([duplicate,uhd], "DISPLAY43") == null, "Ambiguous output must remain unknown");
    Require(HardwareEncoders.VendorId("VEN_8086") == "8086" && HardwareEncoders.VendorId("ven_10de") == "10DE" &&
        HardwareEncoders.VendorId("VEN_1002") == "1002" && new string?[] { null,"8086","VEN_1G02","VEN_80860"," VEN_8086" }.All(v => HardwareEncoders.VendorId(v) == null),
        "Invalid hardware vendor attribute parsing");
    Require(MainWindow.ResolveConfirmedGpu("integrated", intel, both) == intel && MainWindow.ResolveConfirmedGpu("default", null, both) == null,
        "PC-local confirmed selection lost");
    foreach (var (mode, expected) in new (string,string?)[] { ("auto", intel), ("default", intel), ("integrated", null), ("discrete", amd) })
    {
        try { MainWindow.ResolveConfirmedGpu(mode, expected, both); throw new Exception("Stale or invalid confirmation accepted"); }
        catch (InvalidOperationException) { }
    }
    var command = new DesktopCommand("settings-apply-gpu", Name:"auto", Value:true, ExpectedGpu:rtx.Name);
    Require(JsonSerializer.Deserialize<DesktopCommand>(JsonSerializer.Serialize(command)) == command && DesktopCommandTimeout.Seconds(command.Action) >= 95,
        "GPU confirmation did not survive IPC or maintenance timeout too short");
    Console.WriteLine("Passed: render GPU classification, H.264 vendor matching, LUID deduplication, ambiguous names, auto/manual ranking, setup seed and IPC confirmation.");
}

static void TestGpuMaintenance()
{
    const string original = "<vdd_settings><monitors><count>5</count></monitors><global><other/></global><resolutions><resolution><width>1920</width><height>1080</height><refresh_rate>60</refresh_rate></resolution></resolutions></vdd_settings>";
    var document = XDocument.Parse(original);
    var root = document.Root!;
    VirtualDisplaySetup.ApplyGpuPreference(document, "Intel & GPU <1>");
    Require(XDocument.Parse(document.ToString()).Root!.Element("gpu")?.Element("friendlyname")?.Value == "Intel & GPU <1>", "XML escape or add failed");
    VirtualDisplaySetup.ApplyGpuPreference(document, "Radeon");
    Require(root.Elements("gpu").Single().Element("friendlyname")?.Value == "Radeon", "GPU update failed");
    root.Add(new XElement("gpu"), new XElement("gpu", new XElement("friendlyname", "duplicate")));
    VirtualDisplaySetup.ApplyGpuPreference(document, new string('x',128));
    Require(root.Elements("gpu").Single().Element("friendlyname")?.Value.Length == 128, "Duplicate GPU entries or boundary length failed");
    foreach (var bad in new[] { "", " ", " padded", "trailing ", "\u3000name", "x\ty", "x\ny", "x\0", "x\u007f", new string('x',129) })
    {
        var before = document.ToString();
        try { VirtualDisplaySetup.ApplyGpuPreference(document,bad); throw new Exception("Invalid GPU name accepted"); }
        catch (ArgumentException) { }
        Require(document.ToString() == before, "Validation mutated existing GPU preference");
    }
    VirtualDisplaySetup.ApplyGpuPreference(document, null);
    VirtualDisplaySetup.ApplyGpuPreference(document, null);
    Require(XNode.DeepEquals(XDocument.Parse(original), document), "Default must remove only GPU elements and preserve modes and monitors");
    try { VirtualDisplaySetup.ApplyGpuPreference(XDocument.Parse("<other/>"), null); throw new Exception("Unexpected driver document accepted"); }
    catch (InvalidDataException) { }
    Require(VirtualDisplaySetup.CheckedSettingsPath("relative") == null && VirtualDisplaySetup.CheckedSettingsPath(@"\\server\share") == null, "Non-local configuration allowed");
    var folder = Directory.CreateTempSubdirectory("screenbridge-gpu-transaction-");
    try
    {
        var path = Path.Combine(folder.FullName, "vdd_settings.xml");
        File.WriteAllText(path, original);
        VirtualDisplaySetup.ApplyGpuPreference(document, "Test GPU");
        int restores = 0;
        bool Restore() { restores++; return File.ReadAllText(path) == original; }
        foreach (var result in new[] { 1460, 3010, VirtualDisplaySetup.DeviceChanged, -1 })
        {
            var exit = VirtualDisplaySetup.ReplaceAndApply(path, document, () => result < 0 ? throw WindowsDisplay.PrimaryUnavailable() : result,
                Restore, gpuOnly:true);
            Require(exit == VirtualDisplaySetup.GpuFailed && File.ReadAllText(path) == original, "Restart/primary failure must restore exact XML before rollback");
        }
        Require(restores == 4 && VirtualDisplaySetup.ReplaceAndApply(path, document, () => 13, () => false, gpuOnly:true) == VirtualDisplaySetup.GpuRestoreFailed,
            "Rollback failure must be distinguished");
        Require(VirtualDisplaySetup.ReplaceAndApply(path, document, () => 0, Restore, gpuOnly:true) == 0 && restores == 4 &&
            WindowsDisplay.ReadGpuPreference(path) == "Test GPU" && folder.GetFiles("*.bak").Length == 5 && folder.GetFiles("*.bak").All(b => File.ReadAllText(b.FullName) == original) &&
            folder.GetFiles("*.tmp").Length == 0, "Successful transaction did not preserve backups or remove temporary data");
    }
    finally { folder.Delete(true); }

    var panel = new DisplayInfo("DP-1", 0, 0, new Mode(1920,1080,60), []);
    var idle = new BoxStatus("id", 1, "paused", panel, null, null, null, true, null, null);
    Require(MainWindow.CanChangeGpu(false,false,false,[idle]) && !MainWindow.CanChangeGpu(true,false,false,[]) &&
        !MainWindow.CanChangeGpu(false,true,false,[]) && !MainWindow.CanChangeGpu(false,false,true,[]) &&
        !MainWindow.CanChangeGpu(false,false,false,[idle with { StreamProfile = Profiles.Baseline }]), "Active stream, legacy or lease gate failed");
    foreach (var state in new[] { "streaming", "placing", "starting", "rendering_unverified", "in_use", "video_pairing" })
        Require(!MainWindow.CanChangeGpu(false,false,false,[idle, idle with { Outputs=[new("DP-1",state)] }]), "A secondary receiver bypassed the idle gate");
    foreach (var usage in new[] { "owned", "shared", "busy" })
        Require(!MainWindow.CanChangeGpu(false,false,false,[idle with { Usage=usage }]), "A live lease bypassed the idle gate");
    Require(!MainWindow.CanChangeGpu(false,false,false,[idle with { Outputs=[new("DP-1","paused",Profiles.Baseline)] }]),
        "An output retaining a stream profile bypassed the idle gate");
    var sessions = @"Global\ScreenBridgeTest-" + Guid.NewGuid().ToString("N");
    var maintenance = sessions + "-maintenance";
    using (var first = DisplayMaintenance.TryEnter(sessions, maintenance))
    using (var second = DisplayMaintenance.TryEnter(sessions, maintenance))
    {
        Require(first != null && second != null && DisplayMaintenance.TryEnter(maintenance, sessions) == null, "Maintenance admitted while streaming");
        first!.Dispose();
        Require(DisplayMaintenance.TryEnter(maintenance, sessions) == null, "One stream disconnect released a second stream's guard");
    }
    using (var writer = DisplayMaintenance.TryEnter(maintenance, sessions))
        Require(writer != null && DisplayMaintenance.TryEnter(sessions, maintenance) == null, "Session admitted during driver maintenance");
    var pending = sessions + "-uac";
    var paths = sessions + "-paths";
    using (var attachment = DisplayMaintenance.TryEnter(paths,maintenance,pending))
        Require(attachment != null && DisplayMaintenance.TryEnter(maintenance,sessions,paths) == null &&
            DisplayMaintenance.TryEnter(pending,sessions,paths) == null, "Path activation did not exclude setup");
    using (var standalone = DisplayMaintenance.TryEnter(maintenance,sessions,paths))
        Require(standalone != null && DisplayMaintenance.TryEnter(pending,true,sessions,paths,maintenance) == null,
            "A standalone maintenance writer did not block UAC");
    using (var approval = DisplayMaintenance.TryEnter(pending,true,sessions,paths,maintenance))
    using (var helper = DisplayMaintenance.TryEnter(maintenance,sessions,paths))
        Require(approval != null && helper != null && DisplayMaintenance.TryEnter(pending,true,sessions,paths) == null &&
            DisplayMaintenance.TryEnter(sessions,maintenance,pending) == null &&
            DisplayMaintenance.TryEnter(paths,maintenance,pending) == null, "Session or path activation raced UAC");
    Console.WriteLine("Passed: GPU XML validation, preserved display modes, backup, simulated restart and physical primary rollback, active stream and lease guards.");
}

if (args is ["--host-capture-diagnostics"])
{
    await TestHostCaptureDiagnostics();
    return;
}

static async Task TestHostCaptureDiagnostics()
{
    const string name = "Wyse-test";
    const string start = "[2026-12-13 22:00:33.738]: Info: config: 'sunshine_name' = Wyse-test\n";
    const string other = "Info: config: 'sunshine_name' = Wyse-test-old\n";
    const string intel = "Device Description : Intel(R) UHD Graphics 620\nDevice Vendor ID   : 0x00008086\n";
    const string qsv = "[2026-12-13 22:00:43.412]: Info: Found H.264 encoder: h264_qsv [quicksync]\n";
    const string software = "Info: Found H.264 encoder: libx264 [software]\n";
    static HostCaptureDiagnostics? Parse(string text, ManagedCapture.VideoStartup expected = ManagedCapture.VideoStartup.Ready)
    {
        var result = ManagedCapture.ReadVideoStartup(new StringReader(text), name, out var capture);
        Require(result == expected && (result == ManagedCapture.VideoStartup.Ready || capture == null), "Unexpected readiness or diagnostics");
        return capture;
    }
    var hardware = Parse(start + intel + qsv + "Info: Found HEVC encoder: hevc_qsv [quicksync]\nInfo: Found AV1 encoder: av1_qsv [quicksync]\n");
    Require(hardware == new HostCaptureDiagnostics("h264_qsv", "Intel(R) UHD Graphics 620", false, "VRAM", "0x00008086", "hevc_qsv", "av1_qsv"),
        "QSV selection or optional codecs missing");
    foreach (var (encoder, driver, gpu) in new[] { ("h264_nvenc", "nvenc", "NVIDIA RTX"), ("h264_amf", "amdvce", "AMD Radeon"),
        ("h264_amf", "amf", "AMD Radeon"), ("h264_mf", "mediafoundation", "Qualcomm") })
    {
        var result = Parse(start + $"Device Description : {gpu}\nInfo: Found H.264 encoder: {encoder} [{driver}]\nInfo: Found HEVC encoder: hevc_qsv [quicksync]\n");
        Require(result == new HostCaptureDiagnostics(encoder, gpu, false, "VRAM"), $"Invalid {driver} path or mixed codec backends");
    }
    var fallback = Parse(start + intel + "Info: Creating encoder [h264_amf]\nInfo: Trying encoder [software]\n" +
        "Device Description : Radeon (TM) 535\nDevice Vendor ID   : 0x00001002\n" + software + intel);
    Require(fallback == new HostCaptureDiagnostics("libx264", "Radeon (TM) 535", true, "RAM", "0x00001002"), "Failed probe or later device overwrote software selection");
    Require(Parse(other + intel + qsv + start + software) is { SoftwareFallback:true, Adapter:null, VendorId:null } &&
        Parse(start + intel + qsv + start + software) is { SoftwareFallback:true, Adapter:null } &&
        Parse(start + intel + "Info: Trying encoder [software]\n" + software) is { Adapter:null } &&
        Parse(start + "Device Description : \nDevice Vendor ID : invalid\n" + qsv) is { Adapter:null, VendorId:null }, "Stale adapter escaped a worker or probe boundary");
    const string custom = "Found H.264 encoder: custom_enc [custom]\n";
    Require(Parse(start + custom) == null && Parse(start + intel + qsv + custom + "Found HEVC encoder: hevc_qsv [quicksync]") == null &&
        Parse(start + "Found H.264 encoder: Custom-Enc.2 [Vendor-beta]") == null &&
        Parse(start + "Found H.264 encoder: libx264 [nvenc]") == null,
        "An unknown encoder pair must be ready without publishing or retaining host diagnostics");
    foreach (var partial in new[] { "", intel + qsv, other + qsv, start + intel + other + software, start + qsv + other,
        start + qsv + start, start + qsv + "Info: Sunshine version: new\n", start + "Info: Creating encoder [h264_qsv]",
        start + "Found H.264 encoder:", start + "Info: Found H.264 encoder: h264_qsv [quick",
        start + "Found HEVC encoder: hevc_nvenc [nvenc]", start + "noise Found H.264 encoder: libx264 [software]" })
        Parse(partial, ManagedCapture.VideoStartup.Pending);
    Parse(start + "DuplicateOutput 0x887A0022\n" + other + start + "Video failed to find working encoder", ManagedCapture.VideoStartup.EncoderUnavailable);

    var local = new DesktopOutput("DP1", "streaming", null, false);
    foreach (var state in new[] { "streaming", "rendering_unverified", "starting", "placing" })
    foreach (var online in new[] { false, true })
    foreach (var owned in new[] { false, true })
    foreach (var occupied in new[] { false, true })
    {
        var output = local with { State=state, Local=owned, Occupied=occupied };
        var allowed = online && owned && !occupied;
        var projected = output.WithCapture(online, hardware);
        Require(JsonSerializer.Deserialize<DesktopOutput>(JsonSerializer.Serialize(projected)) == projected &&
            projected.HostCapture == (allowed ? hardware : null) && (output with { HostCapture=hardware }).VisibleCapture(online) == projected.HostCapture,
            "Desktop IPC or receiver visibility gate failed");
    }
    foreach (var state in new[] { "stopped", "idle", "waiting_host", "error", "in_use", "paused", "video_pairing", "unknown", "" })
    {
        var stale = local with { State=state, HostCapture=hardware };
        Require(stale.WithCapture(true, fallback).HostCapture == null && stale.VisibleCapture(true) == null,
            $"Inactive output '{state}' exposed host capture diagnostics");
    }
    Require(JsonSerializer.Deserialize<DesktopOutput>("""{"Connector":"DP1","State":"streaming","Occupied":false}""")?.HostCapture == null,
        "Pre-diagnostics output exposed a capture");
    var legacy = new DesktopReceiver("192.0.2.1", "test", null, "linux", true, false, [], [], null, Online:true,
        LegacyOutput:local.WithCapture(true, fallback));
    Require(legacy.CaptureFor(null) == fallback && legacy.CaptureFor("DP1") == fallback && legacy.CaptureFor("DP2") == null &&
        (legacy with { Online=false }).CaptureFor(null) == null && (legacy with { Outputs=[local with { Occupied=true }] }).CaptureFor(null) == null,
        "Legacy host diagnostics crossed a connector or offline boundary");
    var folder = Directory.CreateTempSubdirectory("screenbridge-host-diag-");
    try
    {
        var path = Path.Combine(folder.FullName, "sunshine.log");
        using var capture = new ManagedCapture(folder.FullName);
        File.WriteAllText(path, start + intel + qsv);
        Require(capture.CheckVideoStartup(path, name, 0) == ManagedCapture.VideoStartup.Ready, "Startup was not cached");
        File.Delete(path);
        Require(capture.Diagnostics is { Encoder:"h264_qsv", CapturePath:"VRAM" }, "Polling reopened the log");
        File.WriteAllText(path, start + custom);
        Require(capture.CheckVideoStartup(path, name, 0) == ManagedCapture.VideoStartup.Ready && capture.Diagnostics == null,
            "A valid custom encoder blocked startup or preserved cached QSV diagnostics");
        capture.Stop();
        File.WriteAllText(path, start + software);
        Require(capture.Diagnostics == null && capture.CheckVideoStartup(path, name, 0) == ManagedCapture.VideoStartup.Pending && capture.Diagnostics == null,
            "Stopped worker republished late diagnostics");
        capture.CheckVideoStartup(path, name, 1, timedOut:true);
        Require(capture.Diagnostics == null, "Timeout error classification published diagnostics without a successful handshake");
        Require(capture.CheckVideoStartup(path, name, 1) == ManagedCapture.VideoStartup.Ready && capture.Diagnostics is { SoftwareFallback:true }, "Restart did not replace capture");
        await capture.StopAsync();
        Require(capture.Diagnostics == null, "Async stop retained capture");
        var xml = Path.Combine(folder.FullName, "vdd_settings.xml");
        Require(WindowsDisplay.ReadGpuPreference(xml) == null && !File.Exists(xml), "Missing GPU preference created a file");
        foreach (var (input, expected) in new (string, string?)[] {
            ("<vdd_settings/>", null), ("<vdd_settings><gpu><friendlyname> </friendlyname></gpu></vdd_settings>", null),
            ("<vdd_settings><gpu><friendlyname>Intel(R) UHD Graphics 620</friendlyname></gpu></vdd_settings>", "Intel(R) UHD Graphics 620"),
            ("<vdd_settings><gpu><friendlyname>default</friendlyname></gpu></vdd_settings>", "default"),
            ("<vdd_settings><gpu><friendlyname> default </friendlyname></gpu></vdd_settings>", " default "),
            ("<vdd_settings><gpu><friendlyname>broken", null), ("<vdd_settings><friendlyname>wrong path</friendlyname></vdd_settings>", null),
            ("<!DOCTYPE vdd_settings [<!ENTITY gpu 'forbidden'>]><vdd_settings><gpu><friendlyname>&gpu;</friendlyname></gpu></vdd_settings>", null) })
        {
            File.WriteAllText(xml, input);
            Require(WindowsDisplay.ReadGpuPreference(xml) == expected && File.ReadAllText(xml) == input, "GPU preference read changed or misclassified XML");
        }
    }
    finally { folder.Delete(recursive:true); }
    Console.WriteLine("Passed: host encoder selection, memory paths, worker isolation, cached lifetime, gated desktop IPC, legacy output and read-only GPU preference.");
}

if(args is ["--streaming-performance"])
{
    TestStreamingPerformance();
    return;
}

static void TestStreamingPerformance()
{
    var perfDir = Directory.CreateTempSubdirectory("screenbridge-perf-");
    try
    {
        Require(StreamingPerformanceStore.Read(perfDir.FullName) == StreamingPerformanceMode.Balanced, "Default performance mode must be Balanced");
        var privacyFile = Path.Combine(perfDir.FullName, "privacy-screen-cover.txt");
        Require(StreamingPerformanceStore.ReadPrivacyScreenCover(perfDir.FullName), "Privacy cover must default on");
        File.WriteAllText(privacyFile, "broken");
        Require(StreamingPerformanceStore.ReadPrivacyScreenCover(perfDir.FullName), "Invalid privacy preference must default on");
        StreamingPerformanceStore.SavePrivacyScreenCover(perfDir.FullName, false);
        Require(!StreamingPerformanceStore.ReadPrivacyScreenCover(perfDir.FullName) && File.ReadAllText(privacyFile) == "false",
            "Disabling privacy cover must invalidate the cached default");
        StreamingPerformanceStore.SavePrivacyScreenCover(perfDir.FullName, true);
        Require(StreamingPerformanceStore.ReadPrivacyScreenCover(perfDir.FullName) && File.ReadAllText(privacyFile) == "true",
            "Enabling privacy cover must persist immediately");
        File.WriteAllText(privacyFile, "  FaLsE\r\n");
        File.SetLastWriteTimeUtc(privacyFile, DateTime.UtcNow.AddMinutes(-1));
        Require(!StreamingPerformanceStore.ReadPrivacyScreenCover(perfDir.FullName), "External privacy preference changes were not reloaded");
        Require(JsonSerializer.Deserialize<DesktopSettings>("{}") is { PrivacyScreenCover: true } &&
            JsonSerializer.Deserialize<DesktopSettings>("""{"PrivacyScreenCover":false}""") is { PrivacyScreenCover: false },
            "Desktop settings must default to enabled for old snapshots and honor explicit opt-out");
        Require(!StreamingPerformanceStore.ReadOverlay(perfDir.FullName), "Overlay must default off");
        File.WriteAllText(Path.Combine(perfDir.FullName, "performance-overlay.txt"), "broken");
        Require(!StreamingPerformanceStore.ReadOverlay(perfDir.FullName), "Invalid overlay value must default off");
        StreamingPerformanceStore.SaveOverlay(perfDir.FullName, true);
        Require(StreamingPerformanceStore.ReadOverlay(perfDir.FullName), "Overlay preference did not persist");
        var wire = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
        var oldBox = JsonSerializer.Deserialize<BoxInfo>("""{"quality_modes":true}""", wire)!;
        var newBox = JsonSerializer.Deserialize<BoxInfo>("""{"performance_overlay":true}""", wire)!;
        var calls = 0;
        using var lifetime = new CancellationTokenSource();
        Task<BoxInfo> Info(CancellationToken token)
        {
            Require(token == lifetime.Token, "Overlay probe lost batch cancellation");
            return Task.FromResult(Interlocked.Increment(ref calls) == 1 ? newBox : oldBox);
        }
        var batch = MultiDisplay.OverlayForBatch(perfDir.FullName, Info, lifetime.Token);
        Require(calls == 0, "A poll with no applies must not fetch receiver capabilities");
        Parallel.For(0, 8, _ => Require(batch.Value.GetAwaiter().GetResult(), "Parallel applies did not share the capability snapshot"));
        Require(calls == 1 && !MultiDisplay.OverlayForBatch(perfDir.FullName, Info, lifetime.Token).Value.GetAwaiter().GetResult() && calls == 2,
            "Retry batches must independently check for a receiver downgrade");
        foreach (var box in new BoxInfo?[] { null, oldBox, newBox })
        foreach (var enabled in new[] { false, true })
        {
            var stream = (Profiles.Baseline with { PerformanceOverlay = true }).ForReceiver(box, enabled);
            var json = JsonSerializer.SerializeToElement(stream, wire);
            var sent = json.TryGetProperty("performance_overlay", out var overlay);
            Require(sent == (enabled && box == newBox) && (!sent || overlay.GetBoolean()), "Only send an opted-in, supported overlay");
        }
        var live = JsonSerializer.Deserialize<OutputStatus>("""{"connector":"DP1","state":"streaming","codec":"AV1","decoder":"vaapi","connect_ms":234,"stats":{"received_fps":60,"decoded_fps":59.9,"rendered_fps":57,"network_dropped":3,"pacer_dropped":2,"avg_decode_ms":2.5,"avg_render_ms":1.5}}""", wire);
        Require(live is { Codec:"AV1", Decoder:"vaapi", ConnectMs:234, Stats:{ReceivedFps:60, DecodedFps:59.9, RenderedFps:57, NetworkDropped:3, PacerDropped:2, AvgDecodeMs:2.5, AvgRenderMs:1.5} }, "Live stats wire format mismatch");
        var status = new BoxStatus("mock", 1, "streaming", new DisplayInfo("DP1", 0, 0, new Mode(1920,1080,60), []), null, null, null, true, null, "outputs", Outputs:[live!], Usage:"owned");
        static bool Local(string connector) => connector == "DP1";
        Require(MainWindow.HasLiveTelemetry(status, true, Local) &&
            MainWindow.HasLiveTelemetry(status with {Usage=null, Layout="mirror", Outputs=[live! with {State="rendering_unverified"}]}, true, Local),
            "Live local output or legacy mirror should enable fast polling");
        Require(!MainWindow.HasLiveTelemetry(status, false, Local) && !MainWindow.HasLiveTelemetry(status with {Usage="busy"}, true, Local),
            "Offline or foreign receiver retained fast polling");
        foreach (var inactive in new[] { live! with {Occupied=true}, live! with {Connector="DP2"}, live! with {State="starting"}, live! with {Stats=null} })
            Require(!MainWindow.HasLiveTelemetry(status with {Outputs=[inactive]}, true, Local), "Inactive telemetry enabled fast polling");
        var overlayPath = Path.Combine(perfDir.FullName, "performance-overlay.txt");
        File.WriteAllText(overlayPath, "false");
        File.SetLastWriteTimeUtc(overlayPath, DateTime.UtcNow.AddMinutes(-1));
        Require(!StreamingPerformanceStore.ReadOverlay(perfDir.FullName), "Changed overlay file was not reloaded");
        Parallel.For(0, 12, i => StreamingPerformanceStore.SaveOverlay(perfDir.FullName, i % 2 == 0));
        Require(!Directory.EnumerateFiles(perfDir.FullName, "*.pending").Any(), "Concurrent writes left a pending settings file");
        StreamingPerformanceStore.SaveOverlay(perfDir.FullName, false);
        Require(!StreamingPerformanceStore.ReadOverlay(perfDir.FullName), "Overlay could not be disabled");
        Require(!MultiDisplay.OverlayForBatch(perfDir.FullName, Info, lifetime.Token).Value.GetAwaiter().GetResult() && calls == 2,
            "Disabled overlay issued a capability probe");
        StreamingPerformanceStore.Save(perfDir.FullName, StreamingPerformanceMode.LowLatency);
        Require(StreamingPerformanceStore.Read(perfDir.FullName) == StreamingPerformanceMode.LowLatency, "LowLatency mode must persist");
        StreamingPerformanceStore.Save(perfDir.FullName, StreamingPerformanceMode.SharpText);
        Require(StreamingPerformanceStore.Read(perfDir.FullName) == StreamingPerformanceMode.SharpText, "SharpText mode must persist");
        Require(StreamingPerformanceStore.Parse("unknown_value") == StreamingPerformanceMode.Balanced, "Unknown mode must fall back to Balanced");

        foreach (var m in new[] { StreamingPerformanceMode.Balanced, StreamingPerformanceMode.LowLatency, StreamingPerformanceMode.SharpText })
        {
            var cfg = SunshineConfigBuilder.Build(48989, "apps.json", m);
            Require(cfg.Contains("dd_configuration_option = disabled"),"A managed capture must leave display topology under controller ownership");
            Require(cfg.Contains("keep_display_awake = false"), "Managed Sunshine must let Windows control display-off timing");
            Require(cfg.Contains("lan_encryption_mode = 2") && cfg.Contains("wan_encryption_mode = 2"), "Mandatory LAN/WAN encryption must never be disabled");
            Require(cfg.Contains("hevc_mode = 0") && cfg.Contains("av1_mode = 0"), "HEVC and AV1 must both be probed");
            Require(cfg.Split(Environment.NewLine).Contains(m == StreamingPerformanceMode.LowLatency ? "fec_percentage = 5" : "fec_percentage = 20"), "Unexpected FEC setting");
            Require(cfg.Contains("stream_audio = disabled") && cfg.Contains("keyboard = disabled") && cfg.Contains("mouse = disabled"), "Isolated input/audio invariants must hold");
        }
        var llCfg = SunshineConfigBuilder.Build(48989, "apps.json", StreamingPerformanceMode.LowLatency);
        Require(llCfg.Contains("fec_percentage = 5") && llCfg.Contains("nvenc_twopass = disabled") &&
                llCfg.Contains("qsv_preset = veryfast") && llCfg.Contains("amd_quality = speed") &&
                llCfg.Contains("minimum_fps_target = 15"),
            "LowLatency Sunshine config values mismatch");
        var balCfg = SunshineConfigBuilder.Build(48989, "apps.json", StreamingPerformanceMode.Balanced);
        Require(balCfg.Contains("fec_percentage = 20") && llCfg != balCfg && balCfg.Contains("minimum_fps_target = 10") &&
                balCfg.Contains("qsv_preset = medium") && balCfg.Contains("amd_quality = balanced"),
            "Balanced Sunshine config values mismatch");

        var route = new DisplayLayoutPlan.Route("DP1", "edid", Guid.NewGuid(), Profiles.Baseline, 48989);
        Require(MultiDisplay.SameRunningRoute(route, route with { Profile = route.Profile with { PerformanceOverlay = true } }),
            "Changing the overlay preference must not restart a running route");
        var output = new DesktopOutput("DP1", "streaming", null, false, Codec:live!.Codec, Decoder:live.Decoder,
            ConnectMs:live.ConnectMs, Stats:live.Stats, BitrateKbps:20000);
        Require(JsonSerializer.Deserialize<DesktopOutput>(JsonSerializer.Serialize(output)) == output,
            "Desktop IPC must preserve all stream metrics");
    }
    finally { perfDir.Delete(recursive: true); }
    Console.WriteLine("Passed: overlay persistence and gating, stats and desktop IPC, AV1, FEC and mandatory encryption.");
}

if(args is ["--validate-primary-paths"])
{
    Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
    Require(WindowsDisplay.ValidateCurrentPaths(),"Active display paths could not be matched or validated");
    Console.WriteLine("Passed: live display identities, source modes and coordinates (SDC_VALIDATE only).");
    return;
}

if(args is ["--check-display-driver"])
{
    var state=WindowsDisplay.DriverStatus();
    Console.WriteLine($"driver={state} configured={VirtualDisplaySetup.ConfiguredCapacity()} active={WindowsDisplay.FindVirtualDisplays(false).Count}");
    Console.WriteLine(WindowsDisplay.GpuSummary());
    return;
}

if(args is ["--measure-split-ui",var timingFile])
{
    Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
    Application.EnableVisualStyles();
    var mode = new Mode(1920, 1080, 60);
    var display = new DisplayInfo("preview", 0, 0, mode, [mode], Active: true, Primary: true);
    var draft = DisplaySplitPlan.Create(display, 2, 1) with { ColumnWeights = [1, 2] };
    using var editor = new DisplaySplitDialog("192.0.2.10", [display], [draft], 20000, false,
        _ => Task.FromResult<SplitPreview?>(null), Control.DefaultFont, SystemIcons.Application, canApply: true);
    var preview = Children(editor).OfType<SplitLayoutCanvas>().Single();
    var probe = new SplitUiMeasurements(processEntry);
    preview.Paint += (_, _) => probe.Drawn();
    var index = -30;
    using var timer = new System.Windows.Forms.Timer { Interval = 17 };
    timer.Tick += (_, _) =>
    {
        if (index == SplitUiMeasurements.Samples)
        {
            timer.Stop();
            File.WriteAllText(timingFile, probe.Report("WinForms"));
            editor.Close();
            return;
        }
        if (index >= 0)
        {
            if (index == 0) probe.CaptureIdle();
            var weights = SplitUiMeasurements.SampleRatio(index);
            probe.MeasureUpdate(() => editor.OnDividersDragged(true, weights));
        }
        index++;
    };
    editor.Shown += (_, _) => timer.Start();
    Application.Run(editor);
    return;
}

if(args.SequenceEqual(["--dual-output-markers"]))
{
    Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
    var targets=WindowsDisplay.FindVirtualDisplays().OrderBy(target=>target.MonitorId,StringComparer.OrdinalIgnoreCase).ToArray();
    Require(targets.Length==2,"Two active independent virtual displays are required");
    using var context=new ApplicationContext();
    var colors=new[]{Color.Red,Color.Lime};
    var windows=targets.Select((target,index)=>new Form{FormBorderStyle=FormBorderStyle.None,StartPosition=FormStartPosition.Manual,
        Bounds=target.Bounds,TopMost=true,ShowInTaskbar=false,BackColor=colors[index]}).ToArray();
    using var timer=new System.Windows.Forms.Timer{Interval=60_000};
    timer.Tick+=(_,_)=>context.ExitThread();
    try
    {
        foreach(var window in windows)window.Show();
        Console.WriteLine("Two independent marker windows are visible");
        timer.Start();
        Application.Run(context);
    }
    finally{foreach(var window in windows)window.Dispose();}
    return;
}

if(args.Contains("--marker"))
{
    Application.EnableVisualStyles();
    var target=Screen.PrimaryScreen??throw new Exception("No primary display");
    var testFault=args.Contains("--secondary");
    var testExtend=testFault||args.Contains("--secondary-only");
    var secondary=testExtend?Screen.AllScreens.Single(screen=>!screen.Primary):null;
    var bounds=(secondary??target).Bounds;
    var windowed=args.Contains("--windowed");
    if(windowed)bounds=new Rectangle(bounds.X+16,bounds.Y+16,640,360);
    using var primaryMarker=new Form{FormBorderStyle=FormBorderStyle.None,StartPosition=FormStartPosition.Manual,Bounds=target.Bounds,TopMost=true,ShowInTaskbar=false,BackColor=Color.Magenta};
    using var frame=new MarkerWindow(windowed){FormBorderStyle=FormBorderStyle.None,StartPosition=FormStartPosition.Manual,Bounds=bounds,TopMost=true,ShowInTaskbar=false};
    if(testFault){primaryMarker.Show();primaryMarker.Activate();}
    void MaintainMarker()
    {
        if(testFault&&secondary is not null&&Screen.AllScreens.All(s=>s.DeviceName!=secondary.DeviceName))
        {
            frame.Hide();primaryMarker.TopMost=true;primaryMarker.BringToFront();
        }
    }
    int phase=0;
    frame.Paint+=(_,e)=>{var w=frame.ClientSize.Width/2;var h=frame.ClientSize.Height/2;e.Graphics.FillRectangle(Brushes.Red,0,0,w,h);e.Graphics.FillRectangle(Brushes.Lime,w,0,w,h);e.Graphics.FillRectangle(Brushes.Blue,0,h,w,h);e.Graphics.FillRectangle(Brushes.Yellow,w,h,w,h);if(args.Contains("--dynamic")){e.Graphics.FillRectangle(Brushes.White,phase%Math.Max(1,w-200),80,180,50);e.Graphics.FillRectangle(Brushes.Black,w+(phase*2)%Math.Max(1,w-180),h+80,160,50);}};
    using var animate=new System.Windows.Forms.Timer{Interval=15};animate.Tick+=(_,_)=>{MaintainMarker();phase+=33;frame.Invalidate();};if(args.Contains("--dynamic")||testExtend)animate.Start();
    using var keepVisible=new System.Windows.Forms.Timer{Interval=400};keepVisible.Tick+=(_,_)=>frame.RaiseWithoutActivation();if(windowed)keepVisible.Start();
    var duration=Array.FindIndex(args,arg=>arg=="--duration");
    using var timer=new System.Windows.Forms.Timer{Interval=duration>=0?checked(int.Parse(args[duration+1])*1000):args.Contains("--long")?75000:40000};
    timer.Tick+=(_,_)=>frame.Close();timer.Start();frame.Shown+=(_,_)=>Console.WriteLine("Marker displayed");Application.Run(frame);return;
}

static void Require(bool condition, string message) { if(!condition) throw new Exception(message); }

if (args.SequenceEqual(["--plan-playback-status"]))
{
    TestPlanPlaybackStatus();
    return;
}

if (args.SequenceEqual(["--desktop-background-poll"]))
{
    TestDesktopCommandsDuringPoll();
    return;
}

if(args.SequenceEqual(["--config-interop"]))
{
    using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(35));
    var cancel=timeout.Token;
    var fingerprint=Console.ReadLine()??throw new InvalidOperationException();
    using var first=new BoxClient("127.0.0.1",fingerprint,new string('a',64));
    using var second=new BoxClient("127.0.0.1",fingerprint,new string('b',64));
    var initial=await first.Status(cancel);
    var config=initial.Config??throw new Exception("Missing v5 config");
    Require(config.MaxGridAxis==DisplaySplitPlan.MaxAxis,"The receiver did not advertise the extended grid limit");
    var updated=second.WatchConfiguration(config.Cursor,cancel);
    var edit=new DesktopCommand("config-save",Name:"共享屏",Epoch:config.Epoch,Revision:config.Revision);
    var renamed=await first.EditReceiver(edit,cancel);
    Require((await updated)?.Config?.Name=="共享屏","Paired observer did not receive the update");
    try {await second.EditReceiver(edit,cancel);throw new Exception("Stale config edit succeeded");}
    catch(BoxRequestException error)when(error.Code=="CONFIG_CHANGED"){}
    var parent=initial.Displays!.Single();
    var largeGrid=DisplaySplitPlan.Create(parent,8,8);
    var remoteGrid=await first.PreviewSplit(initial.DisplayGeneration,largeGrid,cancel);
    Require(remoteGrid.Regions.Length==64 && !remoteGrid.BudgetFits && remoteGrid.Regions.SequenceEqual(largeGrid.Calculate(parent.Current)),
        "Full-size preview must fit the protocol budget and preserve all 64 rectangles");
    var publish=edit with {Action="config-publish",Name=null,Revision=renamed.Config!.Revision,Connector=parent.Connector,Generation=initial.DisplayGeneration,Plan=DisplaySplitPlan.Create(parent,1,2)};
    var shared=await first.EditReceiver(publish,cancel);
    Require(shared.SelectableDisplays.Length==2&&shared.SelectableDisplays.All(display=>display.Parent==parent.Connector&&display.RegionId?.Length==32),"Bad shared topology");
    var top=shared.SelectableDisplays[0];var bottom=shared.SelectableDisplays[1];
    var oldPlan=new ReceiverPreferences(Selected:[OutputSelection.From(parent)]);
    Require(oldPlan.Eligible(shared).Length==0,"Old whole-screen selection must not claim a region");
    await first.AcquireLease(cancel,shared:true);await second.AcquireLease(cancel,shared:true);
    await first.ClaimRegions(shared,[top],cancel);
    var both=new ReceiverPreferences(Selected:[OutputSelection.From(top),OutputSelection.From(bottom)]);
    var observed=await second.Status(cancel);
    Require(both.Eligible(observed).Single().RegionId==bottom.RegionId,"Occupied region offered to a second host");
    try {await second.ClaimRegions(shared,[top],cancel);throw new Exception("Second claim succeeded");}
    catch(BoxRequestException error)when(error.Code=="OUTPUT_IN_USE"){}
    await second.ClaimRegions(observed,[bottom],cancel);
    DisplayLayoutPlan.Route RouteFor(DisplayInfo display)=>new(display.Connector,display.EdidSha256,Guid.NewGuid(),new Profile(1080,960,60,10000),49021);
    await first.ApplyOutput(shared.DisplayGeneration,RouteFor(top),cancel,overlaySupported:false);
    await second.ApplyOutput(shared.DisplayGeneration,RouteFor(bottom),cancel,overlaySupported:false);
    await first.ReleaseUnusedRegions([],cancel);
    Require((await second.Status(cancel)).Outputs!.Any(output=>output.Connector==bottom.Connector && output.State=="starting"),"Disconnect affected sibling");
    await first.ReleaseLease(cancel);await second.ReleaseLease(cancel);
    var trial=await first.TryDirection(publish with {Action="config-trial",Revision=shared.Config!.Revision,Generation=shared.DisplayGeneration,Number=90},cancel);
    var final=await first.FinishDirection(trial.TrialId,true,cancel);
    Require(final.Displays!.Single().Rotation==90&&both.Eligible(final).All(display=>display.Current.Width==960)&&both.Eligible(final).Length==2,"Saved region selection lost on rotation");
    Require(final.Config is {LayoutApproval:true,RegionCapacity:2},"Missing approval or decoder capability");
    await first.AcquireLease(cancel);await second.AcquireLease(cancel);
    await first.ClaimRegions(final,[final.Published![0]],cancel);await second.ClaimRegions(final,[final.Published[1]],cancel);
    var currentLayout=final.Config!.Layouts!.Single().Plan;
    var request=publish with {Action="config-request",Revision=final.Config.Revision,Generation=final.DisplayGeneration,
        Plan=currentLayout with{ColumnWeights=[1,2]}};
    var proposed=await first.LayoutDecision(request,cancel);
    var pending=proposed.Config!.Changes!.Single();
    Require(pending is {Requester:true,Participant:true,Remaining:2,State:"pending"},"Invalid initial approval state");
    var vote=request with{Action="config-approve",Plan=null,RowKey=pending.Id};
    var awaitingVote=await first.LayoutDecision(vote,cancel);
    Require(awaitingVote.Config!.Changes!.Single().Remaining==1&&awaitingVote.DisplayGeneration==final.DisplayGeneration,"Partial consent changed active layout");
    var changed=await second.LayoutDecision(vote,cancel);
    var receipt=changed.Config!.Changes!.Single();
    Require(receipt is {State:"applied",Participant:true,Voted:true,Requester:false} && receipt.Resume!.Single()==final.Published[1].Connector,"Wrong participant restored");
    var sibling=new OutputSelection("DP-2",null);
    var mapped=MainWindow.MapLayoutSelection([OutputSelection.From(final.Published[1]),sibling],receipt,changed.Published!);
    Require(mapped.Length==2 && mapped.Contains(sibling) && mapped.Contains(OutputSelection.From(changed.Published![1])),"Lost sibling or remapped region");
    await first.ReleaseLease(cancel);await second.ReleaseLease(cancel);
    var current=await first.Status(cancel);
    var full=await first.EditReceiver(publish with{Action="config-clear",Plan=null,Revision=current.Config!.Revision,Generation=current.DisplayGeneration},cancel);
    await first.AcquireLease(cancel,shared:false);
    var fullRoute=RouteFor(full.Displays!.Single()) with{Profile=new Profile(1920,1080,60,16000)};
    await first.ApplyOutput(full.DisplayGeneration,fullRoute,cancel,overlaySupported:false);
    var originalLease=first.TouchLeaseId;
    var proposedSplit=await second.LayoutDecision(request with{Plan=DisplaySplitPlan.Create(full.Displays!.Single(),2,1),
        Revision=full.Config!.Revision,Generation=full.DisplayGeneration},cancel);
    var proposedId=proposedSplit.Config!.Changes!.Single().Id;
    var approved=await first.LayoutDecision(vote with{RowKey=proposedId,RowKeys=[parent.Connector+"~1"]},cancel);
    await first.SwitchLayoutLease(true,cancel);
    Require(first.TouchLeaseId==originalLease,"Approved split dropped the owner's reservation");
    await first.ClaimRegions(approved,[approved.Published![0]],cancel);
    await second.AcquireLease(cancel,shared:true);
    await second.ClaimRegions(await second.Status(cancel),[approved.Published[1]],cancel);
    await first.ReleaseLease(cancel);await second.ReleaseLease(cancel);
    Console.WriteLine("PASS: desktop and receiver TLS sync, stale edits, shared outputs, competing claims, release, rotation, owner consent and region mapping.");return;
}

static void TestDesktopCommandsDuringPoll()
{
    const System.Reflection.BindingFlags fields = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
    var profile = Directory.CreateTempSubdirectory("screenbridge-dashboard-test-");
    try
    {
        using var window = new MainWindow(profile.FullName, desktopSession: true);
        var testReceiver = new BoxClient("192.0.2.20", new string('b', 64), new string('c', 64));
        var windowType = typeof(MainWindow);
        windowType.GetMethod("RegisterReceiver", fields)!.Invoke(window, [testReceiver]);
        var busy = windowType.GetField("_busy", fields)!;
        var waiting = windowType.GetField("_desktopActionWaiting", fields)!;
        var primary = windowType.GetField("_client", fields)!;
        busy.SetValue(window, true);
        using var stop = new CancellationTokenSource();
        var startupPending = windowType.GetField("_desktopRefreshPending", fields)!;
        window.StartDesktopInventoryRefresh();
        Require((bool)startupPending.GetValue(window)! && !(bool)waiting.GetValue(window)!,
            "Startup must defer inventory work without blocking the command pipe during recovery.");
        var snapshot = window.ExecuteDesktopCommand(new DesktopCommand("list"), stop.Token);
        Require(snapshot.IsCompletedSuccessfully && snapshot.Result.Receivers?.Length == 1 && snapshot.Result.Dashboard is not null,
            "The first cached snapshot must be available while reconnecting.");
        var focus = window.ExecuteDesktopCommand(new DesktopCommand("focus", "192.0.2.20", testReceiver.Fingerprint), stop.Token);
        Require(focus.IsCompletedSuccessfully && primary.GetValue(window) is null,
            "Focusing a receiver must complete during polling without changing its in-flight primary receiver.");
        var selection = window.ExecuteDesktopCommand(new DesktopCommand("clear-selection"), stop.Token);
        Require(selection.IsCompletedSuccessfully && selection.Result.Dashboard?.Dirty == true,
            "Draft controls must complete during polling.");
        var refresh = window.ExecuteDesktopCommand(new DesktopCommand("refresh-all"), stop.Token);
        Require(!refresh.IsCompleted && (bool)waiting.GetValue(window)!, $"A network refresh must wait for the active poll and reserve the next turn. Task: {refresh.Status} {refresh.Exception}");
        stop.Cancel();
        var timeout = System.Diagnostics.Stopwatch.StartNew();
        while (!refresh.IsCompleted && timeout.ElapsedMilliseconds < 1_000)
        {
            Application.DoEvents();
            Thread.Sleep(1);
        }
        Require(refresh.IsCanceled && !(bool)waiting.GetValue(window)!, "A cancelled refresh must release its place in the queue.");
        var afterTimeout = window.ExecuteDesktopCommand(new DesktopCommand("list"), CancellationToken.None);
        Require(afterTimeout.IsCompletedSuccessfully && afterTimeout.Result.Dashboard?.Dirty == true && (bool)startupPending.GetValue(window)!,
            "Cancelling a queued refresh must preserve both cached updates and pending startup work.");
        busy.SetValue(window, false);
        Require((bool)windowType.GetMethod("ApplyPendingDesktopFocus", fields)!.Invoke(window, null)! && ReferenceEquals(testReceiver, primary.GetValue(window)),
            "The requested receiver must become primary when the poll finishes.");
        var inventories = (Dictionary<string,BoxStatus>)windowType.GetField("_inventories", fields)!.GetValue(window)!;
        var worker = (ManagedCapture)windowType.GetField("_capture", fields)!.GetValue(window)!;
        var log = Path.Combine(profile.FullName, "sunshine.log");
        File.WriteAllText(log, "Info: config: 'sunshine_name' = Wyse-local\nDevice Description : Intel GPU\nInfo: Found H.264 encoder: h264_qsv [quicksync]\n");
        Require(worker.CheckVideoStartup(log,"Wyse-local",0) == ManagedCapture.VideoStartup.Ready, "Legacy worker failed to cache its startup selection");
        File.Delete(log);
        windowType.GetField("_desiredConnection", fields)!.SetValue(window,true);
        windowType.GetField("_desiredVideoPort", fields)!.SetValue(window,ManagedCapture.VideoPort);
        var display = new DisplayInfo("DP1",0,0,new Mode(1920,1080,60),[]);
        var report = new BoxStatus("mock",1,"streaming",display,Profiles.Baseline,null,null,true,null,"mirror",Outputs:[new("DP1","streaming"),new("DP2","streaming")]);
        DesktopReceiver Project(BoxStatus state)
        {
            inventories[testReceiver.Address.ToString()] = state;
            return window.ReadDesktopReceivers(new()).Single();
        }
        Require(Project(report).Outputs.All(o=>o.HostCapture == null), "Selection alone claimed a legacy worker");
        Require(window.ReadDesktopDashboard().Dashboard?.CanChangeGpu == false, "Active legacy session left GPU actions enabled");
        windowType.GetField("_legacyCaptureOwner", fields)!.SetValue(window,testReceiver);
        Require(Project(report).CaptureMirror == true && Project(report with { Layout="outputs" }).CaptureMirror == false &&
            Project(report with { Layout="" }).CaptureMirror == null && Project(report with { Layout=null }).CaptureMirror == null,
            "Receiver layout must override the selected layout only when reported");
        Require(Project(report).Outputs is [{HostCapture.Encoder:"h264_qsv"}, {HostCapture:null}] &&
            Project(report with { Outputs=null }).CaptureFor(null)?.Adapter == "Intel GPU", "Single-display worker was lost or copied to a sibling");
        foreach (var state in new[] { "stopped", "idle", "waiting_host", "error" })
        {
            var inactive = Project(report with { Outputs=[new("DP1",state)] });
            Require(inactive.Outputs is [{HostCapture:null}] && inactive.CaptureFor(null) == null &&
                Project(report with { State=state, Outputs=null }).CaptureFor(null) == null,
                $"Stale legacy capture was projected for {state}");
        }
        foreach (var status in new[] { report with { Usage="busy" }, report with { Usage="shared" }, report with { Usage="owned" },
            report with { Outputs=[new("DP1","in_use")] }, report with { Outputs=[new("DP1","streaming",Occupied:true)] } })
            Require(Project(status).CaptureFor("DP1") == null, "Expired lease or occupied route exposed a legacy capture");
        var offline = (HashSet<string>)windowType.GetField("_offlineReceivers", fields)!.GetValue(window)!;
        offline.Add(testReceiver.Address.ToString());
        Require(Project(report).Outputs.All(o=>o.HostCapture == null), "Offline IPC retained legacy host details");
        windowType.GetMethod("ClearLegacyConnection", fields)!.Invoke(window, null);
        Require(windowType.GetField("_legacyCaptureOwner", fields)!.GetValue(window) == null &&
            windowType.GetField("_desiredConnection", fields)!.GetValue(window) is false, "Disconnect retained a legacy capture owner");
        Project(report with { Outputs=[], State="paused", StreamProfile=null });
        Require(window.ReadDesktopDashboard().Dashboard?.CanChangeGpu == true, "Idle PC failed to re-enable GPU maintenance");
        Console.WriteLine("Passed: dashboard focus and draft edits during polling, refresh serialization and cancellation.");
    }
    finally { profile.Delete(recursive: true); }
}

static void TestPlanPlaybackStatus()
{
    var panel=new DisplayInfo("DP-1",0,0,new Mode(1920,1080,60),[],EdidSha256:"duplicate",SharedEdid:true);
    var sibling=panel with{Connector="DP-2"};
    var split=DisplaySplitPlan.Create(panel,3,2).Merge([1,2]) with{ColumnWeights=[1,2,1],RowWeights=[1,2],PlaybackFps=45};
    var rotated=split.Rotate(90);
    Require(rotated.ColumnWeights.SequenceEqual([2,1])&&rotated.RowWeights.SequenceEqual([1,2,1])&&
        rotated.Slots.First(s=>s.Id==1) is {Column:1,Row:0,Columns:1,Rows:2} && rotated.Rotate(-90).SameLayout(split),
        "Rotation must preserve IDs and merged rectangles, and round-trip the ratio");
    var legacy=new ReceiverPreferences([OutputSelection.From(panel)],UseSplit:true,ActiveSplitPlan:split,SplitPlans:[split]);
    Require(MainWindow.RotateActiveLayout(legacy,sibling,90)==legacy && MainWindow.RotateActiveLayout(legacy,panel,90).ActiveSplitPlan!.SameLayout(rotated) &&
        legacy.SplitPlans is [var existing] && existing.SameLayout(split),"Legacy rotation crossed connectors or changed a saved draft");
    var plans=MainWindow.WithLegacyDisplay([OutputSelection.From(sibling),new("DP-1~1",null,"region")],panel,false);
    Require(plans.SequenceEqual([OutputSelection.From(sibling),OutputSelection.From(panel)]),"Restoring a panel must preserve sibling selections");
    try{MainWindow.WithLegacyDisplay(plans,panel,true);throw new Exception("Legacy split replaced a second selected screen");}catch(InvalidOperationException){}
    Console.WriteLine("Passed: receiver workspace rotation, stable IDs, sibling selections and legacy layout isolation.");
    var mode = new Mode(960, 1080, 60);
    DisplayInfo[] displays = [new("DP1~1", 0, 0, mode, [mode]), new("DP1~2", 0, 0, mode, [mode])];
    var first = new OutputStatus(displays[0].Connector, "streaming");
    var second = new OutputStatus(displays[1].Connector, "streaming");
    var failed=second with { State="error",LastError="PLAYER_START_FAILED" };
    var topSelection=new OutputSelection(first.Connector,null,"top");var bottomSelection=new OutputSelection(second.Connector,null,"bottom");
    OutputSelection[] saved=[topSelection];
    Require(MainWindow.SessionSelection(saved,["top"],[bottomSelection],[bottomSelection]).SequenceEqual([bottomSelection]) &&
        MainWindow.SessionSelection(saved,null,[bottomSelection],[]).SequenceEqual(saved) &&
        MainWindow.SessionSelection(saved,null,[topSelection],[topSelection]).SequenceEqual(saved) && saved.SequenceEqual([topSelection]),
        "Session-only release and temporary claims must not replace, duplicate or revive a saved selection");
    var status=new BoxStatus("mock",2,"streaming",displays[0],null,null,null,true,null,null,Outputs:[first,failed]);
    Require(!MultiDisplay.FailedOutput(status,first.Connector,true) && MultiDisplay.FailedOutput(status,second.Connector,false),
        "A late local error must not restart a recovered stream or another connector");
    foreach(var excluded in new[]{failed with{Occupied=true},failed with{State="in_use"},failed with{State="starting"},
        failed with{State="video_pairing"},failed with{State="rendering_unverified"},second})
        Require(!MultiDisplay.FailedOutput(status with{Outputs=[first,excluded]},second.Connector,true),"Unsafe single-output retry for "+excluded.State);
    Require(!MultiDisplay.FailedOutput(status with{HostDisplay="off"},second.Connector,true) &&
        !MultiDisplay.FailedOutput(status with{Usage="busy"},second.Connector,true) &&
        !MultiDisplay.FailedOutput(status with{PlaybackSupported=false},second.Connector,true),"Standby or blocked receiver must not be retried");
    Require(new DesktopOutput("DP1","streaming",null,false).Confirmed && !new DesktopOutput("DP1","streaming",null,false,Local:false).Confirmed &&
        !new DesktopOutput("DP1","streaming",null,true).Confirmed && !new DesktopOutput("DP1","rendering_unverified",null,false).Confirmed,
        "The dashboard counted an unconfirmed or non-local stream");
    var connected = UiLanguage.Text("已连接", "connected");
    Require(MainWindow.DescribePlanPlayback(displays, [], false) != connected &&
        MainWindow.DescribePlanPlayback(displays, [first, second with { State = "video_pairing" }], false) != connected &&
        MainWindow.DescribePlanPlayback(displays, [first, second with { State = "rendering_unverified" }], false) != connected &&
        MainWindow.DescribePlanPlayback(displays, [first, second with { Occupied = true }], false) != connected &&
        MainWindow.DescribePlanPlayback(displays, [first, second], false) == connected,
        "A connection plan must report connected only after all selected streams are confirmed by the receiver");
    Console.WriteLine("Passed: connection plan requires confirmed playback on every selected output.");
}

if(args is ["--android-split-lan",var phoneIp,var testRoot])
{
    using var deadline=new CancellationTokenSource(TimeSpan.FromMinutes(3));
    var ct=deadline.Token;
    var address=IPAddress.Parse(phoneIp);
    var code=await Console.In.ReadLineAsync(ct)??throw new InvalidOperationException("Test pairing code is required");
    var identity=await ShortPairing.Pair(testRoot,address,code,ct);
    using var client=new BoxClient(phoneIp,identity.Fingerprint!,identity.Token!);
    var initial=await client.Status(ct);
    Require(initial.SplitPlayback&&initial.PlaybackSupported==true&&initial.Display.Current is { Width:1920,Height:1080 },
        "The Android test app must be foreground, playback-ready, and in 1920×1080 landscape");
    var splitPlan=DisplaySplitPlan.Create(initial.Display,2,1) with {ColumnWeights=[1,2], PlaybackFps=45};
    var preview=await client.PreviewSplit(initial.DisplayGeneration,splitPlan,ct);
    Require(preview.Regions.Select(region=>region.Width).SequenceEqual([640,1280]),"Unexpected preview geometry");
    using var topology=WindowsDisplay.TemporarilyActivateConfiguredDisplays(2);
    var targets=WindowsDisplay.FindVirtualDisplays(useCache:false).Take(2).ToArray();
    Require(targets.Length==2&&targets.All(target=>!target.Bounds.IsEmpty)&&!targets[0].Bounds.IntersectsWith(targets[1].Bounds),
        "Two active independent virtual Windows displays are needed for LAN playback");
    var physical=WindowsDisplay.FindPhysicalDisplays(useCache:false);
    Require(targets.All(target=>physical.All(display=>!target.Bounds.IntersectsWith(display.Bounds))),
        "Test capture must be isolated from the physical desktop");
    var setup=new SetupPayload(testRoot);
    var windowsInventory=await setup.ReadDisplayOutputs();
    var captures=targets.Select(target=>SetupPayload.FindOutput(windowsInventory,target.MonitorId,target.Name)??Guid.Empty).ToArray();
    Require(captures.Distinct().Count()==2&&captures.All(id=>id!=Guid.Empty),"Could not match both virtual displays to independent Sunshine outputs");
    var ports=new[]{49149,49181};
    using var first=new ManagedCapture(testRoot);
    using var second=new ManagedCapture(testRoot);
    var workers=new[]{first,second};
    var markerReady=new TaskCompletionSource<ApplicationContext>(TaskCreationOptions.RunContinuationsAsynchronously);
    var markerThread=new Thread(()=>{
        using var application=new ApplicationContext();
        var colors=new[]{Color.Crimson,Color.LimeGreen};
        var windows=targets.Select((target,i)=>new Form {FormBorderStyle=FormBorderStyle.None,StartPosition=FormStartPosition.Manual,
            Bounds=target.Bounds,TopMost=true,ShowInTaskbar=false,BackColor=colors[i]}).ToArray();
        try
        {
            foreach(var window in windows) { window.Show(); window.Update(); }
            application.MainForm=windows[0];
            markerReady.TrySetResult(application);
            Application.Run(application);
        }
        catch(Exception error) { markerReady.TrySetException(error); }
        finally { foreach(var window in windows)window.Dispose(); }
    }){IsBackground=true};
    markerThread.SetApartmentState(ApartmentState.STA);
    markerThread.Start();
    var markers=await markerReady.Task.WaitAsync(ct);
    async Task<BoxStatus> WaitFor(Func<BoxStatus,bool> ready, TimeSpan timeout)
    {
        var elapsed=System.Diagnostics.Stopwatch.StartNew();
        do
        {
            var value=await client.Status(ct);
            if(ready(value))return value;
            var errors=(value.Outputs??[]).Where(output=>!string.IsNullOrEmpty(output.LastError)).Select(output=>output.LastError).ToArray();
            Require(errors.Length==0,string.Join(", ",errors));
            await Task.Delay(250,ct);
        }while(elapsed.Elapsed<timeout);
        throw new InvalidOperationException("Receiver did not reach the expected output state");
    }
    bool Active(BoxStatus status,string connector) => status.Outputs?.Any(output=>output.Connector==connector&&output.State=="streaming")==true;
    async Task CheckTouch(DisplayLayoutPlan.Route route,string lease,int expectedY,CancellationToken testCancellation)
    {
        await foreach(var batch in client.StreamTouchAsync(route.Connector,route.VideoPort,lease,testCancellation))
        {
            var contacts=(batch.Frames??[]).SelectMany(frame=>frame.Contacts);
            if(contacts.Any(point=>Math.Abs(point.X-32768)<600&&Math.Abs(point.Y-expectedY)<600))return;
        }
        throw new InvalidOperationException("Touch stream ended without its expected regional contact");
    }
    try
    {
        await client.AcquireLease(ct);
        await client.Presence("online",ct);
        var status=await client.Status(ct);
        status=await client.ApplySplit(status.DisplayGeneration,splitPlan,ct);
        var regions=status.SplitDisplays??[];
        Require(regions.Length==2&&regions[1].X==640&&regions.All(region=>region.Current.Rate==45),"Receiver did not commit the requested split");
        Console.WriteLine("LAN: paired, leased and committed 640×1080 + 1280×1080 at 45 fps");
        var routes=regions.Select((region,i)=>new DisplayLayoutPlan.Route(region.Connector,region.EdidSha256,captures[i],
            DisplayLayoutPlan.ExactProfile(region)!,ports[i])).ToArray();
        for(var i=0;i<routes.Length;i++)
        {
            var route=routes[i];
            var root=Path.Combine(testRoot,"video",route.VideoPort.ToString());
            Directory.CreateDirectory(root);
            var source=Path.Combine(testRoot,"capture");
            File.Copy(Path.Combine(source,"sunshine.exe"),Path.Combine(root,"sunshine.exe"),true);
            foreach(var asset in Directory.EnumerateFiles(Path.Combine(source,"assets"),"*",SearchOption.AllDirectories))
            {
                var destination=Path.Combine(root,Path.GetRelativePath(source,asset));
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.Copy(asset,destination,true);
            }
            await workers[i].Start(route.CaptureId,SetupPayload.CaptureHash,address,route.VideoPort,root,ct);
            var serviceCert=workers[i].ServiceBacked?CaptureService.SlotCertPath(route.VideoPort):null;
            var pairing=new ManagedVideoPairing(Path.Combine(root,"config"),route.VideoPort,serviceCert);
            await pairing.Ensure(address,status.DeviceId,()=>client.PairOutput(status.DisplayGeneration,route,ct),ct);
            await WaitFor(value=>value.Outputs?.Any(output=>output.Connector==route.Connector&&output.State=="video_pairing")!=true,TimeSpan.FromSeconds(10));
            await client.ApplyOutput(status.DisplayGeneration,route,ct,overlaySupported:false);
            await WaitFor(value=>Active(value,route.Connector),TimeSpan.FromSeconds(29));
            Console.WriteLine($"LAN: first frame confirmed for region {regions[i].Number}");
        }
        await WaitFor(value=>routes.All(route=>Active(value,route.Connector)),TimeSpan.FromSeconds(6));
        Console.WriteLine("LAN: both regions streaming simultaneously");
        var lease=client.TouchLeaseId??throw new InvalidOperationException("Test lease is missing");
        using(var touchTimeout=CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            touchTimeout.CancelAfter(TimeSpan.FromSeconds(20));
            var touchChecks=Task.WhenAll(CheckTouch(routes[0],lease,32768,touchTimeout.Token),
                CheckTouch(routes[1],lease,16384,touchTimeout.Token));
            Console.WriteLine("LAN: ready for separate touch markers");
            await touchChecks;
        }
        Console.WriteLine("LAN: both physical touch markers reached their correct independent routes");
        await client.StopOutput(routes[0].Connector,ct);
        await WaitFor(value=>!Active(value,routes[0].Connector)&&Active(value,routes[1].Connector),TimeSpan.FromSeconds(5));
        Console.WriteLine("LAN: stopping region 1 left region 2 streaming");
        await client.HostDisplayPower(HostDisplayState.Locked,lease,ct);
        await WaitFor(value=>routes.All(route=>!Active(value,route.Connector)),TimeSpan.FromSeconds(8));
        await client.HostDisplayPower(HostDisplayState.On,lease,ct);
        await client.ApplyOutput(status.DisplayGeneration,routes[1],ct,overlaySupported:false);
        await WaitFor(value=>Active(value,routes[1].Connector),TimeSpan.FromSeconds(29));
        Console.WriteLine("LAN: region 2 recovered after host lock/unlock");
        var grid=DisplaySplitPlan.Create(initial.Display,3,3).Merge([1,4,7]).Merge([2,3,5,6,8,9]) with {PlaybackFps=45};
        status=await client.ApplySplit(status.DisplayGeneration,grid,ct);
        Require((status.SplitDisplays??[]).Select(region=>(region.Connector,region.Current,region.X,region.Y))
            .SequenceEqual(regions.Select(region=>(region.Connector,region.Current,region.X,region.Y))),"Nine-grid merges changed equivalent region geometry");
        foreach(var route in routes)await client.ApplyOutput(status.DisplayGeneration,route,ct,overlaySupported:false);
        await WaitFor(value=>routes.All(route=>Active(value,route.Connector)),TimeSpan.FromSeconds(29));
        Console.WriteLine("LAN: equivalent nine-grid merges streamed on both existing routes");
        status=await client.ApplySplit(status.DisplayGeneration,null,ct);
        Require(status.SplitDisplays is not {Length:>0}&&status.Outputs is not {Length:>0}&&status.Display.Connector==initial.Display.Connector,
            "Returning to full display left split routes behind");
        Console.WriteLine("LAN: returning to full-display mode removed both split routes");
    }
    finally
    {
        using var releaseTimeout=new CancellationTokenSource(TimeSpan.FromSeconds(6));
        try { await client.Unpair(releaseTimeout.Token); }
        catch(Exception error) when(error is HttpRequestException or OperationCanceledException) { }
        markers.MainForm?.BeginInvoke(markers.ExitThread);
        markerThread.Join(TimeSpan.FromSeconds(3));
    }
    return;
}

if(args is ["--pairing-loopback",var localStatus])
{
    using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(70));
    var cancellation=deadline.Token;
    var address=IPAddress.Loopback;
    string Pin()
    {
        using var snapshot=JsonDocument.Parse(File.ReadAllText(localStatus));
        return snapshot.RootElement.GetProperty("pin").GetString()!;
    }
    var settings=Path.Combine(Path.GetDirectoryName(localStatus)!,"windows-test");
    var firstPin=Pin();
    var wrongPin=(firstPin[0]=='0'?"1":"0")+firstPin[1..];
    try
    {
        await ShortPairing.Pair(settings,address,wrongPin,cancellation);
        throw new Exception("Incorrect pairing code was accepted");
    }
    catch(BoxRequestException error) when(error.Code=="PAIR_CODE_INVALID") { }
    var first=await ShortPairing.Pair(settings,address,firstPin,cancellation);
    using var a=new BoxClient(address.ToString(),first.Fingerprint!,first.Token!);
    Require((await a.Status(cancellation)).Usage=="idle","Pairing took ownership");
    await a.AcquireLease(cancellation);
    var secondPin=Pin();
    Require(firstPin!=secondPin,"Pairing did not change the display code");
    var candidate=await ReceiverDiscovery.Probe(address,cancellation);
    Require(candidate is {CanPair:true}&&candidate.Fingerprint==first.Fingerprint&&candidate.DeviceId==first.DeviceId,
        "Read-only discovery must verify the same actual TLS identity even when the receiver already has a pairing");
    var second=await ShortPairing.Pair(settings,address,secondPin,cancellation,candidate);
    using var b=new BoxClient(address.ToString(),second.Fingerprint!,second.Token!);
    Require((await a.Status(cancellation)).Usage=="owned","Second pairing affected the existing lease");
    Require((await b.Status(cancellation)).Usage=="busy","Second host did not see receiver in use");
    try
    {
        await b.AcquireLease(cancellation);
        throw new Exception("The second host acquired an occupied receiver");
    }
    catch(BoxRequestException error) when(error.Code=="RECEIVER_IN_USE") { }
    await a.ReleaseLease(cancellation);
    await b.AcquireLease(cancellation);
    Require((await b.Status(cancellation)).Usage=="owned","The second host could not acquire after release");
    Require((await a.Status(cancellation)).Usage=="busy","The first host no longer sees the second lease");
    await Task.Delay(TimeSpan.FromSeconds(31),cancellation);
    Require((await b.Status(cancellation)).Usage=="owned","Windows heartbeat failed to renew the lease");
    await b.Unpair(cancellation);
    Require((await a.Status(cancellation)).Usage=="idle","Unpair did not free the receiver");
    await a.Unpair(cancellation);
    Console.WriteLine("Passed: live TLS discovery, candidate-bound pairing helper, wrong code, pairing during active lease, exclusive acquisition, release, heartbeat, and unpair.");
    return;
}

static IEnumerable<Control> Children(Control parent)
{
    foreach(Control child in parent.Controls)
    {
        yield return child;
        foreach(var nested in Children(child))yield return nested;
    }
}
static void VisitSettings(MainWindow window,Action<Form> visit)
{
    var entry=Children(window).OfType<Button>().Single(button=>button.Name=="OpenSettings");
    VisitDialog(entry,"SettingsWindow",visit);
}

static void VisitDialog(Button entry,string name,Action<Form> visit)
{
    Exception? failure=null;
    var opened=false;
    entry.BeginInvoke(() => {
        var dialog=Application.OpenForms.Cast<Form>().FirstOrDefault(form=>form.Name==name&&form.Visible);
        if(dialog is null)return;
        opened=true;
        try { visit(dialog); }
        catch(Exception error) { failure=error; }
        finally
        {
            if(dialog.CancelButton is Button close)close.PerformClick();
            if(dialog.Visible)dialog.DialogResult=DialogResult.Cancel;
        }
    });
    Require(entry.Visible&&entry.Enabled,$"{name} must be available");
    entry.PerformClick();
    Require(opened,$"{name} did not open");
    if(failure is not null)throw new Exception($"{name} interaction failed",failure);
}

static void TestReceiverScanDialog(MainWindow owner)
{
    int scans=0, submissions=0;
    CancellationToken scanCancellation=default;
    var device=new ReceiverDiscovery.Candidate(IPAddress.Parse("192.168.9.18"),new string('b',32),new string('a',64),"android",true);
    var alternate=device with { Address=IPAddress.Parse("192.168.9.20") };
    var saved=device with { Address=IPAddress.Parse("192.0.2.27"), Fingerprint=new string('c',64) };
    Require(saved.MatchesSavedIdentity(saved.Fingerprint.ToUpperInvariant(),null)&&
        !saved.MatchesSavedIdentity(null,saved.DeviceId)&&!saved.MatchesSavedIdentity(saved.Fingerprint, new string('d',32)),
        "Saved receiver identity must require the pinned key and respect any saved device ID");
    using var dialog=new AddReceiverDialog(null,owner.Font,SystemIcons.Application,
        (address,pin,expected,_)=>{
            submissions++;
            Require(address.Equals(alternate.Address)&&pin=="072416"&&expected==alternate,"Scan choice or PIN was altered before submission");
            return Task.FromResult(address.ToString());
        },candidate=>candidate.MatchesSavedIdentity(saved.Fingerprint,saved.DeviceId),
        async (token,progress)=>{
            scans++;
            scanCancellation=token;
            progress.Report(saved);
            progress.Report(saved);
            progress.Report(device);
            progress.Report(alternate);
            await Task.Delay(Timeout.Infinite,token);
            return [];
        });
    dialog.Show(owner);
    var screenshots=Environment.GetEnvironmentVariable("SCREENBRIDGE_ADD_RECEIVER_SCREENSHOTS");
    void SavePage(string page)
    {
        if(string.IsNullOrEmpty(screenshots))return;
        Directory.CreateDirectory(screenshots);
        DashboardSnapshot.Save(dialog,Path.Combine(screenshots,page+".png"));
    }
    var fields=Children(dialog).OfType<TextBox>().ToArray();
    var code=fields.Single(field=>field.Name=="ReceiverCode");
    Button Button(string name)=>Children(dialog).OfType<Button>().Single(button=>button.Name==name);
    Require(scans==0&&!code.Visible,"Opening the dialog must not scan or reveal the code");
    SavePage("manual");
    Button("ScanReceivers").PerformClick();
    var timeout=System.Diagnostics.Stopwatch.StartNew();
    while(timeout.Elapsed<TimeSpan.FromSeconds(2)&&!Children(dialog).OfType<ComboBox>().Any(combo=>combo.Items.Count==2))
    {
        Application.DoEvents();
        Thread.Sleep(10);
    }
    var pairedStatus=Children(dialog).OfType<Label>().Single(label=>label.Name=="PairedDiscoveredReceiver");
    Require(pairedStatus.Visible&&pairedStatus.Text==UiLanguage.Text("已匹配","Paired")&&!pairedStatus.TabStop&&
        !Children(pairedStatus.Parent!).OfType<Button>().Any(),"Paired scan results must have a static status and no action");
    var addressSelection=Children(dialog).OfType<ComboBox>().Single(combo=>combo.Name=="DiscoveredReceiverAddresses"&&combo.Visible);
    Require(scans==1&&addressSelection.Items.Count==2&&!code.Visible,"Aliases must share a row while scanning, without revealing the code");
    addressSelection.SelectedIndex=1;
    SavePage("scan-results");
    Button("MatchDiscoveredReceiver").PerformClick();
    Require(code.Visible&&scanCancellation.IsCancellationRequested&&submissions==0,"Matching must stop discovery and wait for the code");
    code.Text="123456";
    Button("BackFromReceiverCode").PerformClick();
    Require(scans==1&&code.Text.Length==0&&addressSelection.Visible&&addressSelection.SelectedIndex==1,"Returning must retain results without rescanning or keeping the code");
    Button("MatchDiscoveredReceiver").PerformClick();
    code.Text="072416";
    Require(submissions==0,"Entering all digits must not submit automatically");
    SavePage("pairing-code");
    Button("CompleteReceiverPairing").PerformClick();
    Require(submissions==1&&dialog.RegisteredAddress==alternate.Address.ToString(),"Pairing was not completed explicitly");
    Console.WriteLine("Passed: manual-first receiver dialog, static paired status, explicit scan and match, multi-address selection, cancellation, code reset and explicit submission.");
}

if(args is ["--dashboard-playback-blocked",var blockedPairing, var blockedScreenshot, ..]&&args.Length is 3 or 4)
{
    Application.EnableVisualStyles();
    Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
    var data=Directory.CreateTempSubdirectory("screenbridge-blocked-");
    File.Copy(blockedPairing,Path.Combine(data.FullName,"device.json"));
    File.WriteAllText(Path.Combine(data.FullName,"language.txt"),"zh-CN");
    Exception? failure=null;
    using(var window=new MainWindow(data.FullName))
    {
        window.Shown+=async (_,_)=>{
            try
            {
                var controls=Children(window).ToArray();
                var grid=controls.OfType<DataGridView>().Single();
                var connect=controls.OfType<Button>().Single(button=>button.Name=="ConnectDisplays");
                for(var retry=0;retry<100&&(!grid.Visible||grid.Rows.Count<3);retry++)await Task.Delay(100);
                Require(grid.Visible&&grid.Rows.Count==3&&grid.ReadOnly,"Blocked receiver should still show the three detected displays");
                var primary=grid.Rows.Cast<DataGridViewRow>().Single(row=>row.Cells[3].Value?.ToString()?.Contains("3840 × 2160")==true);
                Require(grid.Rows.Cast<DataGridViewRow>().Any(row=>row.Cells[3].Value?.ToString()?.Contains("1920 × 1080")==true)&&
                    grid.Rows.Cast<DataGridViewRow>().Any(row=>row.Cells[3].Value?.ToString()?.Contains("1280 × 800")==true),"Missing secondary physical modes");
                Require(!connect.Enabled,"Connection should be blocked when no online playable display is selected");
                DashboardSnapshot.Save(window,blockedScreenshot);
                grid.CurrentCell=primary.Cells[5];
                grid.Focus();
                var enter=Message.Create(grid.Handle,0x0100,(nint)Keys.Enter,0);
                var details=controls.OfType<Label>().Single(label=>label.Name=="DisplayDetails");
                Require(grid.PreProcessMessage(ref enter)&&details.Visible&&details.Text.Contains("3840 × 2160"),"A blocked display should still open read-only details");
                Console.WriteLine("Passed Win64 receiver dashboard: three listed outputs, 4K mode, playback disabled and specific diagnostic text.");
                if(args.Length==4)
                {
                    File.WriteAllText(args[3],"single-screen");
                    for(var retry=0;retry<100&&(grid.Rows.Count!=1||grid.Rows[0].Cells[0].ReadOnly);retry++)await Task.Delay(100);
                    Require(grid.Visible&&grid.Rows.Count==1&&!grid.Rows[0].Cells[0].ReadOnly&&grid.Rows[0].Cells[3].Value?.ToString()?.Contains("1920 × 1080")==true,
                        "A compatible single display should clear the playback block without pairing again");
                    Console.WriteLine("Passed Win64 receiver dashboard: single-display mode restored editing and cleared the playback block without re-pairing.");
                }
            }
            catch(Exception error) {failure=error;}
            finally {window.ForceCloseForTest();}
        };
        Application.Run(window);
    }
    data.Delete(recursive:true);
    if(failure is not null)throw failure;
    return;
}

if(args is ["--dashboard-readonly",var pairingPath,var screenshotPath])
{
    Application.EnableVisualStyles();
    Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
    var data=Directory.CreateTempSubdirectory("screenbridge-dashboard-");
    var copiedPairing=Path.Combine(data.FullName,"device.json");
    File.Copy(pairingPath,copiedPairing);
    File.WriteAllText(Path.Combine(data.FullName,"language.txt"),"zh-CN");
    using var client=MainWindow.ReadPairing(copiedPairing).Client;
    var manifest=new ReceiverPreferenceStore(data.FullName);
    using var window=new MainWindow(data.FullName);
    Exception? failure=null;
    window.Shown+=async (_,_)=>{
        try
        {
            var controls=Children(window).ToArray();
            var grid=controls.OfType<DataGridView>().Single();
            var save=controls.OfType<Button>().Single(button=>button.Name=="SaveDisplayPlan");
            var primary=controls.OfType<Button>().Single(button=>button.Name=="ConnectDisplays");
            var details=controls.OfType<Label>().Single(label=>label.Name=="DisplayDetails");
            for(var retry=0;retry<80&&(grid.Rows.Count<2||!grid.Visible);retry++)await Task.Delay(100);
            Require(grid.Visible&&grid.Rows.Count>=2,"Two physical displays were not loaded into the dashboard");
            var row=grid.Rows.Cast<DataGridViewRow>().Single(item=>item.Cells[2].Value?.ToString()?.Contains("DP1")==true);
            Require(row.Cells[3].Value?.ToString()?.Contains("1280 × 800")==true,"Expected DP1 actual output in the grid");
            Require(row.Cells[3].ToolTipText.Contains("1366 × 768"),"DP1 native mode was not kept separate");
            grid.CurrentCell=row.Cells[5];
            grid.Focus();
            var enter=Message.Create(grid.Handle,0x0100,(nint)Keys.Enter,0);
            Require(grid.PreProcessMessage(ref enter),"The grid should consume Enter on a details button");
            Require(details.Visible&&details.Text.Contains("1366 × 768")&&details.Text.Contains("1280 × 800"),"Enter should expand DP1 mode details");
            row.Cells[0].Value=true;
            Require(manifest.Read(client).Selected is null&&save.Visible&&primary.Text.StartsWith("保存并应用",StringComparison.Ordinal),"Checking a display must produce an unsaved draft");
            await Task.Delay(2250);
            Require(row.Cells[0].Value is true&&details.Visible,"A refresh erased the draft or the open details");
            save.PerformClick();
            for(var retry=0;retry<50&&manifest.Read(client).Selected is null;retry++)await Task.Delay(100);
            var saved=manifest.Read(client);
            Require(saved.Selected?.Single().Connector=="DP1"&&!saved.ResumeRequested,"Saving must persist only DP1 without initiating a session");
            Require(primary.Text=="连接已选 (1 块)","The primary action should connect only the saved output");
            Require(controls.OfType<RoundedCard>().Count(card=>card.Visible)==3&&primary is RoundedButton&&details is RoundedLabel,
                "Dashboard surface controls are missing");
            var add=controls.OfType<Button>().Single(button=>button.Name=="AddReceiver");
            Require(add.Text=="+"&&add.AccessibleName=="添加接收端","The paired dashboard should keep a labelled add shortcut");
            DashboardSnapshot.Save(window,screenshotPath);
            VisitSettings(window,settings=>{
                var items=Children(settings).ToArray();
                Require(items.OfType<RoundedButton>().Single(button=>button.Name=="LanguageChinese").Selected,
                    "The current language must be marked in Settings");
                DashboardSnapshot.Save(settings,Path.ChangeExtension(screenshotPath,"settings.png"));
                items.OfType<Button>().Single(button=>button.Name=="LanguageEnglish").PerformClick();
                items.OfType<Button>().Single(button=>button.Name=="DeviceSettingsTab").PerformClick();
                Require(items.OfType<ComboBox>().Single(box=>box.Name=="DisplayMode").Enabled&&
                    items.OfType<Label>().Any(label=>label.Visible&&label.Text.Contains("192.168.9.18")),"Settings must identify the current device");
                DashboardSnapshot.Save(settings,Path.ChangeExtension(screenshotPath,"diagnostics.png"));
                items.OfType<Button>().Single(button=>button.Name=="UpdateSettingsTab").PerformClick();
                DashboardSnapshot.Save(settings,Path.ChangeExtension(screenshotPath,"updates.png"));
            });
            window.ClientSize=new Size(820,570);
            await Task.Delay(150);
            var gridBounds=grid.RectangleToScreen(grid.ClientRectangle);
            var primaryBounds=primary.RectangleToScreen(primary.ClientRectangle);
            Require(primary.Text=="Connect 1 display"&&primaryBounds.Top>gridBounds.Bottom&&primaryBounds.Width>100,
                "The English default plan should move below the display list in a narrow window");
            Require(details.Visible&&details.Text.Contains("EDID native resolution"),"Open display details should translate in place");
            if(OperatingSystem.IsWindowsVersionAtLeast(10,0,17763)&&!SystemInformation.HighContrast)
                Require(WindowChrome.IsDark(window),"DWM did not accept the dark title bar setting");
            Console.WriteLine("Passed live dashboard, saved plan, settings pages, English layout and dark Windows title bar. No stream was started.");
        }
        catch(Exception error) { failure=error; }
        finally { window.ForceCloseForTest(); }
    };
    try { Application.Run(window); }
    finally
    {
        File.Delete(copiedPairing);
        File.Delete(Path.Combine(data.FullName,"language.txt"));
        File.Delete(Path.Combine(data.FullName,"last-receiver.txt"));
        manifest.Remove(client);
        var plans=Path.Combine(data.FullName,"receiver-plans");
        if(Directory.Exists(plans))Directory.Delete(plans);
        data.Delete(recursive:true);
    }
    if(failure is not null)throw new Exception("Dashboard read-only verification failed",failure);
    return;
}
if(args is ["--isolated-capture-families",var testFolder])
{
    var production=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"ScreenBridge");
    var setup=new SetupPayload(production);
    var displays=await setup.ReadDisplayOutputs();
    var target=WindowsDisplay.Find()??throw new InvalidOperationException("Expected the existing isolated virtual display");
    var id=SetupPayload.FindOutput(displays,target.MonitorId,target.Name)??Guid.Empty;
    var main=SetupPayload.FindOutput(displays,WindowsDisplay.PrimaryMonitorId(),Screen.PrimaryScreen?.DeviceName);
    Require(id!=Guid.Empty&&main is not null&&main!=id,"A non-primary virtual capture is required");
    var source=Path.Combine(production,"capture");
    var paths=new[]{49021,49053}.ToDictionary(port=>port,port=>Path.Combine(testFolder,port.ToString()));
    foreach(var root in paths.Values)
    {
        Directory.CreateDirectory(root);
        File.Copy(Path.Combine(source,"sunshine.exe"),Path.Combine(root,"sunshine.exe"),overwrite:true);
        foreach(var asset in Directory.EnumerateFiles(Path.Combine(source,"assets"),"*",SearchOption.AllDirectories))
        {
            var path=Path.Combine(root,Path.GetRelativePath(source,asset));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.Copy(asset,path,overwrite:true);
        }
    }
    var receiver=IPAddress.Parse("192.168.9.18");
    using var first=new ManagedCapture(production);
    using var second=new ManagedCapture(production);
    await first.Start(id,SetupPayload.CaptureHash,receiver,49021,paths[49021]);
    await second.Start(id,SetupPayload.CaptureHash,receiver,49053,paths[49053]);
    var address=HostComponents.LocalAddress(receiver)??throw new Exception("No LAN route");
    Require(await HostComponents.SunshineResponds(address,48989)&&await HostComponents.SunshineResponds(address,49021)&&
        await HostComponents.SunshineResponds(address,49053),"The production and isolated GameStream port families must coexist");
    var cert1=File.ReadAllBytes(Path.Combine(paths[49021],"config","credentials","cacert.pem"));
    var cert2=File.ReadAllBytes(Path.Combine(paths[49053],"config","credentials","cacert.pem"));
    Require(!cert1.SequenceEqual(cert2),"The route servers must have independent credentials");
    first.Stop();
    Require(second.Running&&await HostComponents.SunshineResponds(address,49053)&&await HostComponents.SunshineResponds(address,48989),
        "Stopping an isolated output stopped another capture server");
    Console.WriteLine("Passed: production Sunshine and two isolated GameStream port families ran concurrently with separate identities.");
    return;
}
if(args.SequenceEqual(["--offline-setup-probe"]))
{
    Require(SetupPayload.Bundled,"The Windows setup bundle has no payload");
    using var driver=SetupPayload.Read("Driver");
    Require(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(driver))==SetupPayload.DriverHash,"The signed driver archive changed");
    var folder=Directory.CreateTempSubdirectory("wyse-setup-test-");
    try
    {
        var setup=new SetupPayload(folder.FullName);
        await setup.Prepare(extend:false);
        using var capture=new ManagedCapture(folder.FullName);
        Require(capture.Available,"No automatic display mapping was saved");
        capture.VerifyDisplay("mirror");
        await capture.EnsureStarted("mirror",IPAddress.Parse("192.168.9.18"));
        Require(capture.IsReady("mirror"),"The bundled runtime could not start");
        if(WindowsDisplay.Find() is not null)
        {
            await setup.Prepare(extend:true);
            await capture.EnsureStarted("extend",IPAddress.Parse("192.168.9.18"));
            Require(capture.IsReady("extend"),"The detected virtual screen could not start");
        }
        Console.WriteLine("Passed: clean user folder, offline payload, exact monitor binding and bundled capture startup");
    }
    finally { folder.Delete(recursive:true); }
    return;
}
if(args.SequenceEqual(["--discover-wyse"]))
{
    var devices=await ReceiverDiscovery.Find();
    foreach(var device in devices)Console.WriteLine($"Discovered Wyse at {device.Address}");
    Require(devices.Any(device=>device.Address.Equals(IPAddress.Parse("192.168.9.18"))),"Automatic discovery did not find the live Wyse");
    return;
}
if(args.SequenceEqual(["--enable-two-test-displays"]))
{
    Require(WindowsDisplay.TryEnableVirtualDisplays(2),"Could not activate two independent virtual displays without driver restart");
    Console.WriteLine("Two independent virtual displays activated");
    return;
}
if(args.SequenceEqual(["--check-exact-virtual-modes"]))
{
    var displays=WindowsDisplay.FindVirtualDisplays();
    Require(displays.Count==2,"Expected two active virtual screens");
    foreach(var display in displays)
    {
        var modes=WindowsDisplay.Modes(display);
        Require(modes.Contains(new Mode(1366,768,60))&&modes.Contains(new Mode(1280,800,60)),"The reloaded driver did not expose both prepared modes");
        Console.WriteLine($"{display.Name}: both 1366x768 and 1280x800 are available; current {WindowsDisplay.Current(display)}");
    }
    return;
}
if(args.SequenceEqual(["--detach-test-display"]))
{
    Require(WindowsDisplay.TryDetachSecondary(),"Windows could not detach the virtual secondary display");
    Console.WriteLine("Detached virtual secondary display");
    return;
}
if(args.SequenceEqual(["--display-identities"]))
{
    Console.WriteLine($"PrimaryMonitorId: {WindowsDisplay.PrimaryMonitorId()}");
    Console.WriteLine($"VirtualDeviceId: {WindowsDisplay.Find()?.Id}");
    Console.WriteLine($"VirtualMonitorId: {WindowsDisplay.Find()?.MonitorId}");
    return;
}
if(args.SequenceEqual(["--receiver-status"]))
{
    var path=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"ScreenBridge","device.json");
    using var client=MainWindow.ReadPairing(path).Client;
    var status=await client.Status();
    var info=await client.Info();
    Console.WriteLine($"Receiver: {status.State}, paired: {status.Paired}, alternate streaming: {info.AlternateStreaming}, {status.Display.Connector} {status.Display.Current.Width}x{status.Display.Current.Height} {status.Display.Current.Rate}Hz");
    if(status.PowerState!=null)Console.WriteLine($"Display power: {status.PowerState}, idle timeout: {status.IdleSeconds}s");
    foreach(var output in status.Displays??[])
        Console.WriteLine($"Physical output {output.Connector}: {output.Current.Width}x{output.Current.Height} at ({output.X},{output.Y}), active={output.Active}, reported modes={output.Modes?.Length}, EDID={output.EdidSha256 is not null}");
    return;
}
if(args.SequenceEqual(["--standby-cycle"]))
{
    var settings=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"ScreenBridge");
    using var client=MainWindow.ReadPairing(Path.Combine(settings,"device.json")).Client;
    var initial=await client.Status();
    Require(initial.State=="paused"&&initial.PowerState is "on" or "standby","Receiver must be paused with DPMS available");
    var display=WindowsDisplay.Find()??throw new Exception("Virtual display missing");
    using var capture=new ManagedCapture(settings);
    try
    {
        await capture.EnsureStarted("extend",client.Address);
        await ClientWaitForPower("standby",await client.SetIdleTimeout(60));
        Console.WriteLine("STANDBY");
        await Console.In.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(15));
        var before=await client.Status();
        Require(before.State=="paused"&&before.PowerState=="standby","Status or presence woke the display");
        WindowsDisplay.Apply(display,Profiles.Baseline);
        await client.Presence("online");
        var applied=await client.Apply(before.DisplayGeneration,Profiles.Baseline,"extend",ManagedCapture.VideoPort);
        Require(applied.PowerState=="on","Connect did not wake the receiver");
        var readiness=System.Diagnostics.Stopwatch.StartNew();
        while(readiness.Elapsed<TimeSpan.FromSeconds(20))
        {
            await Task.Delay(300);
            applied=await client.Status();
            if(applied.LastError is not null)throw new BoxRequestException(applied.LastError);
            if(applied.State is "rendering_unverified" or "streaming")break;
        }
        Require(applied.PowerState=="on"&&applied.State is "rendering_unverified" or "streaming","Wyse did not decode after waking");
        Console.WriteLine($"STREAMING {readiness.Elapsed.TotalSeconds:F2}s");
        await Task.Delay(TimeSpan.FromSeconds(65));
        var streaming=await client.Status();
        Require(streaming.PowerState=="on"&&streaming.State is "rendering_unverified" or "streaming","Display powered down during streaming");
        Console.WriteLine("ACTIVE 65s");
        await Console.In.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(15));
        await ClientWaitForPower("standby",await client.Stop());
        Console.WriteLine("STANDBY AFTER PAUSE");
        await Console.In.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(15));
    }
    finally
    {
        await client.Stop();
        await client.SetIdleTimeout(initial.IdleSeconds??120);
    }
    return;

    async Task ClientWaitForPower(string expected,BoxStatus status)
    {
        var elapsed=System.Diagnostics.Stopwatch.StartNew();
        while(status.PowerState!=expected&&elapsed.Elapsed<TimeSpan.FromSeconds(72))
        {
            await Task.Delay(1000);
            status=await client.Status();
        }
        Require(status.PowerState==expected,$"Expected {expected}, got {status.PowerState}");
    }
}
if((args.Length is 1 or 2)&&args[0]=="--managed-window-cycle")
{
    var folder=Environment.GetEnvironmentVariable("WYSE_TEST_SETTINGS")??Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"ScreenBridge");
    using var client=MainWindow.ReadPairing(Path.Combine(folder,"device.json")).Client;
    Require((await client.Status()).State=="paused","The receiver is already in use");
    var completion=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var thread=new Thread(()=>
    {
        Application.EnableVisualStyles();
        using var window=new MainWindow(folder);
        window.Shown+=async (_,_)=>
        {
            try
            {
                var layout=window;
                var connect=Children(window).OfType<Button>().Single(button=>button.Name=="ConnectDisplays");
                async Task ClickWhenReady(Button button)
                {
                    for(var retry=0;retry<50&&!button.Enabled;retry++)await Task.Delay(100);
                    Require(button.Enabled&&button.Visible,$"Windows action is unavailable: {button.Text}");
                    button.PerformClick();
                }
                foreach(var index in new[]{1,0,1,0})
                {
                    VisitSettings(window,settings=>{
                        Children(settings).OfType<Button>().Single(button=>button.Name=="DeviceSettingsTab").PerformClick();
                        Children(settings).OfType<ComboBox>().Single(box=>box.Name=="DisplayMode").SelectedIndex=index;
                    });
                    var expected=index==1?"mirror":"extend";
                    var timer=System.Diagnostics.Stopwatch.StartNew();
                    await ClickWhenReady(connect);
                    BoxStatus status;
                    do
                    {
                        await Task.Delay(500);
                        status=await client.Status();
                        if(status.LastError is not null)throw new BoxRequestException(status.LastError);
                        if(status.Layout==expected&&status.State is "rendering_unverified" or "streaming")break;
                    } while(timer.Elapsed<TimeSpan.FromSeconds(40));
                    var labels=string.Join(" | ",Children(layout).OfType<Label>().Where(label=>label.Text.Contains('\n')||label.ForeColor==ScreenBridgeTheme.Warning).Select(label=>label.Text.Replace('\n',' ')));
                    Require(status.Layout==expected&&status.State is "rendering_unverified" or "streaming",$"The Windows window did not start {expected}. Receiver {status.State}. {labels}");
                    Console.WriteLine($"Windows window selected {expected}, decoded after {timer.Elapsed.TotalSeconds:F2} s");
                    await Task.Delay(800);
                }
                if(args.Contains("--fault-recovery"))
                {
                    var previous=(await client.Status()).RequestId;
                    Console.WriteLine("RECOVERY ARMED");
                    await Console.In.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(20));
                    var timer=System.Diagnostics.Stopwatch.StartNew();
                    BoxStatus status;
                    do
                    {
                        await Task.Delay(500);
                        status=await client.Status();
                    } while((status.RequestId==previous||status.Layout!="extend"||status.State is not ("rendering_unverified" or "streaming"))&&timer.Elapsed<TimeSpan.FromSeconds(35));
                    Require(status.RequestId!=previous&&status.Layout=="extend"&&status.State is "rendering_unverified" or "streaming","The Windows window did not recover after the Wyse player stopped");
                    Console.WriteLine($"Windows restored the extended stream in {timer.Elapsed.TotalSeconds:F2} s");
                }
                await ClickWhenReady(connect);
                await Task.Delay(3500);
                Require((await client.Status()).State=="paused","The Windows window did not leave the receiver paused");
                Console.WriteLine("Mirror / extend switching and pause passed from the Windows window");
                completion.TrySetResult();
            }
            catch(Exception error) { completion.TrySetException(error); }
            finally { window.ForceCloseForTest(); }
        };
        Application.Run(window);
    });
    thread.SetApartmentState(ApartmentState.STA);
    thread.IsBackground=true;
    thread.Start();
    try { await completion.Task.WaitAsync(TimeSpan.FromMinutes(4)); }
    finally
    {
        await client.Stop();
        Require(thread.Join(TimeSpan.FromSeconds(8)),"The managed Windows window did not shut down");
    }
    return;
}
if(args.SequenceEqual(["--secondary-marker-check"]))
{
    var virtualScreen=WindowsDisplay.Find()??throw new Exception("VDD target missing");
    var path=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"ScreenBridge","device.json");
    using var client=MainWindow.ReadPairing(path).Client;
    var current=await client.Status();Require(current.State=="paused","The receiver is already in use");
    WindowsDisplay.Apply(virtualScreen,Profiles.Baseline);
    try
    {
        await client.Presence("online");
        await client.Apply(current.DisplayGeneration,Profiles.Baseline,"extend");
        for(int i=0;i<30;i++)
        {
            await Task.Delay(400);current=await client.Status();
            if(current.LastError is not null)throw new BoxRequestException(current.LastError);
            if(current.State=="rendering_unverified")break;
        }
        Require(current.State=="rendering_unverified","Secondary stream decoder did not start");
        Console.WriteLine("Secondary stream active");
        await Console.In.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(30));
        current=await client.Status();Console.WriteLine($"Receiver state before stop: {current.State}");
    }
    finally { await client.Stop(); }
    return;
}
if(args.Length==2&&args[0]=="--mirror-cycle")
{
    var count=int.Parse(args[1]);Require(count is >=1 and <=12,"Expected 1–12 cycles");
    var path=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"ScreenBridge","device.json");
    using var client=MainWindow.ReadPairing(path).Client;
    Require((await client.Status()).State=="paused","The receiver is already in use");
    CaptureGuard.VerifyMirror();
    for(int i=0;i<count;i++)
    {
        var elapsed=System.Diagnostics.Stopwatch.StartNew();
        var current=await client.Status();
        try
        {
            await client.Presence("online");
            var applied=await client.Apply(current.DisplayGeneration,Profiles.Baseline,"mirror");
            Require(applied.Layout=="mirror"&&applied.State=="starting","Mirror request did not start");
            for(int sample=0;sample<40;sample++)
            {
                await Task.Delay(350);current=await client.Status();
                if(current.LastError!=null)throw new BoxRequestException(current.LastError);
                if(current.State is "rendering_unverified" or "streaming")break;
            }
            Require(current.State is "rendering_unverified" or "streaming","The decoder did not start");
            Console.WriteLine($"Cycle {i+1}: decoded remote stream in {elapsed.ElapsedMilliseconds} ms");
            await Task.Delay(1200);
        }
        finally { Require((await client.Stop()).State=="paused","Windows could not pause the session"); }
        Require((await client.Presence("online")).State=="paused","Presence unexpectedly resumed a paused receiver");
    }
    Console.WriteLine($"Passed: {count} Windows-initiated mirror cycles with pause and explicit reconnect.");
    return;
}
if(args.SequenceEqual(["--mirror-reconnect"]))
{
    var path=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"ScreenBridge","device.json");
    using var client=MainWindow.ReadPairing(path).Client;
    var current=await client.Status();Require(current.State=="paused","The receiver is already in use");
    CaptureGuard.VerifyMirror();
    try
    {
        await client.Presence("online");
        var applied=await client.Apply(current.DisplayGeneration,Profiles.Baseline,"mirror");
        Require(applied.Layout=="mirror"&&applied.State=="starting","Mirror request did not start");
        for(int i=0;i<20;i++)
        {
            await Task.Delay(700);current=await client.Status();
            if(current.LastError!=null)throw new BoxRequestException(current.LastError);
            if(current.State is "rendering_unverified" or "streaming")break;
        }
        Require(current.State is "rendering_unverified" or "streaming","Saved pairing could not start mirror");
        Console.WriteLine("Mirror active");
        await Console.In.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(20));
    }
    finally { Require((await client.Stop()).State=="paused","Windows could not stop mirror"); }
    return;
}
if(args.Length==2&&args[0] is "--host-status" or "--prepare-host")
{
    var address=IPAddress.Parse(args[1]);
    var readiness=args[0]=="--host-status"?await HostComponents.CheckAsync(address):await HostComponents.StartAndCheckAsync(address);
    Console.WriteLine($"Sunshine: {readiness.Sunshine}, virtual driver: {readiness.DriverPresent}, active virtual display: {readiness.Display is not null}, route: {readiness.Address}");
    Require(readiness.Sunshine,"Sunshine did not pass GameStream health check");
    return;
}
if(args.Length==3&&args[0] is "--probe" or "--mirror-handoff")
{
    var fingerprint=args[2];var pin=Console.ReadLine()??throw new Exception("Missing temporary test PIN");
    using var publicClient=new BoxClient(args[1],fingerprint);var info=await publicClient.Info();Require(info.Pairing,"Temporary receiver not available for pairing");
    var token=await publicClient.Pair(pin);using var pairedClient=new BoxClient(args[1],fingerprint,token);
    var status=await pairedClient.Status();Require(status.Paired&&status.Display.Current.Width==1920,"Unexpected receiver mode or state");
    if(info.ExclusiveSession)await pairedClient.AcquireLease(CancellationToken.None);
    if(args[0]=="--mirror-handoff")
    {
        bool retained=false;
        try
        {
            CaptureGuard.VerifyMirror();
            await pairedClient.Presence("online");
            var applied=await pairedClient.Apply(status.DisplayGeneration,Profiles.Baseline,"mirror");
            Require(applied.Layout=="mirror"&&applied.State=="starting","Mirror request did not start");
            for(int i=0;i<20;i++)
            {
                await Task.Delay(700);status=await pairedClient.Status();
                if(status.LastError!=null)throw new BoxRequestException(status.LastError);
                if(status.State is "rendering_unverified" or "streaming")break;
            }
            Require(status.State is "rendering_unverified" or "streaming","Receiver did not start decoding");
            Console.WriteLine("Windows started the verified mirror session without receiver input.");
            await Task.Delay(4800);
            var paused=await pairedClient.Stop();Require(paused.State=="paused","Windows could not stop the mirror session");
            MainWindow.SavePairing(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"ScreenBridge"),args[1],fingerprint,token);
            retained=true;
            Console.WriteLine("Windows stopped the session, and the receiver pairing was saved for the tray.");
        }
        finally { if(!retained)await pairedClient.Unpair();else await pairedClient.ReleaseLease(); }
        return;
    }
    Require((await pairedClient.Stop()).State=="paused","Pause failed");Require((await pairedClient.Presence("online")).State=="paused","Presence resumed paused box");
    await pairedClient.Unpair();try{await pairedClient.Status();throw new Exception("Revoked credential accepted");}catch(BoxRequestException ex) when(ex.Code=="AUTH_EXPIRED"){}
    Console.WriteLine("Passed: real Windows-to-Wyse TLS pinning, pairing, display status, pause, presence and revocation.");return;
}
var screen=new DisplayInfo("DP-3",597,336,new Mode(2560,1440,59.94),[new(2560,1440,59.94),new(1920,1080,60)]);
await TestHostCaptureDiagnostics();
TestGpuPolicy();
TestGpuMaintenance();
await TestConnectPreparation();
{
    var vdd=new WindowsDisplay.PrimaryPath("vdd",new(0,0,800,600),true,true);
    var panel=new WindowsDisplay.PrimaryPath("internal",new(-1366,-120,1366,768),false,false);
    var external=new WindowsDisplay.PrimaryPath("external",new(-1366,648,1920,1080),false,false);
    var side=new WindowsDisplay.PrimaryPath("side",new(800,0,1080,1080),false,true);
    var shifted=WindowsDisplay.PlanPhysicalPrimary([vdd,panel,side],null);
    Require(shifted is [ { Primary:false }, { Primary:true }, { Primary:false } ] &&
        shifted[0].Bounds==new Rectangle(1366,120,800,600) && shifted[1].Bounds==new Rectangle(0,0,1366,768) &&
        shifted[2].Bounds==new Rectangle(2166,120,1080,1080),"Physical primary must preserve all offsets and sizes");
    Require(WindowsDisplay.PlanPhysicalPrimary(shifted!,null)==null,"A physical primary must remain unchanged");
    Require(WindowsDisplay.PlanPhysicalPrimary([vdd,panel,external],null)==null &&
        WindowsDisplay.PlanPhysicalPrimary([vdd,panel,external],"EXTERNAL")?[2].Primary==true &&
        WindowsDisplay.PlanPhysicalPrimary([vdd,panel],"external")==null,"Do not guess a missing or ambiguous physical anchor");
    Require(WindowsDisplay.PlanPhysicalPrimary([vdd,side],null)==null &&
        WindowsDisplay.PlanPhysicalPrimary([vdd,panel with {Bounds=vdd.Bounds}],null)==null &&
        WindowsDisplay.PlanPhysicalPrimary([vdd,panel with {Monitor=vdd.Monitor}],null)==null &&
        WindowsDisplay.PlanPhysicalPrimary([vdd,panel with {Bounds=new(-1,0,100,100)}],null)==null,
        "Reject headless, mirrored, duplicated and overlapping display paths");
    Console.WriteLine("Passed: physical primary recovery and ambiguous topology rejection.");
    var fixedScreen = new WindowsDisplay.PhysicalTarget("DISPLAY1","PCI","Physical",new Rectangle(0,0,1366,768),"panel",true);
    Require(WindowsDisplay.NeedsPrimaryStage(fixedScreen,new Point(-1366,0)) &&
        WindowsDisplay.NeedsPrimaryStage(fixedScreen,new Point(0,1080)) &&
        !WindowsDisplay.NeedsPrimaryStage(fixedScreen,Point.Empty) && !WindowsDisplay.NeedsPrimaryStage(fixedScreen,null) &&
        !WindowsDisplay.NeedsPrimaryStage(fixedScreen with{Primary=false},new Point(-1366,0)),
        "Only a saved physical origin conflicting with the live primary should be re-staged");
    var targetVdd=new WindowsDisplay.Target("DISPLAY3","Root\\MttVDD","Virtual Display Driver",new(1366,0,1080,1080),"virtual-path");
    var replacedVdd=targetVdd with {MonitorId="different-path"};
    Require(WindowsDisplay.VerifiedSecondary(targetVdd,[targetVdd])==targetVdd &&
        WindowsDisplay.VerifiedSecondary(targetVdd,[]) is null &&
        WindowsDisplay.VerifiedSecondary(targetVdd,[replacedVdd]) is null &&
        WindowsDisplay.VerifiedSecondary(targetVdd,[targetVdd with {Bounds=new(0,0,1080,1080)}]) is null &&
        WindowsDisplay.VerifiedSecondary(targetVdd,[targetVdd with {Name="DISPLAY4"}]) is null &&
        WindowsDisplay.VerifiedSecondary(targetVdd,[targetVdd,targetVdd]) is null,
        "Never pass a stale, missing, ambiguous or primary virtual target to capture after changing modes");
    Console.WriteLine("Passed: saved primary drift after a mode change and stale virtual capture rejection.");
    var renamed = targetVdd with {Name="DISPLAY40"};
    var captureId = Guid.NewGuid();
    SetupPayload.DisplayOutput captured = new(renamed.Name,renamed.MonitorId!,captureId);
    var attempts = 0;
    var recovered = await MultiDisplay.WaitForCaptureSources(() => Task.FromResult(WindowsDisplay.VerifiedCaptureSecondary(
        targetVdd, ++attempts == 1 ? [] : [renamed], captureId, [captured])), value=>value is not null, CancellationToken.None);
    Require(recovered==renamed && attempts==2 &&
        WindowsDisplay.VerifiedCaptureSecondary(targetVdd,[renamed],Guid.NewGuid(),[captured]) is null &&
        WindowsDisplay.VerifiedCaptureSecondary(targetVdd,[renamed],captureId,[captured,captured with {Source="DISPLAY41",Id=Guid.NewGuid()}]) is null &&
        WindowsDisplay.VerifiedCaptureSecondary(targetVdd,[renamed with {Bounds=new(0,0,960,1080)}],captureId,[captured]) is null &&
        WindowsDisplay.UniqueSecondary(targetVdd,[replacedVdd]) is null,
        "Re-enumeration must preserve the route's unique path and capture GUID, including when detaching a recycled DISPLAY name");
    Console.WriteLine("Passed: delayed split capture recovery and rejection of reused display names or GUIDs.");
    // A mode commit can exchange DISPLAY names without moving either monitor path.
    var otherTouch=targetVdd with {MonitorId="virtual-other",Name="DISPLAY40",Bounds=new(-1080,-480,1080,1080)};
    var recycled=otherTouch with {Name=targetVdd.Name};
    foreach(var live in new[]{new[]{recycled,renamed},new[]{renamed,recycled}})
    {
        Require(WindowsDisplay.UniqueSecondary(targetVdd,live)==renamed && WindowsDisplay.UniqueSecondary(otherTouch,live)==recycled &&
            WindowsDisplay.FindLayoutTarget(targetVdd.MonitorId,targetVdd.Name,live)==renamed &&
            WindowsDisplay.FindLayoutTarget("missing",targetVdd.Name,live)==null &&
            WindowsDisplay.FindLayoutTarget(null,targetVdd.Name,live)==recycled,
            "Recycled device names must never override a known virtual monitor path");
    }
    var atOrigin=targetVdd with {Bounds=new(0,0,1080,1080)};
    Require(WindowsDisplay.FindLayoutTarget(atOrigin.MonitorId,null,[atOrigin])==atOrigin &&
        WindowsDisplay.UniqueSecondary(atOrigin,[atOrigin])==null,"Only placement may use a new monitor at the origin");
    var touchA=new MultiDisplay.TouchRoute("primary~1",48989,renamed,captureId);
    var touchB=new MultiDisplay.TouchRoute("primary~4",49021,recycled,Guid.NewGuid());
    var secondCapture=new SetupPayload.DisplayOutput(recycled.Name,recycled.MonitorId!,touchB.CaptureId);
    Require(MultiDisplay.TouchCapturesMatch([touchA,touchB],[secondCapture,captured]) &&
        !MultiDisplay.TouchCapturesMatch([touchA],[captured with{Id=Guid.NewGuid()}]) &&
        !MultiDisplay.DistinctTouchTargets([touchA,touchB with{Target=renamed}]) &&
        !MultiDisplay.DistinctTouchTargets([touchA,touchB with{Port=touchA.Port}]) &&
        !MultiDisplay.DistinctTouchTargets([touchA,touchB with{CaptureId=captureId}]) &&
        !MultiDisplay.DistinctTouchTargets([touchA,touchB with{Target=recycled with{MonitorId="VIRTUAL-PATH"}}]),
        "Reject duplicate touch destinations or a new capture behind a reused display");
    foreach(var bounds in new Rectangle[]{new(-1080,0,1080,960),new(1920,-480,1080,960),new(-1920,-1080,640,1080),
        new(-1280,-1080,1280,1080),new(1920,0,1080,1920),new(1920,0,1080,2160),new(0,-1440,2560,1440)})
    {
        for(var x=0;x<bounds.Width;x++)
        {
            var nx=(int)MathF.Round((float)x/(bounds.Width-1)*65535);
            Require(ReceiverTouchInjector.Map(bounds,nx,0)==new Point(bounds.Left+x,bounds.Top),"Touch X drifted off the rendered pixel");
        }
        for(var y=0;y<bounds.Height;y++)
        {
            var ny=(int)MathF.Round((float)y/(bounds.Height-1)*65535);
            Require(ReceiverTouchInjector.Map(bounds,65535,ny)==new Point(bounds.Right-1,bounds.Top+y),"Touch Y drifted off the rendered pixel");
        }
    }
    Console.WriteLine("Passed: touch capture identity, swapped display names, duplicate targets and 18,400 normalized axis positions.");
}
var primaryCapture=Guid.NewGuid();
var virtual1=Guid.NewGuid();
var virtual2=Guid.NewGuid();
var virtual3=Guid.NewGuid();
var lowMode=new Mode(1280,720,59.94);
var display2=new DisplayInfo("HDMI1",0,0,new Mode(1366,768,59.79),[new Mode(1366,768,59.79),lowMode],EdidSha256:"output-2");
var display3=screen with {Connector="DP-4",EdidSha256="output-3"};
DisplayLayoutPlan.VirtualDisplay[] virtuals=[new("monitor-1",virtual1,[new(1920,1080,60)]),
    new("monitor-2",virtual2,[new(1280,720,60)]),new("monitor-3",virtual3,[new(1920,1080,60)])];
DisplayLayoutPlan.Binding[] bindings=[new("DP-3",null,"monitor-1",0),new("HDMI1","output-2","monitor-2",2),new("DP-4","output-3","monitor-3",1)];
var plan=DisplayLayoutPlan.Create([display3,display2,screen],virtuals,bindings,primaryCapture);
Require(plan.Routes.Count==3&&plan.Unavailable.Count==0,"Three independently mapped displays did not get routes");
Require(plan.Routes.Select(route=>route.VideoPort).SequenceEqual([48989,49021,49053]),"Sunshine port families overlap or depend on enumeration order");
Require(plan.Routes.Single(route=>route.Connector=="HDMI1").Profile.Width==1280,"Second display did not negotiate its shared 720p mode");
var missing=DisplayLayoutPlan.Create([screen,display2,display3],virtuals[..2],bindings,primaryCapture);
Require(missing.Routes.Count==2&&missing.Unavailable.SequenceEqual(["DP-4"]),"An absent virtual display affected independent routes");
Require(missing.Routes.Single(route=>route.Connector=="HDMI1").VideoPort==49053,"An unrelated display loss changed a surviving port");
var wrong=DisplayLayoutPlan.Create([screen,display2],virtuals,bindings,virtual1);
Require(wrong.Unavailable.Contains("DP-3")&&!wrong.Routes.Any(route=>route.CaptureId==virtual1),"A route selected the physical primary capture target");
var duplicate=DisplayLayoutPlan.Create([screen,display2],virtuals,[new("DP-3",null,"monitor-1",0),new("HDMI1","output-2","monitor-1",1)],primaryCapture);
Require(duplicate.Routes.Count==0,"A virtual monitor was assigned to multiple outputs");
var replaced=DisplayLayoutPlan.Create([screen,display2 with {EdidSha256="replacement"}],virtuals,bindings,primaryCapture);
Require(replaced.Unavailable.SequenceEqual(["HDMI1"]),"A replacement monitor inherited a verified binding");
var reassigned=DisplayLayoutPlan.Bind([screen,display3],virtuals[..2],bindings);
Require(reassigned.Single(binding=>binding.Connector=="DP-3")==bindings[0]&&
    reassigned.Single(binding=>binding.Connector=="DP-4").MonitorPath=="monitor-2", "Hot-plugged output should use a free monitor without renumbering a healthy route");
var reservations=new DisplayReservations();
var deskA=reservations.Bind("receiver-a",[screen,display2],virtuals,[]);
var deskB=reservations.Bind("receiver-b",[screen],virtuals,[]);
Require(reservations.Snapshot("receiver-a").SequenceEqual(deskA)&&reservations.Snapshot("receiver-b").SequenceEqual(deskB),
    "Independent retries must read only their receiver's existing virtual monitor assignments");
Require(deskA.Length==2&&deskB.Length==1&&reservations.Required("receiver-a",1)==2&&
    deskA.All(binding=>binding.Slot!=deskB[0].Slot&&binding.MonitorPath!=deskB[0].MonitorPath),
    "Two receivers with the same connector name received conflicting Windows resources");
var stillConnected=reservations.Bind("receiver-a",[screen],virtuals,deskA);
var reused=reservations.Bind("receiver-c",[screen],virtuals,[]);
Require(stillConnected.Single()==deskA.Single(binding=>binding.Connector==screen.Connector)&&reused.Length==1,
    "The released screen should be available to another receiver without moving the surviving display");
var savedOptions=new ReceiverPreferences([OutputSelection.From(display2)],ResumeAtSignIn:true,ResumeRequested:true);
{
    var external = new WindowsDisplay.Target("DISPLAY2","driver","VDD",new(1920,0,960,1080),"unmanaged");
    var live = new List<WindowsDisplay.Target>{external};
    WindowsDisplay.Target Enable(string path) { var t=external with {Name=$"DISPLAY{live.Count+2}",MonitorId=path}; live.Add(t); return t; }
    var canDetach=true;
    var pool=new DisplayReservations(()=>live.ToArray(),t=>canDetach && live.Remove(t));
    var right = screen with {Connector="DP1~2"};
    var left = screen with {Connector="DP1~1"};
    for (var cycle=0;cycle<20;cycle++)
    {
        using (pool.DeferCleanup())
        {
            var baseline=live.Select(t=>t.MonitorId).ToHashSet(StringComparer.OrdinalIgnoreCase);
            Enable("monitor-1"); Enable("monitor-2"); Enable("monitor-3");
            pool.TrackEnabled(baseline);
            var a=pool.Bind("a",[left,right],virtuals,[]);
            var b=pool.Bind("b",[screen],virtuals,[]);
            using(pool.DeferCleanup()) pool.Retain("a",new HashSet<string>{left.Connector});
            Require(live.Count==4,"An unfinished batch must protect pending routes");
            // First right-side launch failed. Reclaim the allocation at batch exit.
            Require(a.Length==2 && b.Length==1,"Missing provisional routes");
        }
        Require(live.Count==3 && live.Contains(external),"Partial launch failure leaked a display or removed an unrelated display");
        var leftBefore=pool.Snapshot("a").Single(); var otherBefore=pool.Snapshot("b").Single();
        var released=virtuals.Single(v=>live.All(t=>t.MonitorId!=v.MonitorPath));
        Enable(released.MonitorPath);
        var retry=pool.Bind("a",[right],virtuals,[],onlyConnector:right.Connector).Single();
        Require(retry.MonitorPath==released.MonitorPath && retry.Slot!=leftBefore.Slot && retry.Slot!=otherBefore.Slot &&
            pool.Snapshot("a").Contains(leftBefore) && pool.Snapshot("b").Single()==otherBefore,"Targeted retry displaced a sibling route");
        pool.Release("a"); Require(live.Count==2,"Disconnect did not preserve precisely the other receiver and unmanaged display");
        canDetach=false; pool.Release("b"); Require(live.Count==2,"Failed detach was reported as successful");
        canDetach=true; pool.Trim(); Require(live.SequenceEqual([external]),"Failed detach could not be retried");
        try { using var canceled=pool.DeferCleanup(); Enable(released.MonitorPath); pool.TrackEnabled(new HashSet<string?>{external.MonitorId}); throw new OperationCanceledException(); }
        catch(OperationCanceledException) { }
        Require(live.SequenceEqual([external]),"Cancellation before route assignment leaked a virtual monitor");
    }
    Console.WriteLine("Passed: 20 split switch, partial failure, retry, cancellation and disconnect cycles with an unrelated monitor.");
}
{
    const string worker="Wyse-test", identity="Info: config: 'sunshine_name' = Wyse-test\n";
    const string fatal="Fatal: Unable to find display or encoder during startup.\n";
    const string dxgi="Error: DuplicateOutput failed with 0x887A0022\n";
    const string missingCapture="Error: Configured capture target unavailable; skipping encoder probe\n";
    const string ready="Info: Found H.264 encoder: libx264 [software]\n";
    static ManagedCapture.VideoStartup Parse(string input) => ManagedCapture.ReadVideoStartup(new StringReader(input),worker);
    Require(Parse(identity+missingCapture+fatal+"Info: Configuration UI available")==ManagedCapture.VideoStartup.TargetUnavailable &&
        Parse(identity+dxgi+fatal)==ManagedCapture.VideoStartup.DxgiUnavailable && Parse(identity+fatal)==ManagedCapture.VideoStartup.EncoderUnavailable &&
        Parse(identity+dxgi+ready)==ManagedCapture.VideoStartup.Ready && Parse(fatal+ready+identity)==ManagedCapture.VideoStartup.Pending &&
        Parse(identity+"Info: Configuration UI available")==ManagedCapture.VideoStartup.Pending,"Start must use video evidence from this worker only");
    Console.WriteLine("Passed: current worker video readiness, missing capture display and encoder failure classification.");
}
{
    var panel=new DisplayInfo("DP1",500,300,new Mode(2560,1440,60),[new Mode(2560,1440,60)],Active:true,EdidSha256:"panel");
    var split=DisplaySplitPlan.Create(panel,2,1) with {ColumnWeights=[1,2]};
    var regions=split.Calculate(panel.Current);
    Require(regions[0].Width==854&&regions[1].Width==1706&&regions[1].X==854&&regions.All(r=>r.ModeSupported),
        "1:2 split geometry must use shared even boundaries");
    var small=split.Calculate(new Mode(1366,768,60));
    Require(small[0].Width==456&&!small[0].ModeSupported&&small[1].Width==910,"Unsupported small split must remain visible in the preview");
    var odd=split.Calculate(new Mode(1367,769,60));
    Require(odd.Sum(r=>r.Width)==1366&&odd.All(r=>r.Height==768),"Odd parent must leave an explicit pixel border");
    var grid=DisplaySplitPlan.Create(panel,3,3);
    var cells=grid.Calculate(panel.Current);
    Require(cells.Length==9&&cells[1].Width==852&&cells[3].Y==480&&DisplaySplitPlan.MinimumBitrate(cells)==72000,
        "Nine-grid geometry or bitrate floor is inconsistent");
    var merged=grid.Merge([1,4,7]).Merge([2,3,5,6,8,9]);
    Require(merged.Calculate(panel.Current).SequenceEqual(regions),"Rectangular grid merges must reproduce the same split geometry");
    var separate=merged.Split(1);
    Require(separate.Calculate(panel.Current).Length==4,"Separating merged slots must restore their cells");
    try { grid.Merge([1,2,4]);throw new Exception("L-shaped merge accepted"); }catch(ArgumentException){}
    var serialized=JsonSerializer.Serialize(savedOptions with {SplitPlans=[split]});
    var restored=JsonSerializer.Deserialize<ReceiverPreferences>(serialized)!;
    Require(restored.SplitPlans is { Length:1 }&&restored.SplitPlans[0].Calculate(panel.Current).SequenceEqual(regions)&&restored.Selected!.SequenceEqual(savedOptions.Selected!),
        "Split draft must persist independently of the current display selection");
    var mode=new Mode(1920,1080,60);
    var phone=panel with { Connector="android-panel", Current=mode, Modes=[mode] };
    var phonePlan=DisplaySplitPlan.Create(phone,2,1) with {ColumnWeights=[1,2]};
    var phoneStatus=new BoxStatus("phone",1,"waiting_host",phone,null,null,null,true,null,null,[phone],SplitPlayback:true);
    {
        var original=phone with { Active=true,Rotation=0 };
        var config=new ReceiverConfig("receiver",7,"",null,null,"session-1");
        var before=phoneStatus with { Config=config, Displays=[original] };
        var after=before with { DisplayGeneration=3, Config=config with {Cursor="session-3"} };
        Require(MainWindow.VerifiedRotationRollback(before,original,after),"A completed receiver timeout must allow reconnect");
        foreach(var invalid in new[]{after with {DeviceId="replaced"},after with {Paired=false},
            after with {Config=config with {Rotating=original.Connector}},after with {Config=config with {Revision=8}},
            after with {Config=config with {Epoch="new"}},after with {LastError="ORIENTATION_RESTORE_FAILED"},
            after with {Displays=[original with {Rotation=180}]},after with {Displays=[original with {EdidSha256="another"}]},
            after with {Displays=[original with {Current=new Mode(1080,1920,60)}]}})
            Require(!MainWindow.VerifiedRotationRollback(before,original,invalid),"Rejected an unverified orientation rollback");
        var attempts=0;
        var readyCount=await MultiDisplay.WaitForCaptureSources(()=>Task.FromResult(++attempts==1?1:4),count=>count>=4,CancellationToken.None);
        Require(readyCount==4 && attempts==2,"An incomplete capture snapshot should be retried before allocation");
        using var stopProbe=new CancellationTokenSource();
        stopProbe.Cancel();
        try { await MultiDisplay.WaitForCaptureSources(()=>Task.FromResult(++attempts),_=>false,stopProbe.Token);throw new Exception("Cancelled probe ran"); }
        catch(OperationCanceledException) when(stopProbe.IsCancellationRequested) { }
        Require(attempts==2,"A cancelled connection should not probe the desktop");
        var staged=new List<WindowsDisplay.DisplayPlacement>{new("DP1",1920,0)};
        var bounds=new Rectangle(0,0,1080,960);
        MainWindow.IncludePendingVirtualDisplays(staged,
            [new("DP1","","",bounds,"one"),new("MI-top","","",bounds,"two"),new("MI-bottom","","",bounds,"three"),
             new("other","","",bounds,"outside"),new("unknown","","",bounds,null)],
            new HashSet<string>{"one","two","three"},[new(0,0,1920,1080),new(1920,0,1920,1080)]);
        Require(staged.Count==3 && staged[1].DeviceName=="MI-top" && staged[1].X==3840 && staged[2].X==4920,
            "A partial mode commit must retain both pending virtual displays without touching unrelated paths");
        Console.WriteLine("Passed: receiver timeout rollback verification, delayed capture enumeration and cancellation.");
    }
    var applied=new ReceiverPreferences([OutputSelection.From(phone)],SplitPlans:[phonePlan with {ColumnWeights=[1,1]}],UseSplit:true,ActiveSplitPlan:phonePlan);
    var selectedRegions=applied.Eligible(phoneStatus);
    Require(selectedRegions.Select(region=>region.Current.Width).SequenceEqual([640,1280])&&selectedRegions.All(region=>region.Parent==phone.Connector),
        "An edited draft must not replace the committed region widths");
    Require(!applied.MatchesAppliedSplit(phoneStatus)&&applied.MatchesAppliedSplit(phoneStatus with {SplitDisplays=selectedRegions})&&
        !applied.MatchesAppliedSplit(phoneStatus with {SplitDisplays=[selectedRegions[0],selectedRegions[1] with {X=642}]}),
        "Playback must use receiver-confirmed geometry and reject shifted or missing acknowledgements");
    {
        Require(SplitLayoutPresets.TryParse(" 0.5：1 : 0.5 ",2560,out var axis) && axis.SequenceEqual([1,2,1]),"Fractional and localized ratios");
        foreach(var bad in new[]{"",":1","1::2","1:","1:0","-1:2","2.:","1:0.00001","1:32768","1:2:3:4:5:6:7:8:9","1e2:1"})
            Require(!SplitLayoutPresets.TryParse(bad,2560,out _),"Invalid split ratio accepted: "+bad);
        var twoRows=DisplaySplitPlan.Create(panel,1,2) with {PlaybackFps=45};
        Require(twoRows.Slots.Select(s=>s.Id).SequenceEqual([1,4]),"Existing stacked screen IDs changed");
        var resized=twoRows.WithAxis(panel,true,axis);
        Require(resized.PlaybackFps==45 && resized.Slots.Length==6 && resized.RowWeights.SequenceEqual([1,1]),"Changing columns must preserve rows and FPS");
        var combined=resized.Merge([1,4]);
        Require(combined.WithAxis(panel,true,[3,1,1]).Slots==combined.Slots,"Editing fixed-size grid must keep merges");
        for(var nx=1;nx<=8;nx++)for(var ny=1;ny<=8;ny++)
        {
            var test=DisplaySplitPlan.Create(panel,nx,ny);
            var gridCells=test.Calculate(new Mode(2561,1441,60));
            Require(gridCells.Length==nx*ny && gridCells.Sum(c=>c.Width*c.Height)==2560*1440,"Custom grid coverage");
            if(nx*ny>1)Require(test.Merge(gridCells.Select(c=>c.Id)).Split(1).Calculate(panel.Current).Length==nx*ny,"Merge and separate large grid");
        }
        Console.WriteLine("Passed: 64 custom grid shapes, ratio input, even pixel edges, merge and legacy slot identity.");
    }
    using(var dialog=new DisplaySplitDialog("192.0.2.10",[panel],[],32000,false,_=>Task.FromResult<SplitPreview?>(null),Control.DefaultFont,SystemIcons.Application))
    {
        dialog.Show();Application.DoEvents();
        var preset=Children(dialog).OfType<ComboBox>().Single(c=>c.Name=="SplitPreset");
        var columns=Children(dialog).OfType<TextBox>().Single(c=>c.Name=="SplitColumns");
        var rows=Children(dialog).OfType<TextBox>().Single(c=>c.Name=="SplitRows");
        var pixels=Children(dialog).OfType<Label>().Single(c=>c.Name=="SplitColumnPixels");
        var canvas=Children(dialog).OfType<SplitLayoutCanvas>().Single();
        var gridView=Children(dialog).OfType<DataGridView>().Single(c=>c.Name=="SplitRegions");
        var save=Children(dialog).OfType<Button>().Single(c=>c.Name=="SaveSplitPlan");
        Require(preset is DarkComboBox&&!columns.Enabled&&!rows.Enabled,"Split dialog should use the dashboard theme and disable single-axis inputs");
        preset.SelectedIndex=7;
        Require(columns.Enabled&&rows.Enabled,"Choosing Custom from full screen must enable both inputs");
        columns.Text="1:2:1";rows.Text="1：1";
        Require(gridView.Rows.Count==6 && pixels.Text=="640 / 1280 / 640 px" && preset.SelectedIndex==7,"Custom ratios must reshape both axes");
        preset.SelectedIndex=2;
        Require(gridView.Rows.Count==2&&gridView.Rows[0].Cells[2].Value?.ToString()=="854 × 1440"&&pixels.Text=="854 / 1706 px"&&columns.Enabled&&!rows.Enabled,
            "Ratio preset must update editors, segment pixels and preview rows");
        gridView.Rows[1].Cells[0].Value=false;
        gridView.ClearSelection();gridView.Rows[1].Selected=true;
        columns.Text="2：4";
        Require(preset.SelectedIndex==2&&ReferenceEquals(gridView.SelectedRows[0],gridView.Rows[1]),
            "Equivalent ratios should recognize the preset and keep the selected row");
        columns.Text="0:2";
        Require(!save.Enabled&&pixels.Text=="854 / 1706 px"&&gridView.Rows[0].Cells[2].Value?.ToString()=="854 × 1440",
            "Invalid ratio should pause saving and retain the last valid preview");
        columns.Text="1:3";
        Require(save.Enabled&&preset.SelectedIndex==7&&gridView.Rows[0].Cells[2].Value?.ToString()=="640 × 1440"&&pixels.Text=="640 / 1920 px",
            "Custom ratio edit must immediately calculate the mode and refresh its preset label");
        void Mouse(string method,MouseButtons button,int x,int y)=>typeof(SplitLayoutCanvas).GetMethod(method,
            System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!.Invoke(canvas,[new MouseEventArgs(button,1,x,y,0)]);
        var box=canvas.Viewport();
        int x=(int)Math.Round(box.Left+box.Width/4), y=(int)Math.Round(box.Top+box.Height/2);
        Mouse("OnMouseDown",MouseButtons.Left,x,y);
        Mouse("OnMouseMove",MouseButtons.Left,(int)Math.Round(box.Left+box.Width/2),y);
        Mouse("OnMouseUp",MouseButtons.Left,(int)Math.Round(box.Left+box.Width/2),y);
        var draft=dialog.Plans.Single();
        var width=draft.Calculate(panel.Current)[0].Width;
        Require(width is >1240 and <1320&&columns.Text==string.Join(':',draft.ColumnWeights)&&pixels.Text==$"{width} / {2560-width} px"&&
            gridView.Rows[0].Cells[2].Value?.ToString()==$"{width} × 1440"&&!draft.Slots[1].Selected&&gridView.Rows[1].Selected,
            "Dragging must commit the same ratio and pixel sizes to every view without changing checked or selected rows");
        Mouse("OnMouseDown",MouseButtons.Left,(int)Math.Round(box.Left+box.Width/5),y);
        Require(gridView.SelectedRows.Count==1&&gridView.Rows[0].Selected&&!dialog.Plans.Single().Slots[1].Selected,
            "Clicking a canvas region must select its row without toggling the playback checkbox");
        preset.SelectedIndex=3;
        Require(!dialog.Plans.Single().Slots[1].Selected,"A ratio preset on the same layout must keep the playback selection");
        preset.SelectedIndex=6;
        Require(gridView.Rows.Count==9,"Nine-grid preset must expose nine regions");
        columns.Text="1:";
        rows.Text="1:2:1";
        Require(!save.Enabled&&gridView.Rows[0].Cells[2].Value?.ToString()=="854 × 360",
            "A valid row ratio must move immediately while an unrelated column edit is incomplete");
        columns.Text="1:1:1";
        Require(save.Enabled,"Completing the remaining ratio must re-enable saving");
        gridView.ClearSelection();foreach(var index in new[]{0,3,6})gridView.Rows[index].Selected=true;
        Children(dialog).OfType<Button>().Single(c=>c.Name=="MergeSplitRegions").PerformClick();
        Require(gridView.Rows.Count==7&&dialog.Plans.Single().Slots.Any(slot=>slot.Rows==3&&slot.Columns==1),"Merge action must join rectangular selected regions");
        box=canvas.Viewport();
        x=(int)Math.Round(box.Left+box.Width/6);y=(int)Math.Round(box.Top+box.Height/4);
        Mouse("OnMouseDown",MouseButtons.Left,x,y);
        Require(!canvas.Capture&&gridView.SelectedRows.Count==1&&Equals(gridView.SelectedRows[0].Tag,1),
            "An internal grid line inside a merged region cannot be dragged from the canvas");
        if(Environment.GetEnvironmentVariable("SCREENBRIDGE_SPLIT_LAYOUT_SCREENSHOT") is {Length:>0} imagePath)
        {
            preset.SelectedIndex=2;Application.DoEvents();
            using var image=new Bitmap(dialog.Width,dialog.Height);
            dialog.DrawToBitmap(image,new Rectangle(Point.Empty,dialog.Size));
            image.Save(imagePath,System.Drawing.Imaging.ImageFormat.Png);
        }
        dialog.Close();
    }
    var originalLanguage=UiLanguage.Current;
    try
    {
        UiLanguage.Current="en";
        using var splitFont=new Font("Segoe UI",10);
        using var editor=new DisplaySplitDialog("192.0.2.10",[phone],[phonePlan],20000,true,_=>Task.FromResult<SplitPreview?>(null),
            splitFont,SystemIcons.Application,canApply:true);
        editor.Show();Application.DoEvents();
        var controls=Children(editor).ToArray();
        var settingsCombos=controls.OfType<ComboBox>().ToArray();
        void CheckSettingsRow()
        {
            foreach(var combo in settingsCombos)
            {
                var bounds=combo.RectangleToScreen(combo.ClientRectangle);
                for(var parent=combo.Parent;parent is not null;parent=parent.Parent)
                {
                    var container=parent.RectangleToScreen(parent.ClientRectangle);
                    Require(bounds.Top>=container.Top&&bounds.Bottom<=container.Bottom,
                        $"{combo.Name} must fit the settings row without vertical clipping");
                }
            }
        }
        CheckSettingsRow();
        var previewCanvas=controls.OfType<SplitLayoutCanvas>().Single();
        var list=controls.OfType<DataGridView>().Single();
        var previousCanvas=previewCanvas.RectangleToScreen(previewCanvas.ClientRectangle);
        var previousList=list.RectangleToScreen(list.ClientRectangle);
        Require(previousCanvas.Right<=previousList.Left,"At regular window size, preview and list must appear side by side");
        editor.Width=editor.LogicalToDeviceUnits(690);Application.DoEvents();
        Require(previewCanvas.RectangleToScreen(previewCanvas.ClientRectangle).Bottom<list.RectangleToScreen(list.ClientRectangle).Top&&
            list.ClientSize.Width>0&&list.ClientSize.Height>0,"At narrow window size, preview and list must stack without overlap");
        CheckSettingsRow();
        var playback=settingsCombos.Single(control=>control.Name=="SplitPlaybackRate");
        playback.SelectedIndex=2;
        Require(list.Rows[0].Cells[3].Value?.ToString()=="45"&&list.Rows[1].Cells[3].Value?.ToString()=="45",
            "Choosing 45 fps must refresh every displayed row");
        editor.Close();
    }
    finally {UiLanguage.Current=originalLanguage;}
    Console.WriteLine("Passed: split ratios and pixel synchronization, real canvas dragging, stable row selection, merged boundaries and saved draft isolation.");
}
var inventory=new BoxStatus("test",1,"waiting_host",screen,null,null,null,true,null,null,[screen,display2,display3]);
Require(savedOptions.Eligible(inventory).SequenceEqual([display2]),"Only checked physical outputs may use a virtual display");
var movedScreen=display2 with {Connector="DP1",Active=true,Native=new(1366,768,59.79),Current=new(1366,768,59.79),Modes=[new(1024,768,60)]};
Require(savedOptions.Eligible(inventory with {Displays=[screen,movedScreen]}).SequenceEqual([movedScreen]),
    "A unique EDID must retain the physical screen selection after a port change");
Require(savedOptions.Eligible(inventory with {Displays=[movedScreen,movedScreen with {Connector="DP2"}]}).Length==0,
    "Duplicate EDIDs are insufficient for migrating a connector selection");
var movedBindings=DisplayLayoutPlan.FollowDisplayIdentities(bindings,[screen,movedScreen]);
var restoredRoute=DisplayLayoutPlan.Create([screen,movedScreen],virtuals,movedBindings,primaryCapture).Routes.Single(route=>route.Connector=="DP1");
Require(restoredRoute.VideoPort==49053&&restoredRoute.CaptureId==virtual2&&restoredRoute.Profile.Width==1280,
    "Hotplug must preserve the stream identity and distinguish scaling from the physical scan-out resolution");
var exactPlan=DisplayLayoutPlan.Create([movedScreen],[virtuals[1] with {Modes=[new(1366,768,60)]}],movedBindings,primaryCapture,exact:true);
TestPlanPlaybackStatus();
Require(exactPlan.Routes.Single().Profile is {Width:1366,Height:768,Fps:60},"An available 1366x768 scan-out must produce a matching capture and stream");
Require(DisplayLayoutPlan.Create([movedScreen],virtuals,movedBindings,primaryCapture,exact:true).Routes.Count==0,"An exact output route must not silently rescale to 720p");
Require(savedOptions.Eligible(inventory with {Displays=[movedScreen with {SharedEdid=true}]}).Length==0,"A previously duplicated EDID must not migrate even when one screen is unplugged");
Require(VirtualDisplaySetup.TryParseMode("1366x768@60",out var customMode)&&customMode==new Mode(1366,768,60)&&
    !VirtualDisplaySetup.TryParseMode("1367x768@60",out _),"Virtual driver mode configuration must accept validated even dimensions");
Require(savedOptions.Eligible(inventory with { Displays=[screen,display2 with { EdidSha256="replacement" }] }).Length==0,
    "A different monitor must not inherit a saved selection through the same connector");
Require((savedOptions with {Selected=[]}).Eligible(inventory).Length==0,"An explicitly empty selection must survive reload");
var prefFolder=Directory.CreateTempSubdirectory("screenbridge-preferences-");
try
{
    var store=new ReceiverPreferenceStore(prefFolder.FullName);
    using var first=new BoxClient("192.0.2.1",new string('a',64));
    using var second=new BoxClient("192.0.2.2",new string('b',64));
    var splitDraft=DisplaySplitPlan.Create(display2,2,1);
    store.Save(first,savedOptions with {SplitPlans=[splitDraft]});
    store.Save(second,new ReceiverPreferences([],FollowWindows:false));
    var restored=new ReceiverPreferenceStore(prefFolder.FullName);
    Require(restored.Read(first).Resume&&restored.Read(first).Eligible(inventory).SequenceEqual([display2])&&
        !restored.Read(second).Resume&&!restored.Read(second).FollowWindows,"Selections and sign-in intent must remain independent per receiver");
    Require(restored.Read(first).SplitPlans is {Length:1}&&restored.Read(second).SplitPlans is null,
        "Split drafts must remain scoped to the paired receiver identity");
    store.Save(first,restored.Read(first) with {ResumeRequested=false});
    Require(!restored.Read(first).Resume&&restored.Read(first).Eligible(inventory).SequenceEqual([display2]),"Disconnect must clear restart intent while retaining selection");
    using var moved=first.AtAddress(second.Address);
    Require(restored.Read(moved).Selected!.SequenceEqual(savedOptions.Selected!)&&restored.Read(second).Selected!.Length==0,
        "A receiver moving addresses must retain its selection without inheriting another receiver's plan");
    Require(restored.Read(moved).SplitPlans is {Length:1}&&restored.Read(second).SplitPlans is null,
        "Changing an IP must preserve only the verified receiver's split draft");
    var oldPath=Path.Combine(prefFolder.FullName,"receivers","192.0.2.9","preferences.json");
    Directory.CreateDirectory(Path.GetDirectoryName(oldPath)!);
    File.WriteAllText(oldPath,System.Text.Json.JsonSerializer.Serialize(savedOptions));
    using var legacy=new BoxClient("192.0.2.9",new string('c',64));
    Require(store.HasLegacy(legacy)&&store.Read(legacy).Selected is null,"Legacy plan must await authenticated migration");
    store.AdoptLegacy(legacy);
    Require(store.Read(legacy).Resume&&store.Read(legacy).Selected!.SequenceEqual(savedOptions.Selected!),"Verified legacy plan was not migrated");
    var planFolder=Path.Combine(prefFolder.FullName,"receiver-plans");
    var damaged=Path.Combine(planFolder,first.Fingerprint+".json");
    File.WriteAllBytes(damaged,new byte[64]);
    var recovered=restored.ReadForExplicitConnection(first);
    Require(recovered.Selected is null&&Directory.GetFiles(planFolder,first.Fingerprint+".json.corrupt-*").Length==1,
        "An explicit connection must archive unreadable preferences before rebuilding the selection");
    restored.Save(first,recovered with {Selected=savedOptions.Selected});
    Require(restored.Read(first).Selected!.SequenceEqual(savedOptions.Selected!)&&!restored.Read(second).FollowWindows,
        "Repairing one receiver must preserve the other receiver's preferences");
}
finally { prefFolder.Delete(recursive:true); }
TestRemotePrivacyDetector();
TestPortraitAndDuplicateBindingRecovery();
static void TestPortraitAndDuplicateBindingRecovery()
{
    DisplayInfo Portrait(string connector, int w, int h, double rate = 60, int rotation = 270) =>
        new(connector, 300, 500, new(w, h, rate), [new(w, h, rate)], Active: true, Primary: true, EdidSha256: "edid-portrait", Number: 1, Rotation: rotation);

    foreach (var (w, h) in new[] { (1080, 1920), (1440, 2560), (2160, 3840) })
    {
        var profile = DisplayLayoutPlan.ExactProfile(Portrait("DP1", w, h));
        Require(profile is { Width: var pw, Height: var ph, Fps: 60 } && pw == w && ph == h,
            $"Rotated portrait display {w}x{h} must resolve an exact profile");
        Require(VirtualDisplaySetup.TryParseMode($"{w}x{h}@60", out var parsed) && parsed.Width == w && parsed.Height == h,
            $"VirtualDisplaySetup must accept portrait mode {w}x{h}@60");
    }
    foreach (var (w, h) in new[] { (2162, 3840), (3842, 1080), (480, 640), (640, 478) })
    {
        Require(DisplayLayoutPlan.ExactProfile(Portrait("DP1", w, h)) is null,
            $"Out-of-range portrait dimension {w}x{h} must be rejected");
        Require(!VirtualDisplaySetup.TryParseMode($"{w}x{h}@60", out _),
            $"VirtualDisplaySetup must reject out-of-range dimension {w}x{h}@60");
    }

    // Corrupted outputs-*.json where two connectors point to the same MonitorPath and Slot must self-heal.
    var v1 = new DisplayLayoutPlan.VirtualDisplay(@"\\?\DISPLAY#MTT1337#UID259", Guid.NewGuid(), [new(1440, 1280, 60), new(1440, 2560, 60)]);
    var v2 = new DisplayLayoutPlan.VirtualDisplay(@"\\?\DISPLAY#MTT1337#UID260", Guid.NewGuid(), [new(1440, 1280, 60), new(1440, 2560, 60)]);
    var r1 = new DisplayInfo("DP1~1", 300, 250, new(1440, 1280, 60), [new(1440, 1280, 60)], Active: true, EdidSha256: "edid-1", Number: 1, SharedEdid: true, Parent: "DP1", Rotation: 270, RegionId: "reg-1");
    var r2 = new DisplayInfo("DP1~2", 300, 250, new(1440, 1280, 60), [new(1440, 1280, 60)], Active: true, Y: 1280, EdidSha256: "edid-1", Number: 2, SharedEdid: true, Parent: "DP1", Rotation: 270, RegionId: "reg-2");
    var corruptedSaved = new DisplayLayoutPlan.Binding[]
    {
        new("stale", "edid-old", v1.MonitorPath, 9),
        new("DP1~1", "edid-1", v1.MonitorPath, 4),
        new("DP1~2", "edid-1", v1.MonitorPath, 4)
    };
    var directBound = DisplayLayoutPlan.Bind([r1, r2], [v1, v2], corruptedSaved);
    var directPlan = DisplayLayoutPlan.Create([r1, r2], [v1, v2], directBound, Guid.NewGuid(), exact: true);
    Require(directPlan.Unavailable.Count == 0 && directPlan.Routes.Count == 2 &&
        directPlan.Routes[0].CaptureId != directPlan.Routes[1].CaptureId,
        "DisplayLayoutPlan.Bind must directly deduplicate duplicate MonitorPath entries");

    var reservations = new DisplayReservations(() => [], _ => true);
    var bound = reservations.Bind("0123456789abcdef0123456789abcdef", [r1, r2], [v1, v2], corruptedSaved);
    var plan = DisplayLayoutPlan.Create([r1, r2], [v1, v2], bound, Guid.NewGuid(), exact: true);
    Require(plan.Unavailable.Count == 0 && plan.Routes.Count == 2 &&
        plan.Routes[0].CaptureId != plan.Routes[1].CaptureId && plan.Routes[0].VideoPort != plan.Routes[1].VideoPort,
        "Duplicate MonitorPath/Slot in saved bindings must be deduplicated onto distinct virtual displays");
    // Switching back from split to portrait whole screen (1440x2560@60) must also bind cleanly with 0 unavailable.
    reservations.Retain("0123456789abcdef0123456789abcdef", new HashSet<string>(StringComparer.Ordinal), deferTrim: true);
    var whole = Portrait("DP1", 1440, 2560);
    var wholeBound = reservations.Bind("0123456789abcdef0123456789abcdef", [whole], [v1, v2], corruptedSaved);
    var wholePlan = DisplayLayoutPlan.Create([whole], [v1, v2], wholeBound, Guid.NewGuid(), exact: true);
    Require(wholePlan.Unavailable.Count == 0 && wholePlan.Routes.Count == 1 &&
        wholePlan.Routes[0].Profile.Width == 1440 && wholePlan.Routes[0].Profile.Height == 2560,
        "Switching from split back to rotated 2K portrait full screen must produce a valid route");
    Console.WriteLine("Passed: rotated 2K/4K portrait exact modes, VDD mode parsing, and duplicate MonitorPath recovery.");
}
static void TestRemotePrivacyDetector()
{
    var primary = new ScreenRect(0, 0, 1920, 1080);
    var uu = new PrivacyWindowCandidate(42, true, false, true, 0x11, primary, "GameViewerPrivateWindowClass");
    bool Matches(PrivacyWindowCandidate window) => RemotePrivacyDetector.IsPrivacyCoverWindow(window, primary, 7);
    Require(Matches(uu), "UU Remote fullscreen privacy window was missed");
    Require(Matches(uu with { DisplayAffinity = 0x01, ClassName = "OtherTool" }), "WDA_MONITOR was missed");
    Require(!Matches(uu with { Visible = false }), "Hidden privacy window matched");
    Require(!Matches(uu with { Cloaked = true }), "Cloaked privacy window matched");
    Require(!Matches(uu with { TopMost = false }), "Non-topmost window matched");
    Require(!Matches(uu with { DisplayAffinity = 0 }) && !Matches(uu with { DisplayAffinity = 0x10 }), "Unexpected affinity matched");
    Require(!Matches(uu with { ProcessId = 7 }), "ScreenBridge matched its own window");
    Require(!Matches(uu with { ClassName = "CodexComputerUseSwiftOverlay" }) &&
        !Matches(uu with { ClassName = "codexcomputeruseswiftoverlay" }), "Transparent HUD matched");
    Require(Matches(uu with { Rect = new(-96, 0, 1824, 1080) }) && !Matches(uu with { Rect = new(-97, 0, 1823, 1080) }),
        "Primary intersection must include exactly 95% and reject one pixel less");
    Require(!Matches(uu with { Rect = new(0, 0, 1824, 1026) }) && !Matches(uu with { Rect = new(1920, 0, 3840, 1080) }),
        "Coverage must use area inside the primary monitor only");
    Require(!Matches(uu with { Rect = new(1920, 1080, 0, 0) }), "Inverted window bounds matched");
    foreach (var invalid in new[] { primary with { Right = 0 }, primary with { Bottom = 0 }, primary with { Left = 2000 } })
        Require(!RemotePrivacyDetector.IsPrivacyCoverWindow(uu, invalid, 7), "Invalid primary monitor matched");
    var wide = new ScreenRect(-100_000, -100_000, 100_000, 100_000);
    Require(RemotePrivacyDetector.IsPrivacyCoverWindow(uu with { Rect = wide with { Left = -90_000 } }, wide, 7),
        "Negative monitor coordinates and large areas must retain threshold precision");
    var extreme = new ScreenRect(int.MinValue, int.MinValue, int.MaxValue, int.MaxValue);
    Require(RemotePrivacyDetector.IsPrivacyCoverWindow(uu with { Rect = extreme }, extreme, 7) &&
        !RemotePrivacyDetector.IsPrivacyCoverWindow(uu, extreme, 7), "Extreme screen coordinates overflowed");
    Require(RemotePrivacyDetector.IsTransparentLayeredOverlay(true, 0, 0x2) &&
        RemotePrivacyDetector.IsTransparentLayeredOverlay(true, 255, 0x1) &&
        !RemotePrivacyDetector.IsTransparentLayeredOverlay(true, 255, 0x2) &&
        !RemotePrivacyDetector.IsTransparentLayeredOverlay(false, 0, 0x2),
        "Transparent/color-keyed layered overlays must be skipped without rejecting inaccessible or opaque privacy windows");
    _ = RemotePrivacyDetector.DetectActive(); // Live state varies with other applications.
    Console.WriteLine("Passed: remote privacy window classification, area boundary and Win32 probe.");
}

using (var privacy = new WindowsPower())
{
    Require(!privacy.Covered && !privacy.SetPrivacyCovered(false), "Idle privacy state was not idempotent");
    Require(privacy.SetPrivacyCovered(true) && privacy.PrivacyCovered && privacy.Covered && !privacy.Locked && !privacy.Asleep &&
        privacy.ReceiverState(true) == HostDisplayState.Locked && privacy.ReceiverState(false) == HostDisplayState.Locked,
        "Remote privacy must cover every receiver while leaving Windows controls accessible");
    Require(!privacy.SetPrivacyCovered(true) && privacy.UnlockSequence == 0, "Duplicate privacy activation signalled an unlock");
    Require(privacy.SetPrivacyCovered(false) && !privacy.Covered && privacy.ReceiverState(true) == HostDisplayState.On &&
        !privacy.SetPrivacyCovered(false) && privacy.UnlockSequence == 1, "Privacy release must trigger one recovery");
    var sessionLock = Message.Create(0, 0x02B1, 7, 0);
    var sessionUnlock = Message.Create(0, 0x02B1, 8, 0);
    privacy.SetPrivacyCovered(true);
    Require(privacy.Process(sessionLock) && privacy.SetPrivacyCovered(false) && privacy.Locked && privacy.Covered &&
        privacy.ReceiverState(false) == HostDisplayState.Locked && privacy.UnlockSequence == 1, "Windows lock must survive privacy release");
    Require(privacy.Process(sessionUnlock) && !privacy.Covered && privacy.UnlockSequence == 2, "Windows unlock must release the last cover");
    privacy.Process(sessionLock);
    privacy.SetPrivacyCovered(true);
    Require(privacy.Process(sessionUnlock) && !privacy.Locked && privacy.Covered && privacy.UnlockSequence == 2 &&
        privacy.SetPrivacyCovered(false) && privacy.UnlockSequence == 3, "Recovery must wait for both covers to clear");
}
using(var windowsPower=new WindowsPower())
{
    var data=Marshal.AllocHGlobal(24);
    try
    {
        Marshal.StructureToPtr(new Guid("2b84c20e-ad23-4ddf-93db-05ffbd7efca5"),data,false);
        Marshal.WriteInt32(data,16,4);
        var displayEvent=Message.Create(IntPtr.Zero,0x0218,(nint)0x8013,data);
        Marshal.WriteInt32(data,20,0);
        using (var covered = new WindowsPower())
        {
            covered.SetPrivacyCovered(true);
            Require(covered.Process(displayEvent) && covered.Asleep && !covered.Suspended && covered.ReceiverState(true) == HostDisplayState.Off &&
                covered.ReceiverState(false) == HostDisplayState.Locked, "Display-off must take precedence only for following receivers");
            Require(covered.Process(Message.Create(0, 0x0218, 4, 0)) && covered.Suspended && covered.ReceiverState(true) == HostDisplayState.Suspended &&
                covered.ReceiverState(false) == HostDisplayState.Suspended, "System suspend must take precedence over privacy and display-off");
        }
        Require(windowsPower.Process(displayEvent)&&windowsPower.Asleep,"Windows display-off was not propagated");
        Require(windowsPower.ReceiverState(true)==HostDisplayState.Off&&windowsPower.ReceiverState(false)==HostDisplayState.On,
            "Only ordinary display-off should follow the receiver preference");
        Require(windowsPower.Process(Message.Create(IntPtr.Zero,0x0218,4,0))&&windowsPower.ReceiverState(false)==HostDisplayState.Suspended,
            "System suspend must be propagated even if the display was already off or the receiver opted out");
        Marshal.WriteInt32(data,20,2);
        Require(!windowsPower.Process(displayEvent)&&windowsPower.Asleep,"Dimmed display must not cancel system suspend");
        Require(windowsPower.Process(Message.Create(IntPtr.Zero,0x0218,0x12,0))&&!windowsPower.Asleep&&windowsPower.WakeSequence==1,"Resume did not restore the powered-on display state");
        Require(windowsPower.Process(Message.Create(IntPtr.Zero,0x02B1,0x7,0))&&windowsPower.Locked&&!windowsPower.Asleep,"Windows lock screen must mark session locked without marking asleep");
        Require(windowsPower.ReceiverState(true)==HostDisplayState.Locked&&windowsPower.ReceiverState(false)==HostDisplayState.Locked,
            "Lock protection must not be controlled by the receiver's display-off preference");
        Marshal.WriteInt32(data,20,0);
        Require(windowsPower.Process(displayEvent)&&windowsPower.ReceiverState(true)==HostDisplayState.Off,"Windows should time out normally while locked");
        Marshal.WriteInt32(data,20,1);
        Require(windowsPower.Process(displayEvent)&&windowsPower.ReceiverState(true)==HostDisplayState.Locked&&windowsPower.WakeSequence==2,
            "Display wake before Windows unlock must switch back to the covered lock state");
        Require(!windowsPower.Process(Message.Create(IntPtr.Zero,0x02B1,0x7,0)),"Duplicate lock event should be idempotent");
        Require(windowsPower.Process(Message.Create(IntPtr.Zero,0x02B1,0x8,0))&&!windowsPower.Locked&&windowsPower.UnlockSequence==1,"Windows unlock must clear session locked state and increment UnlockSequence");
        Require(windowsPower.Process(Message.Create(IntPtr.Zero,0x02B1,0x2,0))&&windowsPower.Locked,"Console disconnect must mark session unavailable");
        Require(windowsPower.Process(Message.Create(IntPtr.Zero,0x02B1,0x1,0))&&!windowsPower.Locked&&windowsPower.UnlockSequence==2,"Console reconnect must restore session and increment UnlockSequence");
        Require(windowsPower.Process(Message.Create(IntPtr.Zero,0x02B1,0x4,0))&&windowsPower.Locked,"Remote disconnect must mark session unavailable");
        Require(windowsPower.Process(Message.Create(IntPtr.Zero,0x02B1,0x3,0))&&!windowsPower.Locked&&windowsPower.UnlockSequence==3,"Remote reconnect must restore session and increment UnlockSequence");
    }
    finally { Marshal.FreeHGlobal(data); }
}
var driverConfig=System.Xml.Linq.XDocument.Parse("<vdd_settings><monitors><count>1</count></monitors><resolutions><resolution><width>1920</width><height>1080</height><refresh_rate>60</refresh_rate></resolution></resolutions></vdd_settings>");
VirtualDisplaySetup.Apply(driverConfig,3);
VirtualDisplaySetup.Apply(driverConfig,2);
Require((int?)driverConfig.Descendants("count").Single()==3&&driverConfig.Descendants("resolution").Count()==2&&
    driverConfig.Descendants("width").Select(width=>(int)width).SequenceEqual([1920,1280]), "Configuring the virtual display count or 720p mode was not idempotent");
{
    var disabled=WindowsDisplay.ClassifyDriver(1,0x400,22);
    Require(disabled==WindowsDisplay.DriverState.Disabled && DriverSetup.NeedsEnable(disabled,true),
        "An installed but disabled adapter must be enabled before testing configured capacity");
    Require(WindowsDisplay.ClassifyDriver(0,null,0)==WindowsDisplay.DriverState.Missing &&
        !DriverSetup.NeedsEnable(WindowsDisplay.DriverState.Missing,true) &&
        WindowsDisplay.ClassifyDriver(1,0x8,0)==WindowsDisplay.DriverState.Ready &&
        !DriverSetup.NeedsEnable(WindowsDisplay.DriverState.Ready,true),"Do not enable a missing or already started device");
    foreach(var blocked in new[]{disabled,WindowsDisplay.ClassifyDriver(1,0x400,43),WindowsDisplay.ClassifyDriver(1,null,0),
        WindowsDisplay.ClassifyDriver(1,0,0),WindowsDisplay.ClassifyDriver(2,0x400,22)})
    {
        try{DriverSetup.NeedsEnable(blocked,blocked!=disabled);throw new Exception("Automatic, failed or ambiguous adapter enable was allowed");}
        catch(InvalidOperationException error){Require(error.Message==DriverSetup.DriverNotice(blocked),"Missing actionable driver diagnostic");}
    }
    var left=screen with {Current=new Mode(1080,1080,60),Active=true,RegionId="left"};
    var wide=left with {Current=new Mode(1280,1440,45),RegionId="wide"};
    var requested=MainWindow.ExactVirtualModes([left,wide,left]);
    Require(requested.SequenceEqual([new Mode(1080,1080,60),new Mode(1280,1440,45)]),"Re-enable must use the selected regions instead of a fixed preset");
    var staged=System.Xml.Linq.XDocument.Parse("<vdd_settings><monitors><count>1</count></monitors><resolutions/></vdd_settings>");
    VirtualDisplaySetup.Apply(staged,1,requested[..1]);
    Require((int?)staged.Descendants("count").Single()==1 && staged.Descendants("resolution").Any(x=>
        (int?)x.Element("width")==1080 && (int?)x.Element("height")==1080 && (int?)x.Element("refresh_rate")==60),
        "A one-region connect must prepare the physical region mode before starting an existing disabled driver");
    var rollbacks=0;
    bool RestoreAdapter(){rollbacks++;return true;}
    Require(VirtualDisplaySetup.RunEnableTransaction(()=>0,()=>true,RestoreAdapter)==0 && rollbacks==0,
        "Verified activation must stay enabled");
    Require(VirtualDisplaySetup.RunEnableTransaction(()=>0,()=>false,RestoreAdapter)==VirtualDisplaySetup.ActivationFailed &&
        VirtualDisplaySetup.RunEnableTransaction(()=>0,()=>throw WindowsDisplay.PrimaryUnavailable(),RestoreAdapter)==VirtualDisplaySetup.ActivationFailed &&
        VirtualDisplaySetup.RunEnableTransaction(()=>1460,()=>throw new Exception("Timed-out adapter cannot be used"),RestoreAdapter)==1460 && rollbacks==3,
        "Rejected topology or failed enable must return the adapter to its disabled state");
    Require(VirtualDisplaySetup.RunEnableTransaction(()=>0,()=>false,()=>false)==VirtualDisplaySetup.RestoreFailed,
        "A failed rollback must not be reported as a disabled adapter");
    Console.WriteLine("Passed: disabled adapter detection, explicit activation policy, exact region preparation and rollback.");
}
Console.WriteLine("Passed: three independent output routes, stable ports, per-output profiles, hot-plug reassignment and virtual driver configuration.");
var testId=Guid.NewGuid();
var detectedOutput=new SetupPayload.DisplayOutput(@"\\.\DISPLAY1","known monitor",testId);
Require(SetupPayload.FindOutput([detectedOutput],"Known monitor",@"\\.\display1")==testId,"Exact monitor matching failed");
Require(SetupPayload.FindOutput([detectedOutput,detectedOutput with { Monitor="mirrored monitor", Id=Guid.NewGuid() }],"known monitor",detectedOutput.Source)==null,"Cloned capture source accepted");
Require(SetupPayload.FindOutput([detectedOutput],"another monitor",detectedOutput.Source)==null,"Wrong monitor accepted");
var scan=ReceiverDiscovery.Subnet(IPAddress.Parse("192.168.9.40"),24).ToArray();
Require(scan.Length==253&&scan.Contains(IPAddress.Parse("192.168.9.18"))&&!scan.Contains(IPAddress.Parse("192.168.9.40")),"Private subnet is wrong");
Require(!ReceiverDiscovery.Subnet(IPAddress.Parse("8.8.8.8"),24).Any(),"A public subnet became accessible to discovery");
var recovery=new StreamRecovery();
var waiting=new BoxStatus("test",1,"waiting_host",screen,null,"PLAYER_EXIT",null,true,null,null);
Require(recovery.ShouldRetry(waiting,1000),"Unexpected player exit did not trigger recovery");
recovery.RecordAttempt(1000);
Require(!recovery.ShouldRetry(waiting,2500)&&recovery.ShouldRetry(waiting,3000),"Recovery backoff was not respected");
recovery.RecordAttempt(3000);
Require(!recovery.ShouldRetry(waiting with {LastError="FIRST_FRAME_TIMEOUT"},5000),"Backoff did not increase after repeated errors");
Require(recovery.ShouldRetry(waiting with {LastError="FIRST_FRAME_TIMEOUT"},7000),"First-frame timeout did not trigger recovery");
Require(!recovery.ShouldRetry(waiting with {State="paused"},7000),"Recovery would resume an explicitly paused session");
Require(!recovery.ShouldRetry(waiting with {LastError="VIDEO_PAIR_REQUIRED"},7000),"Recovery would retry missing video authorization");
var active=waiting with {State="rendering_unverified",LastError=null};
{
    const string address="192.0.2.10", lease="test-lease";
    var delivery=new ReceiverPowerDelivery();
    Require(delivery.Begin(address,lease,HostDisplayState.Locked,0),"First lock must send power state");
    delivery.Confirm(address,lease,HostDisplayState.Locked,0,waiting);
    Require(!delivery.Begin(address,lease,HostDisplayState.Locked,1),"A confirmed covered lock should not send twice");
    Require(delivery.Begin(address,lease,HostDisplayState.Off,2),"Lock timeout must send display-off");
    // A missing response does not say whether the receiver applied the previous command.
    Require(delivery.Begin(address,lease,HostDisplayState.Locked,3),"Wake after an unacknowledged off must override the possibly delivered off");
    var waking=waiting with {Outputs=[new("DP1","waiting_host",PowerState:"waking")]};
    delivery.Confirm(address,lease,HostDisplayState.Locked,4,waking);
    Require(delivery.Begin(address,lease,HostDisplayState.Locked,5),"Lock-screen wake should retry while hardware wake is pending");
    var failed=waiting with {Outputs=[new("DP1","waiting_host",PowerState:"wake_failed")]};
    delivery.Confirm(address,lease,HostDisplayState.Locked,6,failed);
    Require(delivery.Begin(address,lease,HostDisplayState.Locked,7),"A hardware wake failure should not count as a covered lock acknowledgement");
    delivery.Confirm(address,lease,HostDisplayState.Locked,8,waiting);
    Require(delivery.Begin(address,"new-lease",HostDisplayState.Locked,9),"Power acknowledgements must be scoped to the active lease");
}
Require(!recovery.ShouldRetry(active,8000)&&!recovery.ShouldRetry(active,23000),"Recovery retried an active decoder");
Require(recovery.ShouldRetry(waiting,24000),"Recovery was not available after the stream worked again");
recovery.RecordAttempt(24000);
Require(recovery.ShouldRetry(waiting,26000),"Stable playback did not reset the recovery backoff");
var hostModes=new Mode[]{new(3840,2160,60),new(2560,1440,75),new(2560,1440,60),new(1920,1080,60)};
var screen4k=screen with { Modes=[new(3840,2160,60),new(2560,1440,75),new(2560,1440,60),new(1920,1080,60)] };
Require(Profiles.Available(screen4k,hostModes,false).SequenceEqual([new Profile(3840,2160,60,60000),new Profile(2560,1440,60,30000),Profiles.Baseline]),
    "Default profiles must include 4K 60Hz, 2K 60Hz, and 1080p 60Hz while gating 75Hz");
Require(Profiles.Available(screen4k,hostModes,true).SequenceEqual([new Profile(3840,2160,60,60000),new Profile(2560,1440,75,40000),new Profile(2560,1440,60,30000),Profiles.Baseline]),
    "Experimental profiles should add 75Hz modes");
Require(DisplayLayoutPlan.ExactProfile(new DisplayInfo("DP1",600,340,new Mode(3840,2160,60),[new Mode(3840,2160,60)],Active:true)) is { Width:3840, Height:2160, Fps:60, BitrateKbps:80000 },
    "ExactProfile must support 4K 60Hz");
Require(VirtualDisplaySetup.TryParseMode("3840x2160@60",out var parsed4k)&&parsed4k==new Mode(3840,2160,60),"VirtualDisplaySetup must accept 4K modes");
Require(Profiles.Available(screen,[new(1280,720,60)],true).Length==0,"Unsupported mode allowed");
Require(Profiles.RecommendDpi(screen,new Profile(2560,1440,60,30000))==125,"27-inch QHD recommendation is wrong");
Require(Profiles.RecommendDpi(screen,new Profile(3840,2160,60,60000))==175,"27-inch 4K recommendation is wrong");
Require(Profiles.RecommendDpi(screen with {WidthMm=0},Profiles.Baseline)==null,"Invalid EDID dimensions accepted");
Require(Profiles.Supports(new Mode(1920,1080,59.94),Profiles.Baseline),"59.94 should match 60 fps");
Require(Profiles.Supports(new Mode(1920,1080,59),Profiles.Baseline),"Windows integer 59 Hz should match 60 fps");
Require(ReceiverDiscovery.Subnet(IPAddress.Parse("169.254.10.2"),24).Contains(IPAddress.Parse("169.254.10.1")),"Link-local direct-cable subnet should be scannable");
Require(ReceiverDiscovery.IsScanCandidateInterface(System.Net.NetworkInformation.NetworkInterfaceType.GigabitEthernet,"Ethernet","Realtek USB GbE")&&
    !ReceiverDiscovery.IsScanCandidateInterface(System.Net.NetworkInformation.NetworkInterfaceType.Ethernet,"vEthernet (WSL)","Hyper-V Virtual Ethernet Adapter"),"Network interface scan filter failed");
var cacheDir=Directory.CreateTempSubdirectory("wyse-hash-cache-");
try
{
    var sample=Path.Combine(cacheDir.FullName,"probe.bin");
    File.WriteAllBytes(sample,[1,2,3,4]);
    var h1=Convert.ToHexString(System.Security.Cryptography.SHA256.HashData([1,2,3,4]));
    Require(SetupPayload.Matches(sample,h1)&&SetupPayload.Matches(sample,h1),"Cached hash check failed");
    File.WriteAllBytes(sample,[1,2,3,4,5]);
    Require(!SetupPayload.Matches(sample,h1),"Stale hash cache was not invalidated on size change");
    var multiDir=Path.Combine(cacheDir.FullName,"capture-outputs","49021","config");
    Directory.CreateDirectory(multiDir);
    var stateFile=Path.Combine(multiDir,"sunshine_state.json");
    File.WriteAllText(stateFile,"""{"root":{"uniqueid":"u1","named_certs":[{"name":"Wyse 0123456789abcdef0123456789abcdef","uuid":"a"},{"name":"Other Client","uuid":"b"}]}}""");
    using var cleanupController=new MultiDisplay(cacheDir.FullName,new SetupPayload(cacheDir.FullName),new DisplayReservations());
    cleanupController.RevokeOfflineOutputPairings("0123456789abcdef0123456789abcdef");
    var updatedState=File.ReadAllText(stateFile);
    Require(!updatedState.Contains("0123456789abcdef0123456789abcdef")&&updatedState.Contains("Other Client"),"Offline multi-output pairing revocation failed");
}
finally { cacheDir.Delete(recursive:true); }
try { using var client=new BoxClient("192.168.1.99","deadbeef"); throw new Exception("Short fingerprint accepted"); }
catch(ArgumentException) { }
Require(UiLanguage.FromCulture("zh-Hans-CN")=="zh-CN"&&UiLanguage.FromCulture("en-US")=="en","Incorrect language defaults");
using(var good=new MemoryStream(Encoding.UTF8.GetBytes("<root status_code=\"200\"><hostname>test</hostname></root>")))
    Require(HostComponents.IsSunshineResponse(good),"Valid Sunshine health response rejected");
using(var error=new MemoryStream(Encoding.UTF8.GetBytes("<root status_code=\"503\"/>")))
    Require(!HostComponents.IsSunshineResponse(error),"Valid HTTP transport misidentified as Sunshine readiness");
using(var other=new MemoryStream(Encoding.UTF8.GetBytes("<root status_code=\"200\"><hostname>old-process</hostname></root>")))
    Require(!HostComponents.IsSunshineResponse(other,"new-process"),"A different Sunshine process was accepted for managed capture");
using(var owned=new MemoryStream(Encoding.UTF8.GetBytes("<root status_code=\"200\"><hostname>new-process</hostname></root>")))
    Require(HostComponents.IsSunshineResponse(owned,"new-process"),"The managed Sunshine readiness name was rejected");
var languageTest=Directory.CreateTempSubdirectory("wyse-language-test-");
try
{
    var setting=Path.Combine(languageTest.FullName,"language.txt");
    File.WriteAllText(setting,"zh-CN");
    using(var window=new MainWindow(languageTest.FullName))
    {
        Require(window.Text=="屏桥 · ScreenBridge","Chinese startup title missing");
        window.Show();
        var addButtons=Children(window).OfType<Button>().Where(button=>button.Name is "AddReceiver" or "AddFirstReceiver").ToArray();
        Require(addButtons.Length==2,"A new setup must have two add-receiver entries");
        foreach(var add in addButtons)VisitDialog(add,"PairReceiver",dialog=>{
            var fields=Children(dialog).OfType<TextBox>().Where(input=>input.Visible).ToArray();
            Require(fields.Length==1&&fields[0].Name=="ReceiverIp","Adding a receiver must open on manual IPv4 entry");
            var match=Children(dialog).OfType<Button>().Single(button=>button.Name=="MatchManualReceiver");
            Require(!match.Enabled,"An empty address must not advance to pairing");
            fields[0].Text="192.0.2.22";
            match.PerformClick();
            var code=Children(dialog).OfType<TextBox>().Single(input=>input.Name=="ReceiverCode");
            Require(code.Visible&&code.MaxLength==6&&!fields[0].Visible,"Matching should reveal a single editable six-digit field");
            var submit=Children(dialog).OfType<Button>().Single(button=>button.Name=="CompleteReceiverPairing");
            Require(!submit.Enabled,"An empty code must not enable pairing");
            code.Text="072416";
            Require(submit.Enabled,"Six digits including a leading zero must enable pairing");
            Children(dialog).OfType<Button>().Single(button=>button.Name=="BackFromReceiverCode").PerformClick();
            Require(fields[0].Visible&&fields[0].Text=="192.0.2.22"&&code.Text.Length==0,"Back must preserve the IP and clear the previous code");
        });
        var receiverAddress=IPAddress.Parse("192.168.9.18");
        var peer=new string('a',64);
        using(var json=JsonDocument.Parse(JsonSerializer.Serialize(new {protocol="1.3",device_id=new string('b',32),fingerprint=peer,platform="android",short_pairing=true,pairing=false})))
        {
            var candidate=ReceiverDiscovery.ParseCandidate(receiverAddress,peer,json.RootElement);
            Require(candidate is { CanPair:true, Platform:"android" },"The current discovery protocol or a previously paired receiver was rejected");
            Require(ReceiverDiscovery.ParseCandidate(receiverAddress,new string('c',64),json.RootElement) is null,"Discovery accepted an unverified announced fingerprint");
        }
        Require(PairingCodeInput.NormalizePaste(" 0 72416\r\n")=="072416"&&PairingCodeInput.NormalizePaste("07241x") is null,"Pairing code paste must preserve leading zeros and reject mixed input");
        TestReceiverScanDialog(window);
        VisitSettings(window,settings=>{
            Children(settings).OfType<Button>().Single(c=>c.Name=="LanguageEnglish").PerformClick();
            Children(settings).OfType<Button>().Single(c=>c.Name=="DeviceSettingsTab").PerformClick();
            Require(!Children(settings).OfType<ComboBox>().Single(c=>c.Name=="DisplayMode").Enabled,"Receiver settings should be disabled without a receiver");
            var perfCombo=Children(settings).OfType<ComboBox>().Single(c=>c.Name=="PerformanceMode");
            Require(perfCombo.Items.Count==3&&perfCombo.SelectedIndex==0,"PerformanceMode selector must expose 3 modes defaulting to Balanced");
            Require(Children(settings).OfType<Button>().Any(button=>button.Name=="PrepareWindows"&&button.Text=="Prepare Windows"&&button.Enabled),
                "Windows setup should remain available without a receiver");
            Require(Children(settings).OfType<Button>().Any(button=>button.Name=="UploadLocalDebButton"&&!button.Enabled),
                "Receiver update actions must be disabled without a receiver");
        });
        Require(window.Text=="ScreenBridge"&&Children(window).OfType<Button>().Any(c=>c.Text=="Add receiver"),"Live English update failed");
        var allDisplaysBtn=Children(window).OfType<RoundedButton>().Single(b=>b.Name=="OpenAllDisplays");
        var layoutBtn=Children(window).OfType<Button>().Single(b=>b.Name=="OpenDisplayLayout");
        var layoutPage=Children(window).Single(c=>c.Name=="DisplayLayoutPage");
        Require(allDisplaysBtn.Selected&&allDisplaysBtn.Text.StartsWith("All displays",StringComparison.Ordinal),"OpenAllDisplays must start selected and localize to English");
        Require(Children(window).OfType<Button>().Any(b=>b.Name=="SelectAvailableDisplays"&&b.Text=="Select available")&&
            Children(window).OfType<Button>().Any(b=>b.Name=="ClearSelectedDisplays"&&b.Text=="Clear selection")&&
            Children(window).OfType<Button>().Any(b=>b.Name=="JumpToDisplayLayout"&&b.Text.Contains("Arrange display layout")),
            "Unified display list batch controls and layout shortcut missing or not localized");
        Require(!layoutPage.Visible&&layoutBtn.Text=="Display layout","DisplayLayoutPage must start hidden and localize to English");
        layoutBtn.PerformClick();
        Application.DoEvents();
        window.PerformLayout();
        Require(layoutPage.Visible&&!allDisplaysBtn.Selected,"Clicking OpenDisplayLayout must reveal DisplayLayoutPage and unselect OpenAllDisplays");
        void VerifyLayoutPageFits(string label)
        {
            Application.DoEvents();
            window.PerformLayout();
            var layoutChildren=layoutPage.Controls.Cast<Control>().Where(c=>c.Visible).OrderBy(c=>c.Top).ToArray();
            Require(layoutChildren.Length==4,$"{label}: DisplayLayoutPage must contain 4 stacked layout sections");
            for(var idx=0;idx<layoutChildren.Length;idx++)
            {
                Require(layoutChildren[idx].Bottom<=layoutPage.ClientSize.Height&&layoutChildren[idx].Right<=layoutPage.ClientSize.Width,
                    $"{label}: DisplayLayoutPage section {idx} overflowed client bounds ({layoutChildren[idx].Bounds} vs {layoutPage.ClientSize})");
                if(idx>0)
                    Require(layoutChildren[idx-1].Bottom<=layoutChildren[idx].Top,
                        $"{label}: DisplayLayoutPage sections {idx-1} and {idx} overlapped ({layoutChildren[idx-1].Bounds} vs {layoutChildren[idx].Bounds})");
            }
        }
        VerifyLayoutPageFits("default");
        var origSize=window.ClientSize;
        window.ClientSize=new Size(760,500);
        VerifyLayoutPageFits("narrow");
        window.ClientSize=origSize;
        allDisplaysBtn.PerformClick();
        Application.DoEvents();
        Require(!layoutPage.Visible&&allDisplaysBtn.Selected,"Clicking OpenAllDisplays must return from DisplayLayoutPage");
        Require(UiLanguage.State("paused")=="Paused"&&new BoxRequestException("AUTH_EXPIRED").Message.Contains("Pair again"),"English status or error missing");
    }
    using(var window=new MainWindow(languageTest.FullName))
    {
        Require(window.Text=="ScreenBridge","English preference did not survive reload");
        window.Show();
        VisitSettings(window,settings=>Children(settings).OfType<Button>().Single(c=>c.Name=="LanguageChinese").PerformClick());
        Require(window.Text=="屏桥 · ScreenBridge"&&File.ReadAllText(setting)=="zh-CN","Chinese switch back failed");
    }
}
finally{if(File.Exists(Path.Combine(languageTest.FullName,"language.txt")))File.Delete(Path.Combine(languageTest.FullName,"language.txt"));languageTest.Delete(recursive:true);}

// Version comparison, Release parsing, and Self-Update atomic swap tests
Require(UpdateVersion.CompareSemVer("0.2.1-dev1","0.2.1-dev2")<0&&UpdateVersion.CompareSemVer("0.2.1-dev2","0.2.1")<0&&UpdateVersion.CompareSemVer("0.2.1","0.2.2")<0,
    "SemVer ordering failed");
Require(UpdateVersion.CompareDebian("0.2.1~dev4-1","0.2.1-1")<0&&UpdateVersion.CompareDebian("0.2.1~dev4-1","0.2.1~dev10-1")<0,
    "Debian version ordering failed");
Require(UpdateVersion.ExtractDebVersion("wyse-3040-receiver_0.2.1.dev4-1_amd64.deb")=="0.2.1~dev4-1"&&
    UpdateVersion.ExtractDebVersion("screenbridge-receiver_0.3.0-1_amd64.deb")=="0.3.0-1","Debian asset version extraction failed");
var candidateDeb=UpdateVersion.ExtractDebVersion("screenbridge-receiver_0.4.2.rc.1-1_amd64.deb");
Require(candidateDeb=="0.4.2~rc.1-1"&&UpdateVersion.CompareDebian(candidateDeb,"0.4.2~rc.1-1")==0&&
    UpdateVersion.CompareDebian("0.4.2-1",candidateDeb)>0,
    "Debian must recognize an installed candidate and offer the subsequent stable release");
Require(UpdateVersion.ReceiverVersionLabel("linux","0.4.2~rc.2-1")=="v0.4.2-rc.2"&&
    UpdateVersion.ReceiverVersionLabel("linux","0.4.2.rc.2-1")=="v0.4.2-rc.2"&&
    UpdateVersion.ReceiverVersionLabel("linux","0.4.2~rc.3-1")=="v0.4.2-rc.3"&&
    UpdateVersion.CompareDebian(UpdateVersion.ExtractDebVersion("screenbridge-receiver_0.4.2.rc.3-1_amd64.deb"),"0.4.2~rc.2-1")>0&&
    UpdateVersion.ReceiverVersionLabel("linux","0.4.2-1")=="v0.4.2"&&
    UpdateVersion.ReceiverVersionLabel("linux","0.4.2~rc.2-2")=="v0.4.2-rc.2 · r2"&&
    UpdateVersion.ReceiverVersionLabel("windows","0.4.2-rc.2-receiver-preview")=="v0.4.2-rc.2"&&
    UpdateVersion.ReceiverVersionLabel("android","0.4.2-rc.2-android")=="v0.4.2-rc.2",
    "Receiver version labels must preserve the candidate stage without exposing package syntax");
foreach(var (platform,suffix) in new[]{("windows","-receiver-preview"),("android","-android")})
{
    var installedCandidate=UpdateVersion.ReceiverSemVer(platform,"0.4.2-rc.1"+suffix);
    var installedStable=UpdateVersion.ReceiverSemVer(platform,"0.4.2"+suffix);
    Require(installedCandidate=="0.4.2-rc.1"&&UpdateVersion.CompareSemVer("0.4.2",installedCandidate)>0&&
        UpdateVersion.CompareSemVer("0.4.2",installedStable)==0,$"{platform} updater must preserve RC and ignore the platform suffix");
}
using(var relDoc=System.Text.Json.JsonDocument.Parse("""
[
  {"tag_name":"v0.2.2-dev1","name":"v0.2.2-dev1","body":"pre","html_url":"https://github.com/myucxy/ScreenBridge/releases/tag/v0.2.2-dev1","prerelease":true,"draft":false,"published_at":"2026-12-06T00:00:00Z","assets":[
    {"name":"ScreenBridge-0.2.2-dev1-Windows-x64.exe","browser_download_url":"https://github.com/myucxy/ScreenBridge/releases/download/v0.2.2-dev1/ScreenBridge-0.2.2-dev1-Windows-x64.exe","size":1000},
    {"name":"ScreenBridge-Receiver-0.2.2-dev1-Preview-Windows-x64.exe","browser_download_url":"https://github.com/myucxy/ScreenBridge/releases/download/v0.2.2-dev1/ScreenBridge-Receiver-0.2.2-dev1-Preview-Windows-x64.exe","size":1200},
    {"name":"ScreenBridge-Receiver-0.2.2-dev1-Windows-x64-Preview.exe","browser_download_url":"https://github.com/myucxy/ScreenBridge/releases/download/v0.2.2-dev1/ScreenBridge-Receiver-0.2.2-dev1-Windows-x64-Preview.exe","size":1200},
    {"name":"wyse-3040-receiver_0.2.2.dev1-1_amd64.deb","browser_download_url":"https://github.com/myucxy/ScreenBridge/releases/download/v0.2.2-dev1/wyse-3040-receiver_0.2.2.dev1-1_amd64.deb","size":500},
    {"name":"SHA256SUMS.txt","browser_download_url":"https://github.com/myucxy/ScreenBridge/releases/download/v0.2.2-dev1/SHA256SUMS.txt","size":100},
    {"name":"SHA256SUMS.txt.sig","browser_download_url":"https://github.com/myucxy/ScreenBridge/releases/download/v0.2.2-dev1/SHA256SUMS.txt.sig","size":90}
  ]},
  {"tag_name":"v0.2.1","name":"v0.2.1","body":"stable","html_url":"https://github.com/myucxy/ScreenBridge/releases/tag/v0.2.1","prerelease":false,"draft":false,"published_at":"2026-12-05T00:00:00Z","assets":[]}
]
"""))
{
    var parsed=UpdateService.ParseReleasesJson(relDoc.RootElement);
    Require(UpdateService.SelectLatest(parsed,includePrereleases:false)?.TagName=="v0.2.1","Stable channel selected prerelease");
    var pre=UpdateService.SelectLatest(parsed,includePrereleases:true);
    Require(pre?.TagName=="v0.2.2-dev1"&&pre.WindowsAsset?.Name=="ScreenBridge-0.2.2-dev1-Windows-x64.exe"&&pre.ReceiverDebVersion=="0.2.2~dev1-1"&&pre.SignatureAsset is not null,
        "Prerelease channel or asset parsing failed");
}
var swapDir=Directory.CreateTempSubdirectory("screenbridge-swap-");
try
{
    var target=Path.Combine(swapDir.FullName,"ScreenBridge.exe");
    var staged=Path.Combine(swapDir.FullName,"staged.exe");
    File.WriteAllText(target,"OLD-VERSION-BINARY");
    File.WriteAllText(staged,"NEW-VERSION-BINARY");
    var expectedSha=SelfUpdateManager.ComputeSha256(staged);
    // Hash mismatch must abort without modifying target.
    Require(SelfUpdateManager.ExecuteSwap("Local\\nonexistent-event",target,staged,new string('0',64),relaunch:false,deelevate:false,requireSelfPath:false)==3&&File.ReadAllText(target)=="OLD-VERSION-BINARY",
        "Self-update swap did not reject mismatched SHA-256");
    // Disallowed target filename must be blocked.
    var badTarget=Path.Combine(swapDir.FullName,"notepad.exe");
    Require(SelfUpdateManager.ExecuteSwap("Local\\nonexistent-event",badTarget,staged,expectedSha,relaunch:false,deelevate:false,requireSelfPath:false)==6,
        "Self-update swap allowed overwriting non-ScreenBridge filename");
    // Valid swap replaces target cleanly.
    Require(SelfUpdateManager.ExecuteSwap("Local\\nonexistent-event",target,staged,expectedSha,relaunch:false,deelevate:false,requireSelfPath:false)==0&&
        File.ReadAllText(target)=="NEW-VERSION-BINARY",
        "Self-update atomic swap failed");
    // Native COM shortcut creation/removal and startup preference tests
    var lnk=Path.Combine(swapDir.FullName,"ScreenBridge-Test.lnk");
    DesktopIntegration.CreateShortcut(lnk,target,"ScreenBridge test shortcut");
    Require(File.Exists(lnk)&&new FileInfo(lnk).Length>0,"Native COM shortcut creation failed");
    DesktopIntegration.RemoveShortcut(lnk);
    Require(!File.Exists(lnk),"Shortcut removal failed");
    DesktopIntegration.SaveStartupAlways(swapDir.FullName,true);
    Require(DesktopIntegration.ReadStartupAlways(swapDir.FullName),"Startup preference true was not persisted");
    DesktopIntegration.SaveStartupAlways(swapDir.FullName,false);
    Require(!DesktopIntegration.ReadStartupAlways(swapDir.FullName),"Startup preference false was not persisted");
}
finally { swapDir.Delete(recursive:true); }

// Multi-DPI scaling, stroke thickness, working-area clamping, and button measurement tests
Require(WindowChrome.DpiStroke(96)==1f&&WindowChrome.DpiStroke(120)==1f&&WindowChrome.DpiStroke(144)==1.5f&&WindowChrome.DpiStroke(192)==2f,
    "DPI stroke progression failed");
var fhd100=WindowChrome.ComputeClampedLayout(new Rectangle(0,0,1920,1040),new Size(16,39),new Size(660,736),new Size(560,520));
Require(fhd100.ClientSize==new Size(660,736)&&fhd100.MinimumSize==new Size(560,520),"1080p@100% settings layout should not clamp");
var fhd150=WindowChrome.ComputeClampedLayout(new Rectangle(0,0,1920,1020),new Size(24,58),new Size(990,1104),new Size(840,780));
Require(fhd150.ClientSize.Width==990&&fhd150.ClientSize.Height+58<=1020,"1080p@150% settings height must clamp inside working area");
var laptop125=WindowChrome.ComputeClampedLayout(new Rectangle(0,0,1366,728),new Size(20,49),new Size(1400,800),new Size(950,625));
Require(laptop125.ClientSize.Width+20<=1366&&laptop125.ClientSize.Height+49<=728&&laptop125.MinimumSize.Width<=1366&&laptop125.MinimumSize.Height<=728,
    "1366x768@125% main window must clamp both size and minimum size inside working area");
var uhd200=WindowChrome.ComputeClampedLayout(new Rectangle(0,0,3840,2100),new Size(32,78),new Size(2240,1280),new Size(1520,1000));
Require(uhd200.ClientSize==new Size(2240,1280)&&uhd200.MinimumSize==new Size(1520,1000),"4K@200% main window should preserve full 2x client size");
using(var probeBtn=new RoundedButton { Text="Windows display settings", Font=new Font("Segoe UI",10), Padding=new Padding(18,8,18,8) })
{
    var measured=TextRenderer.MeasureText(probeBtn.Text,probeBtn.Font,Size.Empty,TextFormatFlags.SingleLine|TextFormatFlags.NoPrefix);
    var preferred=probeBtn.GetPreferredSize(Size.Empty);
    Require(preferred.Width>=measured.Width+probeBtn.Padding.Horizontal&&preferred.Height>=measured.Height+probeBtn.Padding.Vertical,
        "RoundedButton preferred size must not truncate label text");
}
Require(SetupPayload.DepsPath("Capture").EndsWith(Path.Combine("deps","capture.zip"),StringComparison.OrdinalIgnoreCase)&&
    SetupPayload.DepsPath("Driver").EndsWith(Path.Combine("deps","driver.zip"),StringComparison.OrdinalIgnoreCase),
    "Install-dir deps paths are invalid");
if(SetupPayload.Bundled)
{
    using var cap=SetupPayload.Read("Capture");
    using var drv=SetupPayload.Read("Driver");
    Require(cap.Length>0&&drv.Length>0,"Verified bundled archives must be non-empty");
}
Require(CaptureService.IsValidVideoPort(ManagedCapture.VideoPort)&&CaptureService.IsValidVideoPort(ManagedCapture.VideoPort+32)&&!CaptureService.IsValidVideoPort(ManagedCapture.VideoPort+1)&&!CaptureService.IsValidVideoPort(80),
    "CaptureService port validation failed");
using(var combo=new DarkComboBox { Width=220, Font=new Font("Segoe UI",10) })
{
    var textH=TextRenderer.MeasureText("Ag",combo.Font).Height;
    var pref=combo.GetPreferredSize(Size.Empty);
    Require(pref.Height>=textH+6,"DarkComboBox preferred height must not clip text");
}
// Keep this Windows user-profile integration test separate from the pure layout/stream tests.
static void TestReceiverStorageCleanup()
{
    var tmpSettings=Path.Combine(Path.GetTempPath(),"sb-remove-test-"+Guid.NewGuid().ToString("N"));
    try
    {
        var ipA="192.168.9.18";
        var ipB="192.168.9.20";
        var fpA=new string('a',64);
        var fpB=new string('b',64);
        var devA=new string('1',32);
        var devB=new string('2',32);
        var dirA=Path.Combine(tmpSettings,"receivers",ipA);
        var dirB=Path.Combine(tmpSettings,"receivers",ipB);
        MainWindow.SavePairing(dirA,ipA,fpA,"tok-a",devA);
        MainWindow.SavePairing(dirB,ipB,fpB,"tok-b",devB);
        MainWindow.SavePairing(tmpSettings,ipA,fpA,"tok-a",devA);
        var readA=MainWindow.ReadPairing(Path.Combine(dirA,"device.json"));
        Require(readA.DeviceId==devA,"ReadPairing must preserve saved DeviceId");
        readA.Client.Dispose();

        File.WriteAllText(Path.Combine(dirA,"preferences.json"),"{}");
        Directory.CreateDirectory(Path.Combine(tmpSettings,"receiver-plans"));
        File.WriteAllText(Path.Combine(tmpSettings,"receiver-plans",fpA+".json"),"{}");
        File.WriteAllText(Path.Combine(tmpSettings,"receiver-plans",fpB+".json"),"{}");
        File.WriteAllText(Path.Combine(tmpSettings,$"outputs-{devA}.json"),"[]");
        File.WriteAllText(Path.Combine(tmpSettings,$"outputs-{devA}.json.pending"),"[]");
        File.WriteAllText(Path.Combine(tmpSettings,$"outputs-{devB}.json"),"[]");
        File.WriteAllText(Path.Combine(tmpSettings,"last-receiver.txt"),fpA);

        var legacyCfg=Path.Combine(tmpSettings,"capture","config");
        var slotCfg=Path.Combine(tmpSettings,"capture-outputs","48989","config");
        Directory.CreateDirectory(legacyCfg);
        Directory.CreateDirectory(slotCfg);
        var stateJson=JsonSerializer.Serialize(new { root=new { named_certs=new[] { new { name=$"Wyse {devA}", cert="a" }, new { name=$"Wyse {devB}", cert="b" } } } });
        File.WriteAllText(Path.Combine(legacyCfg,"sunshine_state.json"),stateJson);
        File.WriteAllText(Path.Combine(slotCfg,"sunshine_state.json"),stateJson);

        MainWindow.CleanupReceiverStorage(tmpSettings,ipA,fpA,devA);

        Require(!Directory.Exists(dirA),"Deleted receiver directory must be removed");
        Require(!File.Exists(Path.Combine(tmpSettings,"device.json")),"Matching legacy device.json must be removed");
        Require(!File.Exists(Path.Combine(tmpSettings,"receiver-plans",fpA+".json")),"Deleted receiver plan must be removed");
        Require(!File.Exists(Path.Combine(tmpSettings,$"outputs-{devA}.json")),"Deleted receiver outputs file must be removed");
        Require(!File.Exists(Path.Combine(tmpSettings,$"outputs-{devA}.json.pending")),"Deleted receiver pending outputs file must be removed");
        Require(!File.Exists(Path.Combine(tmpSettings,"last-receiver.txt")),"Matching last-receiver.txt must be removed");
        Require(!File.ReadAllText(Path.Combine(legacyCfg,"sunshine_state.json")).Contains(devA),"Legacy Sunshine cert for deleted receiver must be revoked");
        Require(!File.ReadAllText(Path.Combine(slotCfg,"sunshine_state.json")).Contains(devA),"Output-slot Sunshine cert for deleted receiver must be revoked");

        Require(Directory.Exists(dirB)&&File.Exists(Path.Combine(dirB,"device.json")),"Unrelated receiver directory must be preserved");
        Require(File.Exists(Path.Combine(tmpSettings,"receiver-plans",fpB+".json")),"Unrelated receiver plan must be preserved");
        Require(File.Exists(Path.Combine(tmpSettings,$"outputs-{devB}.json")),"Unrelated receiver outputs file must be preserved");
        Require(File.ReadAllText(Path.Combine(legacyCfg,"sunshine_state.json")).Contains(devB),"Unrelated receiver legacy cert must be preserved");
        Require(File.ReadAllText(Path.Combine(slotCfg,"sunshine_state.json")).Contains(devB),"Unrelated receiver slot cert must be preserved");

        // Path traversal guard on malformed fingerprint and resilience against malformed sunshine_state.json
        var outsideJson=Path.Combine(tmpSettings,"keep-outside.json");
        File.WriteAllText(outsideJson,"{}");
        File.WriteAllText(Path.Combine(legacyCfg,"sunshine_state.json"),"[]");
        MainWindow.CleanupReceiverStorage(tmpSettings,"192.168.9.99","..\\keep-outside",devA);
        Require(File.Exists(outsideJson),"Path traversal fingerprint must never delete files outside receiver-plans");

        // Same-IP receiver reinstall: identity mismatch detection + stale identity cleanup preserving new pairing
        Require(BoxClient.IsIdentityMismatch(new HttpRequestException("tls",new System.Security.Authentication.AuthenticationException("bad cert"))),
            "Wrapped AuthenticationException must be detected as identity mismatch");
        Require(!BoxClient.IsIdentityMismatch(new HttpRequestException("offline")),
            "Plain network HttpRequestException must not be misclassified as identity mismatch");
        var fpNew=new string('c',64);
        var devNew=new string('3',32);
        File.WriteAllText(Path.Combine(tmpSettings,"receiver-plans",fpNew+".json"),"{}");
        File.WriteAllText(Path.Combine(tmpSettings,$"outputs-{devNew}.json"),"[]");
        File.WriteAllText(Path.Combine(slotCfg,"sunshine_state.json"),
            JsonSerializer.Serialize(new { root=new { named_certs=new[] { new { name=$"Wyse {devB}", cert="old" }, new { name=$"Wyse {devNew}", cert="new" } } } }));
        MainWindow.CleanupReplacedIdentity(tmpSettings,fpB,devB,fpNew,devNew);
        Require(!File.Exists(Path.Combine(tmpSettings,"receiver-plans",fpB+".json")),"Replaced old plan must be deleted");
        Require(!File.Exists(Path.Combine(tmpSettings,$"outputs-{devB}.json")),"Replaced old outputs file must be deleted");
        Require(!File.ReadAllText(Path.Combine(slotCfg,"sunshine_state.json")).Contains(devB),"Replaced old cert must be revoked");
        Require(Directory.Exists(dirB)&&File.Exists(Path.Combine(dirB,"device.json")),"Same-IP device.json must remain intact on identity replacement");
        Require(File.Exists(Path.Combine(tmpSettings,"receiver-plans",fpNew+".json")),"New receiver plan must be preserved");
        Require(File.Exists(Path.Combine(tmpSettings,$"outputs-{devNew}.json")),"New outputs file must be preserved");
        Require(File.ReadAllText(Path.Combine(slotCfg,"sunshine_state.json")).Contains(devNew),"New cert must be preserved");
    }
    finally { if(Directory.Exists(tmpSettings))Directory.Delete(tmpSettings,recursive:true); }
}
{
    // Win64 receiver 59 Hz (integer-truncated 59.94 Hz) 4K display must normalize to 60 fps and match MttVDD 60 Hz mode.
    var win59Display=new DisplayInfo("DISPLAY1",600,340,new Mode(3840,2160,59),[new Mode(3840,2160,59)],Active:true,Primary:true);
    var exact59=DisplayLayoutPlan.ExactProfile(win59Display);
    Require(exact59 is { Width: 3840, Height: 2160, Fps: 60 },"59 Hz Windows receiver display must normalize to 60 fps exact profile");
    Require(Profiles.Supports(new Mode(3840,2160,60),exact59!),"Normalized 60 fps profile must match 60 Hz MttVDD virtual display mode");
    Require(Profiles.Supports(new Mode(3840,2160,60),new Profile(3840,2160,59,60000)),"Symmetric 59<->60 fps support must hold");
}
{
    // DisplayTopologyEngine & DisplayLayoutStore unit tests
    var primary = new DisplayRect(0, 0, 1920, 1080);
    var physSecond = new DisplayRect(-1920, 0, 1920, 1080);
    var ctx1 = DisplayTopologyEngine.ComputePhysicalContextKey([
        new PhysicalAnchor("MON-1", primary, true),
        new PhysicalAnchor("MON-2", physSecond, false)
    ]);
    var ctx1Reordered = DisplayTopologyEngine.ComputePhysicalContextKey([
        new PhysicalAnchor("MON-2", physSecond, false),
        new PhysicalAnchor("MON-1", primary, true)
    ]);
    var ctxSingle = DisplayTopologyEngine.ComputePhysicalContextKey([
        new PhysicalAnchor("MON-1", primary, true)
    ]);
    Require(ctx1 == ctx1Reordered && ctx1 != ctxSingle, "PhysicalContextKey must be order-independent and distinguish physical topologies");

    // Default right placement with Y clamping for >= 64px shared edge
    var offsetRight = new DisplayRect(1920, 900, 1366, 768);
    var placedNew = DisplayTopologyEngine.PlaceDefaultRight(1920, 1080, [primary, offsetRight], primary);
    Require(placedNew.X == offsetRight.Right && placedNew.TouchesSufficiently(offsetRight) && !placedNew.Intersects(offsetRight) && !placedNew.Intersects(primary),
        "New display must default to the right of rightmost display with >=64px shared vertical edge");

    // Preserve negative coordinates (left & above primary) + unseen defaults right
    var resolvedNeg = DisplayTopologyEngine.ResolveAndCompact(
        [primary],
        primary,
        [
            new MovableDisplay("left", new DisplayRect(-1366, 0, 1366, 768), HasSavedPosition: true),
            new MovableDisplay("top", new DisplayRect(0, -1080, 1920, 1080), HasSavedPosition: true),
            new MovableDisplay("new-right", new DisplayRect(0, 0, 1920, 1080), HasSavedPosition: false)
        ]).ToDictionary(r => r.Id, r => r.Rect);
    Require(resolvedNeg["left"] == new DisplayRect(-1366, 0, 1366, 768) &&
            resolvedNeg["top"] == new DisplayRect(0, -1080, 1920, 1080) &&
            resolvedNeg["new-right"] == new DisplayRect(1920, 0, 1920, 1080),
        "Saved negative coordinates must be preserved while unseen displays default to the right");

    // Compaction closes gap when middle monitor detaches & is idempotent
    var compacted = DisplayTopologyEngine.ResolveAndCompact(
        [primary],
        primary,
        [new MovableDisplay("far-right", new DisplayRect(3840, 0, 1366, 768), HasSavedPosition: true)]);
    Require(compacted.Single().Rect == new DisplayRect(1920, 0, 1366, 768),
        "Floating display after middle disconnect must compact tightly onto primary right edge");
    var compactedAgain = DisplayTopologyEngine.ResolveAndCompact(
        [primary],
        primary,
        compacted.Select(r => new MovableDisplay(r.Id, r.Rect, HasSavedPosition: true)).ToArray());
    Require(compactedAgain.SequenceEqual(compacted), "ResolveAndCompact must be idempotent without oscillation");

    // Overlap resolution when left monitor grows from 1080p to 4K + multi-physical anchors stay fixed
    var grownLeft = DisplayTopologyEngine.ResolveAndCompact(
        [primary, physSecond],
        primary,
        [new MovableDisplay("grown", new DisplayRect(-1920, 0, 3840, 2160), HasSavedPosition: true)]).Single().Rect;
    Require(!grownLeft.Intersects(primary) && !grownLeft.Intersects(physSecond) &&
            (grownLeft.TouchesSufficiently(primary) || grownLeft.TouchesSufficiently(physSecond)),
        "Resized display overlapping physical anchors must relocate to a valid non-overlapping adjacent edge");

    // Scale-aware SnapDrag
    var snapped = DisplayTopologyEngine.SnapDrag(1908, 12, 1366, 768, [primary], canvasScale: 0.15);
    Require(snapped.X == 1920 && snapped.Y == 0 && snapped.Guides.Count == 2,
        "SnapDrag must snap within screen-pixel-consistent threshold and produce alignment guides");

    // 1-to-1 MatchEntry with SharedEdid guard and unique-EDID port swap
    var entryA = new DisplayLayoutEntry("devA", "fpA", "DP1", "edid-1", 1920, 0, 1920, 1080);
    var entryB = new DisplayLayoutEntry("devA", "fpA", "DP3", "edid-shared", 3840, 0, 1366, 768);
    var entryC = new DisplayLayoutEntry("devA", "fpA", "HDMI1", "edid-shared", -1366, 0, 1366, 768);
    var claimed = new HashSet<int>();
    var swapIdx = DisplayTopologyEngine.MatchEntry(new LayoutKey("devA", "fpA", "DP2", "edid-1"), sharedEdid: false, [entryA, entryB, entryC], claimed, sameReceiverEdidCount: 1);
    Require(swapIdx == 0, "Unique non-shared EDID must match across connector swap");
    claimed.Add(swapIdx);
    var sharedSwapBlocked = DisplayTopologyEngine.MatchEntry(new LayoutKey("devA", "fpA", "DP4", "edid-shared"), sharedEdid: true, [entryA, entryB, entryC], claimed, sameReceiverEdidCount: 1);
    Require(sharedSwapBlocked == -1, "Shared EDID must not migrate across connectors");
    var sharedExact = DisplayTopologyEngine.MatchEntry(new LayoutKey("devA", "fpA", "HDMI1", "edid-shared"), sharedEdid: true, [entryA, entryB, entryC], claimed, sameReceiverEdidCount: 2);
    Require(sharedExact == 2, "Shared EDID must still match its exact connector");

    // DisplayLayoutStore CRUD, non-destructive partial-online merge, context-keyed active profile, receiver deletion, corrupt recovery
    var layoutDir = Directory.CreateTempSubdirectory("screenbridge-layout-store-");
    try
    {
        var store = new DisplayLayoutStore(layoutDir.FullName);
        Require(store.AutoRestore, "AutoRestore must default to true");
        store.SetAutoRestore(false);
        Require(!new DisplayLayoutStore(layoutDir.FullName).AutoRestore, "AutoRestore toggle must persist");
        store.SetAutoRestore(true);

        var p1 = store.CreateProfile("Office", ctx1, [
            new DisplayLayoutEntry("devA", "fpA", "DP1", "edid-a", 1920, 0, 1920, 1080),
            new DisplayLayoutEntry("devB", "fpB", "HDMI1", "edid-b", -1366, 0, 1366, 768)
        ], makeActive: true);
        var p2 = store.CreateProfile("Compact", ctxSingle, [
            new DisplayLayoutEntry("devA", "fpA", "DP1", "edid-a", 1920, 0, 1920, 1080)
        ], makeActive: true);

        Require(store.GetActiveProfile(ctx1)?.Id == p1.Id && store.GetActiveProfile(ctxSingle)?.Id == p2.Id,
            "Active profile must be tracked independently per physical display context");

        // Partial-online merge: saving while only devA is online must preserve devB's entry!
        store.MergeProfileEntries(p1.Id, ctx1, [
            new DisplayLayoutEntry("devA", "fpA", "DP1", "edid-a", 1920, 120, 1920, 1080)
        ]);
        var reloaded = new DisplayLayoutStore(layoutDir.FullName);
        var reloadedP1 = reloaded.GetProfile(p1.Id)!;
        Require(reloadedP1.Entries.Count == 2 &&
                reloadedP1.Entries.Single(e => e.DeviceId == "devA").Y == 120 &&
                reloadedP1.Entries.Single(e => e.DeviceId == "devB").X == -1366,
            "Partial-online merge must update live receiver without deleting offline receiver entries");

        // Receiver removal strips only devB entries
        Require(reloaded.RemoveReceiver("devB", "fpB"), "RemoveReceiver should report change when entries removed");
        Require(reloaded.GetProfile(p1.Id)!.Entries.Count == 1 && reloaded.GetProfile(p1.Id)!.Entries[0].DeviceId == "devA",
            "RemoveReceiver must strip removed receiver entries while preserving others");

        // Rename & delete profile
        Require(reloaded.RenameProfile(p2.Id, "Travel") && reloaded.GetProfile(p2.Id)!.Name == "Travel", "Profile rename failed");
        Require(reloaded.DeleteProfile(p2.Id) && reloaded.GetProfile(p2.Id) is null, "Profile delete failed");

        // Hand-edited JSON with null entries array must sanitize cleanly without throwing
        File.WriteAllText(Path.Combine(layoutDir.FullName, "display-layouts.json"),
            """{"schema_version":1,"auto_restore":true,"profiles":[{"id":"p1","name":"NullEntries","entries":null},null]}""");
        var sanitized = new DisplayLayoutStore(layoutDir.FullName);
        Require(sanitized.ListProfiles().Count == 1 && sanitized.ListProfiles()[0].Entries.Count == 0,
            "Null entries or null profile records must sanitize cleanly on load");

        // Corrupt JSON recovery
        File.WriteAllText(Path.Combine(layoutDir.FullName, "display-layouts.json"), "{ not valid json");
        var recovered = new DisplayLayoutStore(layoutDir.FullName);
        Require(recovered.ListProfiles().Count == 0 && File.Exists(Path.Combine(layoutDir.FullName, "display-layouts.json.corrupt")),
            "Corrupt display-layouts.json must back up and initialize cleanly");
    }
    finally { layoutDir.Delete(recursive: true); }
    TestStreamingPerformance();
    var perfDir = Directory.CreateTempSubdirectory("screenbridge-budget-");
    try
    {
        // Aggregate bitrate budget: Wyse dual 1080p60 (20+20=40 Mbps) must scale down to <= 32 Mbps; modern Debian (80 Mbps) & Win64 keep 40 Mbps; Android caps at 20 Mbps
        var android4k = DisplayLayoutPlan.ExactProfile(new DisplayInfo("ANDROID1", 150, 70, new Mode(1920, 1080, 60), [new Mode(1920, 1080, 60)], Active: true), qualityMode: null, platform: "android");
        Require(android4k is { BitrateKbps: <= 20000 }, "Android bitrate must cap at 20 Mbps");
        var r1 = new DisplayLayoutPlan.Route("DP1", "e1", Guid.NewGuid(), new Profile(1920, 1080, 60, 20000), 48989);
        var r2 = new DisplayLayoutPlan.Route("DP3", "e2", Guid.NewGuid(), new Profile(1920, 1080, 60, 20000), 49021);
        var wyseBudgeted = DisplayLayoutPlan.ApplyAggregateBitrateBudget([r1, r2], "linux");
        Require(wyseBudgeted.Sum(r => r.Profile.BitrateKbps) <= DisplayLayoutPlan.WyseAggregateBitrateKbps &&
                wyseBudgeted.All(r => r.Profile.BitrateKbps == 16000),
            "Wyse dual-display aggregate bitrate budget failed");
        var modernDebianBudgeted = DisplayLayoutPlan.ApplyAggregateBitrateBudget([r1, r2], "linux", hardwareMaxBitrateKbps: 80000);
        Require(modernDebianBudgeted.Sum(r => r.Profile.BitrateKbps) == 40000,
            "Modern Debian GPU reporting 80 Mbps must not be capped to Wyse 32 Mbps budget");
        var rBig = new DisplayLayoutPlan.Route("DP1", "e1", Guid.NewGuid(), new Profile(3840, 2160, 60, 40000), 48989);
        var rSmall = new DisplayLayoutPlan.Route("DP3", "e2", Guid.NewGuid(), new Profile(1280, 720, 60, 8000), 49021);
        var waterfilled = DisplayLayoutPlan.ApplyAggregateBitrateBudget([rBig, rSmall], "linux", hardwareMaxBitrateKbps: 20000);
        Require(waterfilled[0].Profile.BitrateKbps == 12000 && waterfilled[1].Profile.BitrateKbps == 8000 &&
                waterfilled.Sum(r => r.Profile.BitrateKbps) == 20000,
            "Water-filling bitrate budget must strictly honor 20 Mbps cap alongside 8 Mbps floor");
        var winBudgeted = DisplayLayoutPlan.ApplyAggregateBitrateBudget([r1, r2], "windows");
        Require(winBudgeted.Sum(r => r.Profile.BitrateKbps) == 40000, "Win64 routes must not be capped by Wyse aggregate budget");

        var beforeEpoch = MultiDisplay.TopologyEpoch;
        MultiDisplay.InvalidateTopologyCache();
        Require(MultiDisplay.TopologyEpoch > beforeEpoch, "InvalidateTopologyCache must advance topology epoch");

        // v0.3.0 Canvas zoom, pan reset, and cached release hydration + dual cert revocation tests
        using (var canvas = new DisplayLayoutCanvas { Size = new Size(640, 360) })
        {
            canvas.SetTiles([
                new CanvasDisplayTile("phys-1", "1", "Primary", "1920x1080", new DisplayRect(0, 0, 1920, 1080), Physical: true, Primary: true),
                new CanvasDisplayTile("ext-1", "2", "Debian DP1", "1920x1080", new DisplayRect(1920, 0, 1920, 1080), Physical: false, Primary: false)
            ]);
            var baseScale = canvas.CurrentScale;
            Require(canvas.ZoomPercent == 100 && baseScale > 0, "Canvas must initialize at 100% fit scale");
            canvas.ZoomIn();
            Require(canvas.ZoomPercent > 100 && canvas.CurrentScale > baseScale, "ZoomIn must increase zoom percentage and scale");
            for (var z = 0; z < 20; z++) canvas.ZoomIn();
            Require(canvas.ZoomPercent <= 250, "ZoomIn must clamp at maximum zoom");
            for (var z = 0; z < 40; z++) canvas.ZoomOut();
            Require(canvas.ZoomPercent >= 40, "ZoomOut must clamp at minimum zoom");
            canvas.ResetView();
            Require(canvas.ZoomPercent == 100 && Math.Abs(canvas.CurrentScale - baseScale) < 1e-6, "ResetView must restore 100% fit scale");
        }

        // Cached release hydration without network
        var updCacheDir = Directory.CreateDirectory(Path.Combine(perfDir.FullName, "updates"));
        var cachedJson = """
            {
              "etag": "\"test\"",
              "checkedAtUtc": "2026-12-07T00:00:00Z",
              "releases": [
                {
                  "tagName": "v9.9.9",
                  "name": "v9.9.9",
                  "body": "Test release",
                  "htmlUrl": "https://github.com/myucxy/ScreenBridge/releases/tag/v9.9.9",
                  "prerelease": false,
                  "publishedAt": "2026-12-07T00:00:00Z",
                  "windowsAsset": { "name": "ScreenBridge-9.9.9-Windows-x64.exe", "downloadUrl": "https://github.com/myucxy/ScreenBridge/releases/download/v9.9.9/ScreenBridge-9.9.9-Windows-x64.exe", "size": 100 },
                  "receiverAsset": { "name": "screenbridge-receiver_9.9.9-1_amd64.deb", "downloadUrl": "https://github.com/myucxy/ScreenBridge/releases/download/v9.9.9/screenbridge-receiver_9.9.9-1_amd64.deb", "size": 100 }
                }
              ]
            }
            """;
        File.WriteAllText(Path.Combine(updCacheDir.FullName, "releases-cache.json"), cachedJson);
        using (var updSvc = new UpdateService(perfDir.FullName))
        {
            var hydrated = updSvc.ReadCachedLatestRelease(includePrereleases: false);
            Require(hydrated is { CleanVersion: "9.9.9", ReceiverDebVersion: "9.9.9-1" }, "ReadCachedLatestRelease must synchronously hydrate cached GitHub release");
        }

        // Dual cert revocation: both ScreenBridge <id> and legacy Wyse <id> must be revoked while preserving unrelated clients
        var revokeDir = Directory.CreateDirectory(Path.Combine(perfDir.FullName, "capture", "config"));
        var dualDev = "fedcba9876543210fedcba9876543210";
        var dualState = Path.Combine(revokeDir.FullName, "sunshine_state.json");
        File.WriteAllText(dualState, JsonSerializer.Serialize(new
        {
            root = new
            {
                named_certs = new[]
                {
                    new { name = $"ScreenBridge {dualDev}", uuid = "new" },
                    new { name = $"Wyse {dualDev}", uuid = "old" },
                    new { name = "Other Client", uuid = "keep" }
                }
            }
        }));
        MultiDisplay.RevokeOfflinePairings(perfDir.FullName, dualDev);
        var afterRevoke = File.ReadAllText(dualState);
        Require(!afterRevoke.Contains($"ScreenBridge {dualDev}") && !afterRevoke.Contains($"Wyse {dualDev}") && afterRevoke.Contains("Other Client"),
            "RevokeOfflinePairings must remove both ScreenBridge and legacy Wyse certs while preserving others");

        // v0.4.0: Setup-x64.exe installer-only release selection, per-output occupied display filtering, and OUTPUT_IN_USE error message
        var v040ReleaseJson = """
            [
              {
                "tag_name": "v0.4.0",
                "name": "v0.4.0",
                "body": "Installer only release",
                "html_url": "https://github.com/myucxy/ScreenBridge/releases/tag/v0.4.0",
                "draft": false,
                "prerelease": false,
                "published_at": "2026-12-07T00:00:00Z",
                "assets": [
                  { "name": "ScreenBridge-0.4.0-Setup-x64.exe", "browser_download_url": "https://github.com/myucxy/ScreenBridge/releases/download/v0.4.0/ScreenBridge-0.4.0-Setup-x64.exe", "size": 50000000 },
                  { "name": "screenbridge-receiver_0.4.0-1_amd64.deb", "browser_download_url": "https://github.com/myucxy/ScreenBridge/releases/download/v0.4.0/screenbridge-receiver_0.4.0-1_amd64.deb", "size": 7000000 },
                  { "name": "SHA256SUMS.txt", "browser_download_url": "https://github.com/myucxy/ScreenBridge/releases/download/v0.4.0/SHA256SUMS.txt", "size": 512 },
                  { "name": "SHA256SUMS.txt.sig", "browser_download_url": "https://github.com/myucxy/ScreenBridge/releases/download/v0.4.0/SHA256SUMS.txt.sig", "size": 64 }
                ]
              }
            ]
            """;
        using var v040Doc = JsonDocument.Parse(v040ReleaseJson);
        var parsedV040 = UpdateService.ParseReleasesJson(v040Doc.RootElement);
        Require(parsedV040.Length == 1 && parsedV040[0].WindowsAsset?.Name == "ScreenBridge-0.4.0-Setup-x64.exe",
            "v0.4.0 ParseReleasesJson must select Setup-x64.exe installer asset");

        var sharedDisp1 = new DisplayInfo("DP1", 527, 296, new Mode(1920, 1080, 60), [new Mode(1920, 1080, 60)], Active: true, Primary: true, EdidSha256: "edid-a", Number: 1);
        var sharedDisp2 = new DisplayInfo("DP2", 527, 296, new Mode(1920, 1080, 60), [new Mode(1920, 1080, 60)], Active: true, Primary: false, EdidSha256: "edid-b", Number: 2);
        var sharedStatus = new BoxStatus("dev-shared", 1, "waiting_host", sharedDisp1, null, null, null, true, null, "outputs",
            Displays: [sharedDisp1, sharedDisp2],
            Outputs: [new OutputStatus("DP1", "in_use", Occupied: true)],
            Usage: "shared");
        var eligibleShared = new ReceiverPreferences().Eligible(sharedStatus);
        Require(eligibleShared.Length == 1 && eligibleShared[0].Connector == "DP2",
            "ReceiverPreferences.Eligible must exclude outputs occupied by another host while keeping free sibling displays");
        Require(UiLanguage.Error("OUTPUT_IN_USE").Length > 0 && !UiLanguage.Error("OUTPUT_IN_USE").Contains("OUTPUT_IN_USE"),
            "UiLanguage.Error must provide localized message for OUTPUT_IN_USE");
        using (var soft=System.Text.Json.JsonDocument.Parse("""{"error":"OUTPUT_PIXEL_LIMIT","reason":"software_decode"}"""))
        using (var plain=System.Text.Json.JsonDocument.Parse("""{"error":"OUTPUT_PIXEL_LIMIT"}"""))
        {
            Require(BoxClient.ResponseError(soft.RootElement)=="OUTPUT_SOFTWARE_PIXEL_LIMIT" &&
                BoxClient.ResponseError(plain.RootElement)=="OUTPUT_PIXEL_LIMIT" && UiLanguage.Error("OUTPUT_SOFTWARE_PIXEL_LIMIT").Contains("VA-API"),
                "Decoder diagnostics must distinguish software decoding while preserving ordinary pixel limit errors");
        }

        // v0.4.1: MultiDisplay.SameRunningRoute must ignore dynamic shared bitrate-only changes to prevent dual-host ping-pong reconnect loops
        var routeCapId = Guid.NewGuid();
        var running20m = new DisplayLayoutPlan.Route("DP1", "edid-a", routeCapId, new Profile(1920, 1080, 60, 20000, "balanced"), 48989);
        var wanted16m = running20m with { Profile = running20m.Profile with { BitrateKbps = 16000 } };
        var wanted75hz = running20m with { Profile = running20m.Profile with { Fps = 75 } };
        var wantedSharp = running20m with { Profile = running20m.Profile with { QualityMode = "sharp_text" } };
        Require(MultiDisplay.SameRunningRoute(running20m, wanted16m),
            "SameRunningRoute must keep healthy stream alive when only dynamic BitrateKbps changes");
        Require(!MultiDisplay.SameRunningRoute(running20m, wanted75hz) && !MultiDisplay.SameRunningRoute(running20m, wantedSharp),
            "SameRunningRoute must detect real resolution/FPS/quality changes");
        var covered=new OutputStatus(running20m.Connector,"waiting_host",PowerState:"waking");
        var liveMode=new Mode(running20m.Profile.Width,running20m.Profile.Height,running20m.Profile.Fps);
        Require(MultiDisplay.CanResumeCoveredOutput(covered,running20m,wanted16m,"virtual-screen","VIRTUAL-SCREEN",liveMode),
            "Wake should reuse the verified capture and allow a bitrate-only change");
        Require(!MultiDisplay.CanResumeCoveredOutput(covered,running20m,wanted75hz,"virtual-screen","virtual-screen",liveMode)&&
            !MultiDisplay.CanResumeCoveredOutput(covered,running20m,wanted16m,"virtual-screen","replacement",liveMode)&&
            !MultiDisplay.CanResumeCoveredOutput(covered,running20m,wanted16m,null,null,liveMode)&&
            !MultiDisplay.CanResumeCoveredOutput(covered,running20m,wanted16m,"virtual-screen","virtual-screen",liveMode with {Width=640}),
            "Wake must not reuse an unverified or differently configured virtual display");
        Require(!MultiDisplay.CanResumeCoveredOutput(covered with {LastError="VIDEO_PAIR_REQUIRED"},running20m,wanted16m,"virtual-screen","virtual-screen",liveMode)&&
            !MultiDisplay.CanResumeCoveredOutput(covered with {Occupied=true},running20m,wanted16m,"virtual-screen","virtual-screen",liveMode)&&
            !MultiDisplay.CanResumeCoveredOutput(covered with {PowerState="locked"},running20m,wanted16m,"virtual-screen","virtual-screen",liveMode),
            "Wake must not bypass pairing recovery, another host's ownership, or lock protection");

        // v0.5.0 regression checks: stale layout EDID mismatch, portrait split bounds, and DesktopControl RequestId/WakeSupported serialization
        var replacedDisp = new DisplayInfo("DP-1", 527, 296, new Mode(1920, 1080, 60), [new Mode(1920, 1080, 60)], Active: true, Primary: true, EdidSha256: "edid-new");
        var stalePlan = new DisplaySplitPlan("DP-1", "edid-old", [1, 1], [1], [new SplitSlot(1, 0, 0, 1, 1, true), new SplitSlot(2, 1, 0, 1, 1, true)]);
        var staleStatus = new BoxStatus("dev-stale", 2, "waiting_host", replacedDisp, null, null, null, true, null, "outputs",
            Displays: [replacedDisp],
            Config: new ReceiverConfig("epoch-1", 1, "Box", [new PublishedLayout(stalePlan, new Dictionary<int, string> { [1] = "r1", [2] = "r2" }, 1)], [], "cur-1"));
        var selectableWithStale = staleStatus.SelectableDisplays;
        Require(selectableWithStale.Length == 1 && selectableWithStale[0].Connector == "DP-1",
            "Stale published layout with mismatched EDID must not hide the replaced physical display");
        Require(DisplaySplitPlan.IsSupportedMode(720, 2560, 60) && DisplaySplitPlan.IsSupportedMode(1080, 1920, 60) &&
            !DisplaySplitPlan.IsSupportedMode(4096, 2160, 60) && !DisplaySplitPlan.IsSupportedMode(2160, 4096, 60),
            "DisplaySplitPlan.IsSupportedMode must be orientation-agnostic up to 3840x2160");
        var cmdJson = JsonSerializer.Serialize(new DesktopCommand("refresh-all", RequestId: 42));
        var cmdBack = JsonSerializer.Deserialize<DesktopCommand>(cmdJson);
        var replyJson = JsonSerializer.Serialize(new DesktopReply(RequestId: 42, Settings: new DesktopSettings(
            "zh-CN", true, false, false, "C:\\ScreenBridge", "10.0.0.1", "fp", false, "balanced", false, null,
            true, false, false, "ready", "100%", true, false, "0.5.0", "ok", false, null, false, null, [], null, WakeSupported: true)));
        var replyBack = JsonSerializer.Deserialize<DesktopReply>(replyJson);
        Require(cmdBack?.RequestId == 42 && replyBack?.RequestId == 42 && replyBack.Settings?.WakeSupported == true,
            "DesktopCommand/DesktopReply must preserve RequestId and WakeSupported across JSON serialization");
        Require(ReceiverTouchPolicy.Ready("windows","rendering_unverified") && ReceiverTouchPolicy.Ready("linux","rendering_unverified") &&
            !ReceiverTouchPolicy.Ready("android","rendering_unverified") && ReceiverTouchPolicy.Ready("android","streaming") &&
            !ReceiverTouchPolicy.Ready("android","starting"), "Receiver-specific touch readiness must match the receiver protocol");
        Require(ReceiverTouchPolicy.Mapped("windows",[sharedDisp1],["DP1"]) && !ReceiverTouchPolicy.Mapped("linux",[sharedDisp1],["DP1~1"]) &&
            ReceiverTouchPolicy.Mapped("android",[sharedDisp1],["DP1~1","DP1~2"]) && !ReceiverTouchPolicy.Mapped("android",[sharedDisp1],["DP2~1"]) &&
            !ReceiverTouchPolicy.Mapped("windows",[sharedDisp1,sharedDisp2],["DP1"]) && !ReceiverTouchPolicy.Mapped("android",[sharedDisp1],[]),
            "Touch must be bound to one physical panel and supported routes only");
    }
    finally { perfDir.Delete(recursive: true); }

    Console.WriteLine("Passed: performance profiles, Sunshine security invariants, Wyse/Android bitrate budget, topology cache, canvas zoom, cached release hydration, dual cert revocation, and v0.4.0 multi-host/installer checks.");
}

Console.WriteLine("Passed: profile intersection, validation status, EDID/DPI, 59.94 Hz handling, full fingerprint requirement.");
Console.WriteLine("Passed: display topology compaction, snapping, EDID matching, and non-destructive layout profile store.");
Console.WriteLine("Passed: Windows Chinese/English interface switch and saved language reload.");
Console.WriteLine("Passed: automatic retry backoff, stable recovery, and pause isolation.");
Console.WriteLine("Passed: release version ordering, channel selection, and atomic self-update swap.");
Console.WriteLine("Passed: multi-DPI stroke scaling, working-area clamping, and non-truncating button sizing.");
TestReceiverStorageCleanup();
Console.WriteLine("Passed: receiver deletion cleanup of pairing files, output bindings, preferences, and Sunshine certs.");

static class DashboardSnapshot
{
    internal static void Save(Form form,string path)
    {
        form.Refresh();
        using var image=new Bitmap(form.Width,form.Height);
        using(var graphic=Graphics.FromImage(image))
        {
            var dc=graphic.GetHdc();
            bool printed;
            try { printed=PrintWindow(form.Handle,dc,2); }
            finally { graphic.ReleaseHdc(dc); }
            if(!printed)form.DrawToBitmap(image,new Rectangle(Point.Empty,image.Size));
        }
        image.Save(path,System.Drawing.Imaging.ImageFormat.Png);
    }

    [DllImport("user32.dll")]
    [return:MarshalAs(UnmanagedType.Bool)]
    static extern bool PrintWindow(nint window,nint dc,uint flags);
}

sealed class MarkerWindow(bool windowed) : Form
{
    protected override bool ShowWithoutActivation => windowed;

    internal void RaiseWithoutActivation()
    {
        const uint NoMoveOrResizeOrActivate=0x13;
        SetWindowPos(Handle,new IntPtr(-1),0,0,0,0,NoMoveOrResizeOrActivate);
    }

    [DllImport("user32.dll")]
    static extern bool SetWindowPos(IntPtr window, IntPtr insertAfter, int x, int y, int width, int height, uint flags);
}
