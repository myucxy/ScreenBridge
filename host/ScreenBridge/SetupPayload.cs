using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using static ScreenBridge.UiLanguage;

namespace ScreenBridge;

sealed class SetupPayload(string settings)
{
    internal const string CaptureArchiveHash = "21C832C50FFB075FFAEBFE836D40585C6D81B113564BD2F97C1B0EFFC3501463";
    internal const string CaptureHash = "8F059D04FFFC372206C28BDDEAC382A5C6A3D2F3E2BDB227E52E74E5B1366031";
    const string ProbeHash = "DAA120C46B6EB023F9D4DF535F1DBF9D24CB87DC14271E0177EDBE7F3056FD73";
    internal const string DriverHash = "E24210692B442B39AF763536330CE78B423F19342B7A7792C26DE3944E418B3A";
    readonly string _root = Path.Combine(settings,"capture");
    readonly string _binding = Path.Combine(settings,"capture-binding.json");

    public static bool Bundled => HasEmbedded("Capture") || (File.Exists(DepsPath("Capture")) && File.Exists(DepsPath("Driver")));

    static bool HasEmbedded(string name) =>
        typeof(SetupPayload).Assembly.GetManifestResourceInfo("Wyse.Setup." + name) is not null;

    internal static string DepsDirectory()
    {
        var baseDir = Path.GetDirectoryName(Environment.ProcessPath);
        if (string.IsNullOrWhiteSpace(baseDir)) baseDir = AppContext.BaseDirectory;
        return Path.Combine(baseDir, "deps");
    }

    internal static string DepsPath(string name) => name switch
    {
        "Capture" => Path.Combine(DepsDirectory(), "capture.zip"),
        "Driver" => Path.Combine(DepsDirectory(), "driver.zip"),
        _ => throw new ArgumentOutOfRangeException(nameof(name))
    };

    static string ExpectedArchiveHash(string name) => name switch
    {
        "Capture" => CaptureArchiveHash,
        "Driver" => DriverHash,
        _ => throw new ArgumentOutOfRangeException(nameof(name))
    };

    internal static Stream Read(string name)
    {
        Stream? source = typeof(SetupPayload).Assembly.GetManifestResourceStream("Wyse.Setup." + name);
        if (source is null)
        {
            var depsFile = DepsPath(name);
            if (!File.Exists(depsFile))
                throw new InvalidOperationException(Text("这个程序未包含安装组件。", "This copy does not include the setup components."));
            source = File.OpenRead(depsFile);
        }
        // Buffer into memory and verify whole-archive SHA-256 to eliminate TOCTOU and DLL sideloading.
        var buffer = new MemoryStream();
        using (source) source.CopyTo(buffer);
        buffer.Position = 0;
        var actual = Convert.ToHexString(SHA256.HashData(buffer));
        if (!actual.Equals(ExpectedArchiveHash(name), StringComparison.OrdinalIgnoreCase))
        {
            buffer.Dispose();
            throw new InvalidDataException(Text("内置安装组件完整性校验失败。", "The bundled setup archive failed integrity verification."));
        }
        buffer.Position = 0;
        return buffer;
    }

    static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (long Length, long Ticks, string Hash)> HashCache = new(StringComparer.OrdinalIgnoreCase);

    internal static bool Matches(string image,string sha256)
    {
        var info=new FileInfo(image);
        if(!info.Exists)return false;
        var full=info.FullName;
        var length=info.Length;
        var ticks=info.LastWriteTimeUtc.Ticks;
        if(HashCache.TryGetValue(full,out var cached)&&cached.Length==length&&cached.Ticks==ticks)
            return cached.Hash.Equals(sha256,StringComparison.OrdinalIgnoreCase);
        using var stream=File.OpenRead(full);
        var actual=Convert.ToHexString(SHA256.HashData(stream));
        HashCache[full]=(length,ticks,actual);
        return actual.Equals(sha256,StringComparison.OrdinalIgnoreCase);
    }

