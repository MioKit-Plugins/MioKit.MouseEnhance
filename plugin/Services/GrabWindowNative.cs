using System.Runtime.InteropServices;
using System.Text;
using MouseEnhance.Models;

namespace MouseEnhance.Services;

/// <summary>
/// Win32 helpers for window hit-testing and move/resize.
/// Portions adapted from Microsoft PowerToys MouseEnhance (MIT).
/// Copyright (c) Microsoft Corporation.
/// </summary>
internal static class GrabWindowNative
{
    public const int MinWindowWidth = 150;
    public const int MinWindowHeight = 50;

    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpAsyncWindowPos = 0x4000;
    private const uint GaRoot = 2;
    private const int GwlStyle = -16;
    private const int WsThickFrame = 0x00040000;
    private const int SwRestore = 9;
    private const int VkLeftButton = 0x01;
    private const int VkRightButton = 0x02;
    private const int SmSwapButton = 23;
    private const int SmCxDrag = 68;
    private const int SmCyDrag = 69;
    private const int SmRemoteSession = 0x1000;
    private const uint ProcessQueryLimitedInformation = 0x1000;

    // The keyboard and mouse handlers can run on different threads. Limit each
    // to one recent process and revalidate its PID before reusing a path.
    [ThreadStatic] private static (uint Pid, long Timestamp, string Path) _lastProcess;

    public static bool IsWindow(nint handle) => handle != 0 && IsWindowNative(handle);

    public static bool TryGetWindowRect(nint handle, out WindowRect rect)
    {
        rect = default;
        if (!GetWindowRect(handle, out var native))
            return false;

        rect = new WindowRect(native.Left, native.Top, native.Right, native.Bottom);
        return true;
    }

    public static bool IsZoomed(nint handle) => IsZoomedNative(handle);

    public static void Restore(nint handle) => _ = ShowWindow(handle, SwRestore);

    public static bool HasThickFrame(nint handle)
    {
        var style = IntPtr.Size == 8
            ? GetWindowLongPtr(handle, GwlStyle).ToInt64()
            : GetWindowLong(handle, GwlStyle);
        return (style & WsThickFrame) != 0;
    }

    public static bool MoveWindow(nint handle, WindowRect rect) =>
        SetWindowPos(
            handle,
            0,
            rect.Left,
            rect.Top,
            0,
            0,
            SwpNoSize | SwpNoZOrder | SwpNoActivate | SwpAsyncWindowPos);

    public static bool MoveResizeWindow(nint handle, WindowRect rect) =>
        rect.Width > 0 && rect.Height > 0 && SetWindowPos(
            handle,
            0,
            rect.Left,
            rect.Top,
            rect.Width,
            rect.Height,
            SwpNoZOrder | SwpNoActivate | SwpAsyncWindowPos);

    public static nint ResolveTargetWindow(ScreenPoint point, bool preferRemoteForeground = true)
    {
        nint Normalize(nint candidate)
        {
            if (candidate == 0)
                return 0;

            var root = GetAncestor(candidate, GaRoot);
            if (root != 0)
                candidate = root;

            if (candidate == 0 || IsSystemClass(GetClassName(candidate)))
                return 0;

            return candidate;
        }

        if (preferRemoteForeground && GetSystemMetrics(SmRemoteSession) != 0)
        {
            var foreground = Normalize(GetForegroundWindow());
            if (foreground != 0)
                return foreground;
        }

        var hwnd = Normalize(WindowFromPoint(new NativePoint { X = point.X, Y = point.Y }));
        if (hwnd != 0)
            return hwnd;

        var fg = Normalize(GetForegroundWindow());
        if (fg != 0 && TryGetWindowRect(fg, out var fgRect) &&
            point.X >= fgRect.Left && point.X < fgRect.Right &&
            point.Y >= fgRect.Top && point.Y < fgRect.Bottom)
        {
            return fg;
        }

        return 0;
    }

    private static bool IsSystemClass(string cls)
    {
        return cls is
            "Progman" or
            "WorkerW" or
            "Shell_TrayWnd" or
            "Shell_SecondaryTrayWnd" or
            "NotifyIconOverflowWindow" or
            "TopLevelWindowForOverflowXamlIsland" or
            "tooltips_class32" or
            "#32768" or
            "MultitaskingViewFrame" or
            "XamlExplorerHostIslandWindow" or
            "Windows.UI.Composition.DesktopWindowContentBridge" or
            "Shell_InputSwitchTopLevelWindow";
    }

    public static string GetClassName(nint hwnd)
    {
        var builder = new StringBuilder(256);
        _ = GetClassNameW(hwnd, builder, builder.Capacity);
        return builder.ToString();
    }

    private static string GetProcessPath(nint hwnd, bool cache = false)
    {
        _ = GetWindowThreadProcessId(hwnd, out var processId);
        if (processId == 0)
            return string.Empty;

        var now = Environment.TickCount64;
        if (cache && processId == _lastProcess.Pid && now - _lastProcess.Timestamp < 1000)
            return _lastProcess.Path;

        var process = OpenProcess(ProcessQueryLimitedInformation, false, processId);
        if (process == 0)
            return string.Empty;

        try
        {
            var builder = new StringBuilder(1024);
            var size = (uint)builder.Capacity;
            if (!QueryFullProcessImageNameW(process, 0, builder, ref size))
                return string.Empty;

            var path = builder.ToString();
            if (cache)
                _lastProcess = (processId, now, path);
            return path;
        }
        finally
        {
            _ = CloseHandle(process);
        }
    }

