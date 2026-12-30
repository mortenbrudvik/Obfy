using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace Obfy.Licensing;

/// <summary>
/// Computes a privacy-preserving, deterministic cross-platform hardware fingerprint (<c>hwid:&lt;32-hex&gt;</c>)
/// derived from stable OS machine identifiers mixed with an optional product salt via SHA-256.
/// </summary>
public static class ObfyHardwareId
{
    /// <summary>Computes the current machine's salted SHA-256 hardware ID.</summary>
    public static string Compute(string? productSalt = null)
    {
        var raw = ReadMachineIdentifier();
        var material = $"obfy-hwid-v1|{productSalt ?? string.Empty}|{raw}";
        using var sha = SHA256.Create();
        var digest = sha.ComputeHash(Encoding.UTF8.GetBytes(material));
        var sb = new StringBuilder(5 + 32);
        sb.Append("hwid:");
        for (var i = 0; i < 16; i++)
            sb.Append(digest[i].ToString("x2"));
        return sb.ToString();
    }

    private static string ReadMachineIdentifier()
    {
        try
        {
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
            {
                foreach (var path in new[] { "/etc/machine-id", "/var/lib/dbus/machine-id" })
                {
                    if (File.Exists(path))
                    {
                        var id = File.ReadAllText(path).Trim();
                        if (!string.IsNullOrEmpty(id))
                            return "linux:" + id;
                    }
                }
            }
            else if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                var guid = TryReadWindowsMachineGuid();
                if (!string.IsNullOrEmpty(guid))
                    return "win:" + guid;
            }
            else if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
            {
                var uuid = TryReadMacOsPlatformUuid();
                if (!string.IsNullOrEmpty(uuid))
                    return "mac:" + uuid;
            }
        }
        catch
        {
            // Fall through to deterministic environment fallback below.
        }

        return $"env:{Environment.MachineName}|{Environment.OSVersion.Platform}|{Environment.ProcessorCount}";
    }

    private static string? TryReadWindowsMachineGuid()
    {
        try
        {
            // Avoid a hard NuGet dependency on Microsoft.Win32.Registry by invoking reg.exe once or reading Registry if loaded.
            var regType = Type.GetType("Microsoft.Win32.Registry, Microsoft.Win32.Registry")
                          ?? Type.GetType("Microsoft.Win32.Registry, mscorlib");
            if (regType is not null)
            {
                var getValue = regType.GetMethod("GetValue", new[] { typeof(string), typeof(string), typeof(object) });
                var value = getValue?.Invoke(null, new object?[]
                {
                    @"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Cryptography",
                    "MachineGuid",
                    null
                }) as string;
                if (!string.IsNullOrWhiteSpace(value))
                    return value!.Trim();
            }
        }
        catch
        {
            // Ignore reflection/registry errors and fall back cleanly.
        }

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "reg",
                Arguments = @"query HKLM\SOFTWARE\Microsoft\Cryptography /v MachineGuid",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            using var proc = Process.Start(psi);
            if (proc is not null)
            {
                var output = proc.StandardOutput.ReadToEnd();
                proc.WaitForExit(2000);
                foreach (var line in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    var idx = line.IndexOf("REG_SZ", StringComparison.OrdinalIgnoreCase);
                    if (idx >= 0)
                    {
                        var val = line.Substring(idx + "REG_SZ".Length).Trim();
                        if (!string.IsNullOrEmpty(val))
                            return val;
                    }
                }
            }
        }
        catch
        {
            // Best-effort fallback.
        }

        return null;
    }

    private static string? TryReadMacOsPlatformUuid()
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "/usr/sbin/ioreg",
                Arguments = "-rd1 -c IOPlatformExpertDevice",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            using var proc = Process.Start(psi);
            if (proc is not null)
            {
                var output = proc.StandardOutput.ReadToEnd();
                proc.WaitForExit(2000);
                const string marker = "\"IOPlatformUUID\" = \"";
                var idx = output.IndexOf(marker, StringComparison.Ordinal);
                if (idx >= 0)
                {
                    var start = idx + marker.Length;
                    var end = output.IndexOf('"', start);
                    if (end > start)
                        return output.Substring(start, end - start).Trim();
                }
            }
        }
        catch
        {
            // Best-effort fallback.
        }

        return null;
    }
}
