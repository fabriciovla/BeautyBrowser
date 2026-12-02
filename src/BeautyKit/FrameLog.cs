using System.Collections.Concurrent;
using System.Diagnostics;

namespace BeautyKit;

/// <summary>TEMP-PERF (never commit): BB_FRAMELOG=1 writes wheel input, frame arrival and present times to %TEMP%\bb-frames.log.</summary>
internal static class FrameLog
{
    public static readonly bool On = Environment.GetEnvironmentVariable("BB_FRAMELOG") == "1";
    private static readonly ConcurrentQueue<string> s_q = new();
    private static readonly Timer? s_flush = On ? new Timer(_ => Flush(), null, 1000, 1000) : null;
    private static readonly string s_path = Path.Combine(Path.GetTempPath(), "bb-frames.log");

    static FrameLog()
    {
        if (On) File.WriteAllText(s_path, $"# freq={Stopwatch.Frequency}\n");
    }

    public static void Add(char kind, string extra = "")
    {
        if (!On) return;
        s_q.Enqueue($"{Stopwatch.GetTimestamp()} {kind} {Environment.CurrentManagedThreadId} {extra}");
    }

    private static void Flush()
    {
        if (s_q.IsEmpty) return;
        var sb = new System.Text.StringBuilder();
        while (s_q.TryDequeue(out var l)) sb.Append(l).Append('\n');
        File.AppendAllText(s_path, sb.ToString());
    }
}
