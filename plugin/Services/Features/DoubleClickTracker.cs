using System.Runtime.InteropServices;
using MouseEnhance.Models;

namespace MouseEnhance.Services.Features;

/// <summary>Detects left-button double clicks for low-level mouse hooks.</summary>
internal sealed class DoubleClickTracker
{
    private ScreenPoint _lastPoint;
    private long _lastTick;
    private bool _hasLast;

    public bool TryRegisterLeftDown(ScreenPoint point)
    {
        var now = Environment.TickCount64;
        var timeLimit = GetDoubleClickTime();
        GetDoubleClickSize(out var width, out var height);

        return TryRegisterLeftDown(point, now, timeLimit, width, height);
    }

    internal bool TryRegisterLeftDown(ScreenPoint point, long now, uint timeLimit, int width, int height)
    {
        if (_hasLast &&
            now - _lastTick <= timeLimit &&
            ContainsCoordinate(point.X, _lastPoint.X, width) &&
            ContainsCoordinate(point.Y, _lastPoint.Y, height))
        {
            _hasLast = false;
            _lastTick = 0;
            return true;
        }

        _hasLast = true;
        _lastPoint = point;
        _lastTick = now;
        return false;
    }

    // System metrics specify the full rectangle. Left/top are inclusive, right/bottom exclusive.
    private static bool ContainsCoordinate(int coordinate, int center, int size)
    {
        long start = (long)center - size / 2;
        return coordinate >= start && coordinate < start + size;
    }

    public void Reset()
    {
        _hasLast = false;
        _lastTick = 0;
    }

    private static void GetDoubleClickSize(out int width, out int height)
    {
        width = Math.Max(1, GetSystemMetrics(36)); // SM_CXDOUBLECLK
        height = Math.Max(1, GetSystemMetrics(37)); // SM_CYDOUBLECLK
    }

    [DllImport("user32.dll")]
    private static extern uint GetDoubleClickTime();

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);
}
