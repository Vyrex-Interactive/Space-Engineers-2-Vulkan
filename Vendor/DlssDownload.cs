using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace SE2VK.Vendor;

/// <summary>
/// Fetches NVIDIA's Linux DLSS library from NVIDIA's own repository on the first start, because the SDK license
/// forbids shipping it with the source. The Windows game brings its own nvngx_dlss.dll.
/// </summary>
internal static class DlssDownload
{
    // Same commit as native/SE2VKNgx/build-linux.sh.
    private const string FileName = "libnvidia-ngx-dlss.so.310.9.16";
    private const string Url = "https://raw.githubusercontent.com/NVIDIA/DLSS/9981c6350dc58c0ce21f024fd65e31e851c31689/lib/Linux_x86_64/rel/" + FileName;
    private const string Sha256 = "30982c937afed85c96b8d313323de9a650a2eec6de1bb0f714b21750f4ce98f6";

    private static readonly CancellationTokenSource Exit = new();
    private static Task _task = Task.CompletedTask;

    internal static void Start(string folder) => _task = Task.Run(() => Fetch(folder));

    internal static void Wait() => _task.Wait();

    internal static void Cancel() => Exit.Cancel();

    private static async Task Fetch(string folder)
    {
        // NGX loads any version next to the shim, so a library the player put there stays.
        if (!File.Exists("/proc/driver/nvidia/version") || Directory.EnumerateFiles(folder, "libnvidia-ngx-dlss.so.*").Any(f => !f.EndsWith(".part")))
            return;
        string part = Path.Combine(folder, FileName + ".part");
        try
        {
            Plugin.Log("Native DLSS: downloading NVIDIA's DLSS library (57 MB) from github.com/NVIDIA/DLSS.");
            using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(3) };
            byte[] data = await http.GetByteArrayAsync(Url, Exit.Token);
            if (!Convert.ToHexString(SHA256.HashData(data)).Equals(Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("the checksum does not match");
            await File.WriteAllBytesAsync(part, data);
            File.Move(part, Path.Combine(folder, FileName), true);
            Plugin.Log("Native DLSS: download finished.");
        }
        catch (Exception e)
        {
            Plugin.Log($"Native DLSS: download failed, next try at the next start: {e.Message}");
        }
    }
}
