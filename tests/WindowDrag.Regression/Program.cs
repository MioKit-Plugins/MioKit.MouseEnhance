using System.Reflection;
using MioKit.Sdk;
using MouseEnhance;
using MouseEnhance.Models;
using MouseEnhance.Services;
using Serilog;
using Forms = System.Windows.Forms;
using KeySet = MioKit.Sdk.Keys;

internal static class Program
{
    private const InputEventHandleResult Pass = InputEventHandleResult.None;
    private const InputEventHandleResult Consumed =
        InputEventHandleResult.Handled | InputEventHandleResult.SuppressEvent;
    private static readonly KeySet NoKeys = new(Array.Empty<KeyCode>());
    private static readonly KeyboardEventArgs Alt = new(NoKeys, KeyCode.LMenu, false);

    [STAThread]
    private static int Main()
    {
        Forms.Application.SetHighDpiMode(Forms.HighDpiMode.PerMonitorV2);
        // Use the SDK's store factory in this process only. No MioKit instance or settings database is loaded.
        var storeFactory = typeof(MioObject).Assembly.GetType("MioKit.Sdk.StoreFactory", throwOnError: true)!
            .GetProperty("StoreFactoryFunc", BindingFlags.NonPublic | BindingFlags.Static)!;
        var original = storeFactory.GetValue(null);
        var createStore = typeof(Program).GetMethod(nameof(CreateTestStore), BindingFlags.NonPublic | BindingFlags.Static)!;
        storeFactory.SetValue(null, Delegate.CreateDelegate(storeFactory.PropertyType, createStore));
        try
        {
            var results = new[]
            {
                Run("release modifier during active move", ReleaseModifier),
                Run("disable during active resize, release while disabled", f => DisableDuringDrag(f, false)),
                Run("disable during active resize, re-enable before release", f => DisableDuringDrag(f, true)),
                Run("disable while drag is pending", DisablePending),
                Run("disable with a passed-through modifier", DisableWithPassedModifier),
                Run("fresh click clears a missing old release while disabled", FreshClickAfterMissingRelease)
            };
            return results.All(passed => passed) ? 0 : 1;
        }
        finally
        {
            storeFactory.SetValue(null, original);
        }
    }

    private static void ReleaseModifier(Fixture f)
    {
        var (start, moved) = f.StartActiveDrag(MouseKey.Left);
        Expect(Consumed, f.Service.HandleKeyUp(Alt), "absorbed modifier up");
        f.ExpectStopped(start, moved);
        Expect(Pass, f.Service.HandleUp(Mouse(MouseKey.Right, start)), "unrelated right up");
        Expect(Consumed, f.Service.HandleUp(Mouse(MouseKey.Left, start)), "up for the suppressed left down");
        Expect(Pass, f.Service.HandleUp(Mouse(MouseKey.Left, start)), "left up claimed only once");
        f.OrdinaryClick(MouseKey.Left, start);
    }

    private static void DisableDuringDrag(Fixture f, bool reenableBeforeRelease)
    {
        var (start, resized) = f.StartActiveDrag(MouseKey.Right);
        f.Toggle(false);
        f.ExpectStopped(start, resized);
        Expect(Consumed, f.Service.HandleKeyDown(Alt), "repeat of the absorbed modifier while disabled");
        if (reenableBeforeRelease)
            f.Toggle(true);

        Expect(Pass, f.Service.HandleUp(Mouse(MouseKey.Left, start)), "unrelated left up");
        Expect(Pass, f.Service.HandleUp(Mouse(MouseKey.Right, start, ModifierKeyInjector.ReplayTag)),
            "tagged mouse up cannot consume the outstanding physical release");
        if (reenableBeforeRelease)
            Expect(Consumed, f.Service.HandleKeyUp(Alt), "up for the absorbed modifier down");
        Expect(Consumed, f.Service.HandleUp(Mouse(MouseKey.Right, start)), "up for the suppressed right down");
        if (!reenableBeforeRelease)
            Expect(Consumed, f.Service.HandleKeyUp(Alt), "up for the absorbed modifier down");
        Expect(Pass, f.Service.HandleKeyUp(Alt), "modifier up claimed only once");
        f.OrdinaryClick(MouseKey.Right, start);
        if (!reenableBeforeRelease)
            f.Toggle(true);

        var (next, _) = f.StartActiveDrag(MouseKey.Left);
        Expect(Consumed, f.Service.HandleUp(Mouse(MouseKey.Left, next)), "normal active drag completes after re-enable");
        Expect(Consumed, f.Service.HandleKeyUp(Alt), "modifier up after normal drag");
        f.OrdinaryClick(MouseKey.Left, next);
    }