    public async Task Prepare(bool extend, bool installDriver=false, CancellationToken cancellation = default,
        int count=1, Mode[]? modes=null)
    {
        if(!OperatingSystem.IsWindowsVersionAtLeast(10,0,19045)||System.Runtime.InteropServices.RuntimeInformation.OSArchitecture!=System.Runtime.InteropServices.Architecture.X64)
            throw new InvalidOperationException(Text("请使用 Windows 10 22H2 或 Windows 11 的 x64 版本。", "Use an x64 edition of Windows 10 22H2 or Windows 11."));
        cancellation.ThrowIfCancellationRequested();
        await EnsureCapture();
        if (extend && !installDriver && WindowsDisplay.DriverStatus() != WindowsDisplay.DriverState.Ready)
            throw DriverSetup.PreparationRequired();
        var driverMissing=installDriver&&!WindowsDisplay.HasInstalledDriver();
        var engine=Path.Combine(_root,"sunshine.exe");
        var serviceMissing=installDriver&&IsDefaultInstallLocation()&&!CaptureService.HasCurrentRuntime();
        if(driverMissing||serviceMissing||(installDriver&&IsDefaultInstallLocation()&&!DriverSetup.HasFirewallRules(engine)))await DriverSetup.RequestInstall(engine,driverMissing,cancellation);
        if (installDriver)
        {
            var enable = DriverSetup.NeedsEnable(WindowsDisplay.DriverStatus(), interactive:true);
            if (enable || VirtualDisplaySetup.NeedsPreparation(count, modes))
                await DriverSetup.RequestVirtualDisplays(count, modes, enable, cancellation);
        }
        if(extend||installDriver)await WindowsDisplay.EnsurePhysicalPrimary();
        if(extend && WindowsDisplay.FindVirtualDisplays().Count==0)
        {
            var timer=Stopwatch.StartNew();
            do
            {
                if(WindowsDisplay.TryEnableVirtualDisplays(1)||WindowsDisplay.TryEnableSecondary()||WindowsDisplay.FindVirtualDisplays().Count>0)break;
                await Task.Delay(900,cancellation);
            }while(timer.Elapsed<TimeSpan.FromSeconds(12));
        }
        var virtualScreen=WindowsDisplay.FindVirtualDisplays().FirstOrDefault();
        if(extend && virtualScreen is null)
            throw new InvalidOperationException(Text("未检测到活动的虚拟副屏。请在高级设置中打开 Windows 显示设置检查。", "No active virtual secondary display was found. Check Windows display settings under Advanced."));

        var probe=Path.Combine(_root,"display-probe.exe");
        if(!Matches(probe,ProbeHash))throw InvalidBinding();
        var displays=await DetectDisplays(probe);
        var primary=WindowsDisplay.PrimaryMonitorId()??throw InvalidBinding();
        var primaryId=FindOutput(displays,primary,Screen.PrimaryScreen?.DeviceName)??throw InvalidBinding();
        var virtualId=FindOutput(displays,virtualScreen?.MonitorId,virtualScreen?.Name);
        if((extend&&virtualId is null)||primaryId==virtualId)throw InvalidBinding();
        var entry=new ManagedCapture.VerifiedHost(CaptureHash,primary,primaryId,virtualScreen?.Id??"",
            virtualScreen?.MonitorId??"",virtualId??Guid.Empty);
        Directory.CreateDirectory(settings);
        var temporary=_binding+".tmp";
        try
        {
            File.WriteAllText(temporary,JsonSerializer.Serialize(entry));
            File.Move(temporary,_binding,overwrite:true);
        }
        finally { if(File.Exists(temporary))try{File.Delete(temporary);}catch(IOException){} }
    }

    public async Task PrepareInstalledEnvironmentAsync()
    {
        if(!Bundled)return;
        if(!OperatingSystem.IsWindowsVersionAtLeast(10,0,19045)||System.Runtime.InteropServices.RuntimeInformation.OSArchitecture!=System.Runtime.InteropServices.Architecture.X64)
            return;
        await EnsureCapture();
        var driverMissing=!WindowsDisplay.HasInstalledDriver();
        var engine=Path.Combine(_root,"sunshine.exe");
        var firewallMissing=IsDefaultInstallLocation()&&!DriverSetup.HasFirewallRules(engine);
        var serviceMissing=IsDefaultInstallLocation()&&!CaptureService.HasCurrentRuntime();
        if(driverMissing||firewallMissing||serviceMissing)
            await DriverSetup.RequestInstall(engine,driverMissing);
    }

    public async Task AllowNetwork(string[]? outputExecutables = null, CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        await EnsureCapture();
        if(outputExecutables is {Length:>0})
            await DriverSetup.RequestOutputNetwork([Path.Combine(_root,"sunshine.exe"),..outputExecutables],cancellation);
        else
            await DriverSetup.RequestInstall(Path.Combine(_root,"sunshine.exe"),installDriver:false,cancellation);
    }

    bool IsDefaultInstallLocation()=>Path.GetFullPath(settings).Equals(Program.DefaultDataFolder(),StringComparison.OrdinalIgnoreCase);

    internal async Task EnsureCapture()
    {
        var marker=Path.Combine(_root,"wyse-payload-ready");
        var ready=File.Exists(marker)&&string.Equals(File.ReadAllText(marker).Trim(),CaptureHash,StringComparison.OrdinalIgnoreCase);
        if(!ready||!Matches(Path.Combine(_root,"display-probe.exe"),ProbeHash)||!Matches(Path.Combine(_root,"sunshine.exe"),CaptureHash))
            await Task.Run(InstallCapture);
    }

