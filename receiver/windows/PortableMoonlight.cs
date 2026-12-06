using System.IO.Compression;
using System.Security.Cryptography;

namespace ScreenBridge.Receiver;

static class PortableMoonlight
{
    internal const string Version = "6.2.0";
    internal const string ArchiveSHA256 = "6F91D268B41ED5CA8066D9D7578DC403B8DB190991FF48F00B1700465F8F7EBF";
    internal static bool IsBundled => typeof(PortableMoonlight).Assembly.GetManifestResourceInfo("ScreenBridge.Receiver.Moonlight") is not null;

    internal static string Prepare(string root, string? localArchive)
    {
        using var data = localArchive is null
            ? typeof(PortableMoonlight).Assembly.GetManifestResourceStream("ScreenBridge.Receiver.Moonlight")
                ?? throw new IOException("The pinned Moonlight portable archive is unavailable.")
            : File.OpenRead(localArchive);
        if (Convert.ToHexString(SHA256.HashData(data)) != ArchiveSHA256)
            throw new IOException("The Moonlight portable archive failed SHA-256 verification.");
        data.Position = 0;
        using var zip = new ZipArchive(data, ZipArchiveMode.Read);
        var install = Path.Combine(root, $"Moonlight-{Version}-x64");
        var player = Path.Combine(install, "Moonlight.exe");
        if (!Directory.Exists(install))
        {
            var staging = Path.Combine(root, ".moonlight-" + Guid.NewGuid().ToString("N"));
            try
            {
                zip.ExtractToDirectory(staging);
                Directory.Move(staging, install);
            }
            finally
            {
                if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
            }
        }
        // Check the module directory as well as the executable so stale DLLs
        // from a different portable build cannot silently take its place.
        foreach (var entry in zip.Entries.Where(entry => entry.Name.Length != 0))
        {
            var installed = Path.Combine(install, entry.FullName);
            using var file = File.OpenRead(installed);
            using var expected = entry.Open();
            if (file.Length != entry.Length || !CryptographicOperations.FixedTimeEquals(SHA256.HashData(file), SHA256.HashData(expected)))
                throw new IOException("The installed Moonlight files failed verification.");
        }
        var fileCount = Directory.EnumerateFiles(install, "*", SearchOption.AllDirectories).Count();
        if (!File.Exists(player) || fileCount != zip.Entries.Count(entry => entry.Name.Length != 0))
            throw new IOException("The Moonlight directory does not match the pinned portable archive.");
        return player;
    }
}
