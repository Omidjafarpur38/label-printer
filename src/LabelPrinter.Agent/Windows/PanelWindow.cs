using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace LabelPrinter.Agent.Windows;

/// <summary>Chromium can reuse an older process and ignore --window-size. Fit only the newly opened panel.</summary>
[SupportedOSPlatform("windows")]
internal static class PanelWindow
{
    internal const int Width = 800, Height = 540;
    private const string Title = "فلو پرینت — Flow Print";
    private const int MonitorDefaultToNearest = 2, SwRestore = 9;
    private const uint NoZOrder = 4, NoActivate = 16;

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo { public int Size; public Rect Bounds, Work; public int Flags; }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint FindWindowEx(nint parent, nint after, string className, string title);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32.dll")] private static extern bool IsZoomed(nint hwnd);
    [DllImport("user32.dll")] private static extern bool IsIconic(nint hwnd);
    [DllImport("user32.dll")] private static extern bool ShowWindow(nint hwnd, int command);
    [DllImport("user32.dll")] private static extern nint MonitorFromWindow(nint hwnd, int flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfo(nint monitor, ref MonitorInfo info);
    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int width, int height, uint flags);

    internal static HashSet<nint> VisiblePanels()
    {
        HashSet<nint> panels = [];
        nint hwnd = 0;
        while ((hwnd = FindWindowEx(0, hwnd, "Chrome_WidgetWin_1", Title)) != 0)
            if (IsWindowVisible(hwnd)) panels.Add(hwnd);
        return panels;
    }

    internal static void FitNewPanel(HashSet<nint> existing)
    {
        // The launcher process can exit before the real window appears in the existing browser.
        for (var attempt = 0; attempt < 50; attempt++)
        {
            Thread.Sleep(100);
            var hwnd = VisiblePanels().FirstOrDefault(h => !existing.Contains(h));
            if (hwnd == 0) continue;
            if (IsIconic(hwnd)) return;
            var monitor = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
            if (!GetMonitorInfo(MonitorFromWindow(hwnd, MonitorDefaultToNearest), ref monitor)) return;
            var area = monitor.Work;
            var width = Math.Min(Width, area.Right - area.Left);
            var height = Math.Min(Height, area.Bottom - area.Top);
            if (IsZoomed(hwnd)) ShowWindow(hwnd, SwRestore);
            SetWindowPos(hwnd, 0, area.Left + (area.Right - area.Left - width) / 2,
                area.Top + (area.Bottom - area.Top - height) / 2, width, height, NoZOrder | NoActivate);
            return;
        }
    }
}
