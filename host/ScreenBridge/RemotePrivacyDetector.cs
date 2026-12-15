using System.Runtime.InteropServices;
using System.Text;

namespace ScreenBridge;

[StructLayout(LayoutKind.Sequential)]
internal readonly record struct ScreenRect(int Left, int Top, int Right, int Bottom);

internal readonly record struct PrivacyWindowCandidate(uint ProcessId, bool Visible, bool Cloaked, bool TopMost,
    uint DisplayAffinity, ScreenRect Rect, string ClassName);

internal static class RemotePrivacyDetector
{
    const uint MonitorInfoPrimary = 1, LwaColorKey = 0x1, LwaAlpha = 0x2;
    const int GwlExStyle = -20, WsExTopmost = 0x0008, WsExLayered = 0x00080000, DwmwaCloaked = 14;

    internal static bool IsTransparentLayeredOverlay(bool hasLayeredAttributes, byte alpha, uint layeredFlags) =>
        hasLayeredAttributes && ((layeredFlags & LwaColorKey) != 0 || (layeredFlags & LwaAlpha) != 0 && alpha == 0);

    internal static bool IsPrivacyCoverWindow(PrivacyWindowCandidate candidate, ScreenRect primaryMonitor, uint currentProcessId) =>
        candidate.ProcessId != currentProcessId && candidate.Visible && !candidate.Cloaked && candidate.TopMost &&
        candidate.DisplayAffinity is 0x01 or 0x11 &&
        !string.Equals(candidate.ClassName, "CodexComputerUseSwiftOverlay", StringComparison.OrdinalIgnoreCase) &&
        CoversPrimary(candidate.Rect, primaryMonitor);

    static bool CoversPrimary(ScreenRect window, ScreenRect primary)
    {
        var width = (long)primary.Right - primary.Left;
        var height = (long)primary.Bottom - primary.Top;
        if (width <= 0 || height <= 0) return false;
        var overlapWidth = (long)Math.Min(window.Right, primary.Right) - Math.Max(window.Left, primary.Left);
        var overlapHeight = (long)Math.Min(window.Bottom, primary.Bottom) - Math.Max(window.Top, primary.Top);
        if (overlapWidth <= 0 || overlapHeight <= 0) return false;
        // Arbitrary RECT coordinates can exceed Int64 after scaling the area to a percentage.
        if (width > long.MaxValue / 100 / height)
            return (Int128)overlapWidth * overlapHeight * 100 >= (Int128)width * height * 95;
        return overlapWidth * overlapHeight * 100 >= width * height * 95;
    }

    internal static bool DetectActive()
    {
        try
        {
            ScreenRect primary = default;
            EnumDisplayMonitors(0, 0, (monitor, _, _, _) =>
            {
                var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
                if (!GetMonitorInfo(monitor, ref info) || (info.Flags & MonitorInfoPrimary) == 0) return true;
                primary = info.Monitor;
                return false;
            }, 0);
            if (primary.Right <= primary.Left || primary.Bottom <= primary.Top) return false;

            var currentPid = (uint)Environment.ProcessId;
            var found = false;
            EnumWindows((hwnd, _) =>
            {
                if (!IsWindowVisible(hwnd)) return true;
                var exStyle = GetWindowLong(hwnd, GwlExStyle);
                if ((exStyle & WsExTopmost) == 0 ||
                    !GetWindowRect(hwnd, out var rect) || !CoversPrimary(rect, primary) ||
                    !GetWindowDisplayAffinity(hwnd, out var affinity) || affinity is not (0x01 or 0x11) ||
                    DwmGetWindowAttribute(hwnd, DwmwaCloaked, out var cloaked, sizeof(int)) == 0 && cloaked != 0 ||
                    (exStyle & WsExLayered) != 0 && GetLayeredWindowAttributes(hwnd, out uint _, out var alpha, out var layeredFlags) &&
                        IsTransparentLayeredOverlay(true, alpha, layeredFlags) ||
                    GetWindowThreadProcessId(hwnd, out var pid) == 0 || pid == currentPid) return true;

                var name = new StringBuilder(256);
                if (GetClassName(hwnd, name, name.Capacity) == 0) return true;
                found = IsPrivacyCoverWindow(new(pid, true, false, true, affinity, rect, name.ToString()), primary, currentPid);
                return !found;
            }, 0);
            return found;
        }
        catch (Exception) { return false; }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct MonitorInfo
    {
        public int Size;
        public ScreenRect Monitor, Work;
        public uint Flags;
    }

    delegate bool MonitorCallback(nint monitor, nint dc, nint rect, nint data);
    delegate bool WindowCallback(nint hwnd, nint data);

    [DllImport("user32.dll")] static extern bool EnumDisplayMonitors(nint dc, nint clip, MonitorCallback callback, nint data);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool GetMonitorInfo(nint monitor, ref MonitorInfo info);
    [DllImport("user32.dll")] static extern bool EnumWindows(WindowCallback callback, nint data);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowLong(nint hwnd, int index);
    [DllImport("user32.dll")] static extern bool GetWindowRect(nint hwnd, out ScreenRect rect);
    [DllImport("user32.dll")] static extern bool GetWindowDisplayAffinity(nint hwnd, out uint affinity);
    [DllImport("user32.dll")] static extern bool GetLayeredWindowAttributes(nint hwnd, out uint colorKey, out byte alpha, out uint flags);
    [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(nint hwnd, int attribute, out int value, int size);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(nint hwnd, out uint processId);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(nint hwnd, StringBuilder name, int capacity);
}