    public static int DragThresholdX => Math.Max(1, GetSystemMetrics(SmCxDrag));
    public static int DragThresholdY => Math.Max(1, GetSystemMetrics(SmCyDrag));

    public static nint GetForegroundRoot()
    {
        var hwnd = GetForegroundWindow();
        if (hwnd == 0)
            return 0;

        var root = GetAncestor(hwnd, GaRoot);
        return root != 0 ? root : hwnd;
    }

    public static bool IsKeyDown(int vk) => (GetAsyncKeyState(vk) & 0x8000) != 0;

    public static int PrimaryMouseButtonVirtualKey => GetSystemMetrics(SmSwapButton) == 0 ? VkLeftButton : VkRightButton;

    public static bool TryGetCursorPosition(out int x, out int y)
    {
        x = 0;
        y = 0;
        if (!GetCursorPos(out var point))
            return false;

        x = point.X;
        y = point.Y;
        return true;
    }

    public static string GetProcessFileName(nint hwnd)
    {
        var path = GetProcessPath(hwnd);
        return string.IsNullOrWhiteSpace(path)
            ? string.Empty
            : Path.GetFileName(path);
    }

    public static bool IsExcludedTarget(nint hwnd, IReadOnlyList<string> apps)
    {
        var cls = GetClassName(hwnd);
        if (IsSystemClass(cls))
            return true;

        var shellClass = cls is "Windows.UI.Core.CoreWindow" or "ControlCenterWindow" or "WindowsDashboard";
        if (!shellClass && apps.Count == 0)
            return false;

        var path = GetProcessPath(hwnd, cache: true);
        if (shellClass && IsShellExperience(cls, path))
            return true;
        return MatchesExcludedApps(hwnd, apps, path);
    }

    private static bool IsShellExperience(string cls, string path) => cls switch
    {
        "Windows.UI.Core.CoreWindow" => path.EndsWith("StartMenuExperienceHost.exe", StringComparison.OrdinalIgnoreCase) ||
            path.EndsWith("ShellExperienceHost.exe", StringComparison.OrdinalIgnoreCase) ||
            path.EndsWith("SearchHost.exe", StringComparison.OrdinalIgnoreCase),
        "ControlCenterWindow" => path.EndsWith("ShellHost.exe", StringComparison.OrdinalIgnoreCase),
        "WindowsDashboard" => path.EndsWith("Widgets.exe", StringComparison.OrdinalIgnoreCase) ||
            path.EndsWith("WidgetBoard.exe", StringComparison.OrdinalIgnoreCase),
        _ => false
    };

    public static bool MatchesExcludedApps(nint hwnd, IReadOnlyList<string> apps, string? path = null)
    {
        if (hwnd == 0 || apps.Count == 0)
            return false;

        if (MatchesAny(path ?? GetProcessPath(hwnd, cache: true), apps))
            return true;

        // GetWindowTextW synchronously sends WM_GETTEXT to same-process windows.
        // Read the cached caption directly so the input thread never waits for the UI.
        var caption = new StringBuilder(512);
        try
        {
            return InternalGetWindowText(hwnd, caption, caption.Capacity) > 0 &&
                   MatchesAny(caption.ToString(), apps);
        }
        catch (EntryPointNotFoundException)
        {
            // If Windows cannot provide a nonblocking caption, preserve the user's exclusions.
            return true;
        }
    }

    private static bool MatchesAny(string value, IReadOnlyList<string> apps)
    {
        for (var index = 0; index < apps.Count; index++)
        {
            if (value.Contains(apps[index], StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll", EntryPoint = "IsWindow")]
    private static extern bool IsWindowNative(nint hWnd);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(nint hWnd, out NativeRect lpRect);

    [DllImport("user32.dll", EntryPoint = "IsZoomed")]
    private static extern bool IsZoomedNative(nint hWnd);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(nint hWnd, int nCmdShow);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(
        nint hWnd,
        nint hWndInsertAfter,
        int x,
        int y,
        int cx,
        int cy,
        uint uFlags);

    [DllImport("user32.dll")]
    private static extern nint WindowFromPoint(NativePoint point);

    [DllImport("user32.dll")]
    private static extern nint GetAncestor(nint hWnd, uint gaFlags);

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out NativePoint lpPoint);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassNameW(nint hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int InternalGetWindowText(nint hWnd, StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll", EntryPoint = "GetWindowLong")]
    private static extern int GetWindowLong(nint hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtr")]
    private static extern nint GetWindowLongPtr(nint hWnd, int nIndex);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint OpenProcess(uint dwDesiredAccess, bool bInheritHandle, uint dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(nint hObject);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool QueryFullProcessImageNameW(
        nint hProcess,
        uint dwFlags,
        StringBuilder lpExeName,
        ref uint lpdwSize);
}