    void InstallCapture()
    {
        Directory.CreateDirectory(settings);
        var staging=Directory.CreateTempSubdirectory("wyse-capture-");
        try
        {
            using var payload=Read("Capture");
            using var archive=new ZipArchive(payload);
            archive.ExtractToDirectory(staging.FullName);
            if(!Matches(Path.Combine(staging.FullName,"sunshine.exe"),CaptureHash)||!Matches(Path.Combine(staging.FullName,"display-probe.exe"),ProbeHash))
                throw new InvalidDataException(Text("安装包的串流组件校验失败。", "The bundled streaming components failed verification."));
            Directory.CreateDirectory(_root);
            foreach(var source in staging.EnumerateFiles("*",SearchOption.AllDirectories))
            {
                if(source.Name.Equals("display-probe.exe",StringComparison.OrdinalIgnoreCase))continue;
                var destination=Path.Combine(_root,Path.GetRelativePath(staging.FullName,source.FullName));
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                var needsUpdate=!File.Exists(destination)||
                    (source.Name.Equals("sunshine.exe",StringComparison.OrdinalIgnoreCase)&&!Matches(destination,CaptureHash))||
                    new FileInfo(destination).Length!=source.Length;
                if(needsUpdate)
                {
                    var temporary=destination+".pending";
                    try
                    {
                        source.CopyTo(temporary,overwrite:true);
                        File.Move(temporary,destination,overwrite:true);
                    }
                    finally { if(File.Exists(temporary))try{File.Delete(temporary);}catch(IOException){} }
                }
            }
            var probe=Path.Combine(_root,"display-probe.exe");
            if(!Matches(probe,ProbeHash))
            {
                var temporary=probe+".pending";
                try
                {
                    File.Copy(Path.Combine(staging.FullName,"display-probe.exe"),temporary,overwrite:true);
                    File.Move(temporary,probe,overwrite:true);
                }
                finally { if(File.Exists(temporary))try{File.Delete(temporary);}catch(IOException){} }
            }
            var ready=Path.Combine(_root,"wyse-payload-ready");
            var readyTmp=ready+".pending";
            try
            {
                File.WriteAllText(readyTmp,CaptureHash);
                File.Move(readyTmp,ready,overwrite:true);
            }
            finally { if(File.Exists(readyTmp))try{File.Delete(readyTmp);}catch(IOException){} }
        }
        finally { try { staging.Delete(recursive:true); } catch(Exception error) when(error is IOException or UnauthorizedAccessException) { } }
    }

    internal record DisplayOutput(string Source,string Monitor,Guid Id);

    internal async Task<DisplayOutput[]> ReadDisplayOutputs(CancellationToken cancellation = default)
    {
        var probe = Path.Combine(_root, "display-probe.exe");
        if (!Matches(probe, ProbeHash)) throw InvalidBinding();
        return await DetectDisplays(probe,cancellation);
    }

    static async Task<DisplayOutput[]> DetectDisplays(string probe, CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        using var process=Process.Start(new ProcessStartInfo(probe){UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true})??throw InvalidBinding();
        var stdout=process.StandardOutput.ReadToEndAsync();
        try{await process.WaitForExitAsync(cancellation).WaitAsync(TimeSpan.FromSeconds(6),cancellation);}
        catch(Exception error) when(error is TimeoutException or OperationCanceledException)
        {
            try{if(!process.HasExited)process.Kill(entireProcessTree:true);}catch(InvalidOperationException){}
            if(error is OperationCanceledException)throw;
            throw InvalidBinding();
        }
        if(process.ExitCode!=0)throw InvalidBinding();
        return (await stdout).Split('\n',StringSplitOptions.TrimEntries|StringSplitOptions.RemoveEmptyEntries)
            .Select(line=>line.Split('\t'))
            .Where(parts=>parts.Length==3&&Guid.TryParse(parts[2],out _))
            .Select(parts=>new DisplayOutput(parts[0],parts[1],Guid.Parse(parts[2]))).ToArray();
    }

    internal static Guid? FindOutput(DisplayOutput[] outputs,string? monitor,string? source)
    {
        if(string.IsNullOrWhiteSpace(monitor)||string.IsNullOrWhiteSpace(source))return null;
        var matches=outputs.Where(entry=>entry.Monitor.Equals(monitor,StringComparison.OrdinalIgnoreCase)&&entry.Source.Equals(source,StringComparison.OrdinalIgnoreCase)).ToArray();
        if(matches.Length!=1)return null;
        var match=matches[0];
        if(match.Id==Guid.Empty||outputs.Count(entry=>entry.Id==match.Id)!=1||outputs.Count(entry=>entry.Source.Equals(source,StringComparison.OrdinalIgnoreCase))!=1||
            outputs.Count(entry=>entry.Monitor.Equals(monitor,StringComparison.OrdinalIgnoreCase))!=1)return null;
        return match.Id;
    }

    static Exception InvalidBinding()=>new InvalidOperationException(Text("无法唯一识别 Windows 的屏幕。请确认显示设置中的主屏与副屏各自独立。", "Windows display identity is ambiguous. Check that the primary and secondary displays are independent."));
}