    private static void DisablePending(Fixture f)
    {
        var initial = f.Bounds;
        var start = new ScreenPoint(initial.Left + 80, initial.Top + 80);
        Expect(Consumed, f.Service.HandleKeyDown(Alt), "modifier down");
        Expect(Consumed, f.Service.HandleDown(Mouse(MouseKey.Left, start)), "button down arms the pending drag");
        f.Toggle(false);
        f.ExpectStopped(start, initial);
        Expect(Consumed, f.Service.HandleUp(Mouse(MouseKey.Left, start)), "pending button up");
        Expect(Consumed, f.Service.HandleKeyUp(Alt), "pending absorbed modifier up");
        f.OrdinaryClick(MouseKey.Left, start);
    }

    private static void DisableWithPassedModifier(Fixture f)
    {
        f.AllowAltPassthrough();
        var (start, moved) = f.StartActiveDrag(MouseKey.Left, modifierDown: Pass);
        f.Toggle(false);
        f.ExpectStopped(start, moved);
        Expect(Pass, f.Service.HandleKeyUp(Alt), "release a modifier whose down passed through");
        Expect(Consumed, f.Service.HandleUp(Mouse(MouseKey.Left, start)), "up for the suppressed left down");
        f.OrdinaryClick(MouseKey.Left, start);
    }

    private static void FreshClickAfterMissingRelease(Fixture f)
    {
        var (start, _) = f.StartActiveDrag(MouseKey.Left);
        f.Toggle(false);
        Expect(Consumed, f.Service.HandleKeyUp(Alt), "absorbed modifier up");
        // The old mouse up was missed. A fresh down must clear it, even while disabled.
        f.OrdinaryClick(MouseKey.Left, start);
    }

