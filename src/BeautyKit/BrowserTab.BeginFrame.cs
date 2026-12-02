using System.Runtime.InteropServices;

namespace BeautyKit;

/// <summary>
/// EXPERIMENT (BB_EBF=1): instead of Chromium's internal frame timer, each visible tab is asked for a frame right after
/// every display refresh (DwmFlush returns once per composition), so frames line up with the monitor.
/// </summary>
public sealed partial class BrowserTab
{
    internal static bool ExternalBeginFrames { get; set; }

    private static readonly List<BrowserTab> s_tabs = [];
    private static Thread? s_vsync;

    private void RegisterForBeginFrames()
    {
        if (!ExternalBeginFrames) return;
        lock (s_tabs) s_tabs.Add(this);
    }

    private void UnregisterForBeginFrames()
    {
        if (!ExternalBeginFrames) return;
        lock (s_tabs) s_tabs.Remove(this);
    }

    internal static void StartBeginFrames()
    {
        if (!ExternalBeginFrames || s_vsync is not null) return;
        s_vsync = new Thread(VsyncLoop) { IsBackground = true, Name = "BeautyKit vsync", Priority = ThreadPriority.AboveNormal };
        s_vsync.Start();
    }

    private static void VsyncLoop()
    {
        var visible = new List<CefSharp.IBrowserHost>();
        while (true)
        {
            if (DwmFlush() != 0) Thread.Sleep(1000 / Math.Max(FrameRate, 1));
            visible.Clear();
            lock (s_tabs)
            {
                foreach (var tab in s_tabs)
                    if (!tab._hidden && tab.Host() is { } host) visible.Add(host);
            }
            foreach (var host in visible)
            {
                try { host.SendExternalBeginFrame(); } catch { }
            }
        }
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmFlush();
}
