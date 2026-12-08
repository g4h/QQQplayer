using Microsoft.Win32;

namespace QQPlayer.App.Services;

/// <summary>Adapter detection: RTX-related settings are hidden on non-NVIDIA GPUs (design §8).</summary>
public static class GpuInfo
{
    private const string DisplayClassKey =
        @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}";

    private static readonly Lazy<IReadOnlyList<string>> CachedAdapters =
        new(ReadAdapterNames, LazyThreadSafetyMode.ExecutionAndPublication);

    private static readonly Lazy<bool> CachedHasNvidia =
        new(() => CachedAdapters.Value.Any(n => n.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase)),
            LazyThreadSafetyMode.ExecutionAndPublication);

    public static bool HasNvidiaGpu() => CachedHasNvidia.Value;

    public static string GetAdapterSummary()
    {
        var names = CachedAdapters.Value;
        return names.Count == 0 ? "未检测到显示适配器" : string.Join(" / ", names);
    }

    private static IReadOnlyList<string> ReadAdapterNames()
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