    private static bool Run(string name, Action<Fixture> test)
    {
        try
        {
            using var fixture = new Fixture();
            test(fixture);
            Console.WriteLine($"PASS: {name}");
            return true;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"FAIL: {name}: {error}");
            return false;
        }
    }

    // Call the production handlers with physical-shaped samples, without posting them to Windows.
    private static MioKit.Sdk.MouseEventArgs Mouse(MouseKey key, ScreenPoint p, nuint extraInfo = 0) =>
        new(p.X, p.Y, 0, false, NoKeys, key, false, extraInfo);

    private static void Expect<T>(T expected, T actual, string step)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new InvalidOperationException($"{step}: expected {expected}, got {actual}.");
    }

    private sealed class Fixture : IDisposable
    {
        // Create a real owned HWND without showing or activating it. Hit-testing is restricted to this HWND.
        private readonly Forms.Form _window = new()
        {
            ShowInTaskbar = false,
            StartPosition = Forms.FormStartPosition.Manual,
            Location = new(-10000, -10000),
            Size = new(480, 340)
        };
        private readonly WindowDragCore _core;
        private readonly MouseEnhanceSettingsJsService _settings;

        public Fixture()
        {
            var hwnd = _window.Handle;
            var plugin = new MouseEnhancePlugin();
            var hook = new InertHook();
            _core = new WindowDragCore(new NoReplay(), _ => hwnd, _ => false);
            Service = new MouseEnhanceService(plugin, _core, hook, hook,
                new FindMouseController(new FindMouseSpotlight(), Log.Logger), new CursorWrapController(), Log.Logger);
            // Save/Load do not use the app picker or its owner window.
            _settings = new MouseEnhanceSettingsJsService(plugin, Service, null!, null!);
            Service.ReloadSettingsFromPlugin();
        }

        public MouseEnhanceService Service { get; }

        public WindowRect Bounds => GrabWindowNative.TryGetWindowRect(_window.Handle, out var rect)
            ? rect : throw new InvalidOperationException("Fixture window bounds unavailable.");

        public (ScreenPoint Start, WindowRect Moved) StartActiveDrag(MouseKey button,
            InputEventHandleResult modifierDown = Consumed)
        {
            var initial = Bounds;
            var start = button == MouseKey.Right
                ? new ScreenPoint(initial.Right - 2, initial.Bottom - 2)
                : new ScreenPoint(initial.Left + 80, initial.Top + 80);
            var offset = Math.Max(40, Math.Max(GrabWindowNative.DragThresholdX, GrabWindowNative.DragThresholdY) + 1);
            Expect(modifierDown, Service.HandleKeyDown(Alt), "modifier down");
            Expect(Consumed, Service.HandleDown(Mouse(button, start)), "drag button down");
            Expect(InputEventHandleResult.Handled,
                Service.HandleMove(Mouse(default, new ScreenPoint(start.X + offset, start.Y + offset))),
                "threshold-crossing move");
            var moved = Bounds;
            Expect(true, _core.IsInteracting, "drag is active");
            if (button == MouseKey.Right)
                Expect(true, moved.Width > initial.Width && moved.Height > initial.Height, "fixture actually resized");
            else
                Expect(initial with
                {
                    Left = initial.Left + offset, Top = initial.Top + offset,
                    Right = initial.Right + offset, Bottom = initial.Bottom + offset
                }, moved, "fixture actually moved");
            return (start, moved);
        }

        public void Toggle(bool enabled) =>
            Expect(enabled, _settings.Save("windowDragEnabled", enabled ? "true" : "false").WindowDragEnabled,
                "settings toggle snapshot");

        public void AllowAltPassthrough() =>
            Expect(false, _settings.Save("preventAltWindowMenu", "false").PreventAltWindowMenu, "Alt setting snapshot");

        public void ExpectStopped(ScreenPoint start, WindowRect expectedBounds)
        {
            Expect(false, _core.IsInteracting, "interaction cleared");
            Expect((byte)0, _core.AbsorbedModifier, "modifier session cleared");
            Expect(Pass, Service.HandleMove(Mouse(default, new ScreenPoint(start.X + 160, start.Y + 160))),
                "move after interruption");
            Expect(expectedBounds, Bounds, "interrupted window stays at its last position and size");
        }

        public void OrdinaryClick(MouseKey button, ScreenPoint p)
        {
            Expect(Pass, Service.HandleDown(Mouse(button, p)), "ordinary button down");
            Expect(Pass, Service.HandleUp(Mouse(button, p)), "ordinary button up");
        }

        public void Dispose() => _window.Dispose();
    }

    private sealed class NoReplay : IModifierKeyInjector
    {
        public bool TryReplayModifier(CapturedKey key, ModifierReplay replay) => throw Unexpected();
        public bool TryReplayClick(MouseButtonKind button, bool down) => throw Unexpected();
        public bool TryReplayModifierThenClick(CapturedKey key, MouseButtonKind button) => throw Unexpected();
        private static InvalidOperationException Unexpected() => new("Unexpected replay during drag interruption.");
    }

    private sealed class InertHook : IMouseHook, IKeyboardHook
    {
        public bool IsRunning => false;
        public Task StartAsync(CancellationToken cancellationToken) => throw Unexpected();
        public Task StopAsync(CancellationToken cancellationToken) => throw Unexpected();
        public void RegisterHandler(IMouseInputHandler handler) => throw Unexpected();
        public void UnregisterHandler(IMouseInputHandler handler) => throw Unexpected();
        public void RegisterHandler(IKeyboardInputHandler handler) => throw Unexpected();
        public void UnregisterHandler(IKeyboardInputHandler handler) => throw Unexpected();
        private static InvalidOperationException Unexpected() => new("The regression must not start or register hooks.");
    }

    private static DesignMioStore CreateTestStore(MioObject owner) => new(owner);
}
