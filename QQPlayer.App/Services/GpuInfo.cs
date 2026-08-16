using Microsoft.Win32;

namespace QQPlayer.App.Services;

/// <summary>Adapter detection: RTX-related settings are hidden on non-NVIDIA GPUs (design §8).</summary>
public static class GpuInfo
{
    private const string DisplayClassKey =
        @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}";

    public static bool HasNvidiaGpu() => GetAdapterNames().Any(n => n.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase));

    public static string GetAdapterSummary()
    {
        var names = GetAdapterNames();
        return names.Count == 0 ? "未检测到显示适配器" : string.Join(" / ", names);
    }

    private static List<string> GetAdapterNames()
    {
        var result = new List<string>();
        try
        {
            using var root = Registry.LocalMachine.OpenSubKey(DisplayClassKey);
            if (root is null) return result;
            foreach (var sub in root.GetSubKeyNames())
            {
                using var adapter = root.OpenSubKey(sub);
                var desc = adapter?.GetValue("DriverDesc") as string;
                if (!string.IsNullOrWhiteSpace(desc)) result.Add(desc);
            }
        }
        catch
        {
            // Registry access failure → report empty; UI hides RTX settings.
        }
        return result;
    }
}
