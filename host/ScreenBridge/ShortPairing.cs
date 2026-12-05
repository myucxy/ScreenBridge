using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using static ScreenBridge.UiLanguage;

namespace ScreenBridge;

static class ShortPairing
{
    internal sealed record Result(string? Fingerprint,string? Token,string? DeviceId,string? Error);
    const string Resource = "ScreenBridge.Pairing";
    static readonly JsonSerializerOptions Wire = new(JsonSerializerDefaults.Web) { PropertyNamingPolicy=JsonNamingPolicy.SnakeCaseLower };

    internal static async Task<Result> Pair(string settings,IPAddress address,string code,CancellationToken cancellation)
    {
        if(code.Length!=6||!code.All(char.IsAsciiDigit))throw new BoxRequestException("PAIR_CODE_INVALID");
        var executable=await Task.Run(()=>Extract(settings),cancellation);
        var start=new ProcessStartInfo(executable)
        {
            UseShellExecute=false, CreateNoWindow=true, RedirectStandardInput=true,
            RedirectStandardOutput=true
        };
        using var process=Process.Start(start)??throw new BoxRequestException("PAIR_SETUP_FAILED");
        try
        {
            await process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new { Address=address.ToString(), Code=code }).AsMemory(),cancellation);
            process.StandardInput.Close();
            var response=await process.StandardOutput.ReadToEndAsync(cancellation);
            await process.WaitForExitAsync(cancellation);
            if(process.ExitCode!=0||response.Length>2048)throw new BoxRequestException("PAIR_SETUP_FAILED");
            var outcome=JsonSerializer.Deserialize<Result>(response,Wire)??throw new BoxRequestException("PAIR_SETUP_FAILED");
            if(outcome.Error is { } error)throw new BoxRequestException(error);
            if(!ValidHex(outcome.Fingerprint,64)||!ValidHex(outcome.Token,64)||!ValidHex(outcome.DeviceId,32))
                throw new BoxRequestException("PAIR_SETUP_FAILED");
            return outcome;
        }
        finally
        {
            if(!process.HasExited)try{process.Kill();}catch(InvalidOperationException){}
        }
    }

    static bool ValidHex(string? value,int length)=>value?.Length==length&&value.All(Uri.IsHexDigit);

    static string Extract(string settings)
    {
        using var source=typeof(ShortPairing).Assembly.GetManifestResourceStream(Resource)??
            throw new InvalidOperationException(Text("请使用包含六位码配对组件的 Windows 一体包。","Use the all-in-one Windows package with six-digit pairing support."));
        var hash=Convert.ToHexString(SHA256.HashData(source));
        var directory=Path.Combine(settings,"pairing");
        Directory.CreateDirectory(directory);
        var executable=Path.Combine(directory,$"screenbridge-pair-{hash}.exe");
        if(SetupPayload.Matches(executable,hash))return executable;
        source.Position=0;
        var temporary=executable+"."+Guid.NewGuid().ToString("N")+".pending";
        try
        {
            using(var destination=File.Open(temporary,FileMode.CreateNew,FileAccess.Write))source.CopyTo(destination);
            File.Move(temporary,executable,overwrite:true);
            if(!SetupPayload.Matches(executable,hash))throw new BoxRequestException("PAIR_SETUP_FAILED");
        }
        finally { if(File.Exists(temporary))File.Delete(temporary); }
        return executable;
    }
}
