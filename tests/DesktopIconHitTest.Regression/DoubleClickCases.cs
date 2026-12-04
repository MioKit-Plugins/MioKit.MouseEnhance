using MouseEnhance.Models;
using MouseEnhance.Services.Features;

internal static class DoubleClickCases
{
    public static void Run()
    {
        // Width and height are the full system double-click rectangle, in pixels.
        Check(4, 6, 3, 0, false);
        Check(4, 6, -3, 0, false);
        Check(4, 6, 0, 4, false);
        Check(4, 6, 0, -4, false);
        Check(4, 6, -2, -3, true);
        Check(4, 6, 1, 2, true);
        Check(4, 6, 2, 0, false);
        Check(4, 6, 0, 3, false);
        Check(5, 3, 2, 1, true);
        Check(1, 1, 0, 0, true);
        Check(1, 1, 1, 0, false);
        Console.WriteLine("PASS: 11 synthetic double-click rectangle cases.");
    }

    private static void Check(int width, int height, int dx, int dy, bool expected)
    {
        var tracker = new DoubleClickTracker();
        var first = new ScreenPoint(-100, 100);
        var second = new ScreenPoint(first.X + dx, first.Y + dy);
        if (tracker.TryRegisterLeftDown(first, 1000, 500, width, height))
            throw new InvalidOperationException("First click cannot complete a pair.");
        var actual = tracker.TryRegisterLeftDown(second, 1050, 500, width, height);
        if (actual != expected)
            throw new InvalidOperationException($"Rectangle {width}x{height}, offset ({dx},{dy}): expected {expected}, got {actual}.");
    }
}
