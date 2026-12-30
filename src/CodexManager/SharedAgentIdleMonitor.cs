using Avalonia.Threading;

namespace CodexManager;

// All connected runtimes on the UI dispatcher use the same timer and memory signal.
internal static class SharedAgentIdleMonitor
{
    private static readonly HashSet<ChatRuntime> Runtimes = [];
    private static DispatcherTimer? timer;

    internal static void Add(ChatRuntime runtime)
    {
        if (!Runtimes.Add(runtime) || Runtimes.Count != 1) return;
        if (timer is null)
        {
            timer = new() { Interval = TimeSpan.FromSeconds(1) };
            timer.Tick += (_, _) => Check();
        }
        timer.Start();
    }

    internal static void Remove(ChatRuntime runtime)
    {
        if (Runtimes.Remove(runtime) && Runtimes.Count == 0) timer?.Stop();
    }

    private static void Check()
    {
        var now = DateTimeOffset.UtcNow;
        var memory = GC.GetGCMemoryInfo();
        var pressure = memory.HighMemoryLoadThresholdBytes > 0 && memory.MemoryLoadBytes >= memory.HighMemoryLoadThresholdBytes;
        foreach (var runtime in Runtimes.ToArray()) runtime.CheckIdle(now, pressure);
    }
}
