using System.Reflection;
using MioKit.Sdk;
using MouseEnhance;
using MouseEnhance.Models;
using MouseEnhance.Services;
using MouseEnhance.Services.Features;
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
    private static readonly KeyboardEventArgs Win = new(NoKeys, KeyCode.LWin, false);
    private static readonly KeyboardEventArgs RightAlt = new(NoKeys, KeyCode.RMenu, false);
    private static readonly KeyboardEventArgs RightWin = new(NoKeys, KeyCode.RWin, false);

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
                Run("Alt tap then volume pairs physical release", f => PairTapAndWheel(f, wheelFirst: false)),
                Run("Alt volume then tap pairs physical release", f => PairTapAndWheel(f, wheelFirst: true)),
                Run("Win tap then volume pairs physical release", f => PairTapAndWheel(f, wheelFirst: false, win: true)),
                Run("Win volume then tap pairs physical release", f => PairTapAndWheel(f, wheelFirst: true, win: true)),
                Run("partial passthrough preserves native releases", PartialPassthrough),
                Run("other key during pending drag cannot outlive Alt", ReleaseAfterAnotherKey),
                Run("right-button resize uses the final release position", FinalResizePosition),
                Run("two Ctrl + wheel gestures do not request a spotlight", CtrlWheelDoesNotFindMouse),
                Run("own replay does not count as a second click", IgnoreOwnReplayInDoubleClick),
                Run("failed replay never leaks an unmodified click or modifier up", FailedReplay),
                Run("exclusions use cached window text without WM_GETTEXT", NonblockingTitle),
                Run("external changes update open settings and stop after disposal", SettingsNotification),
                Run("release modifier during active move", ReleaseModifier),
                Run("disable during active resize, release while disabled", f => DisableDuringDrag(f, false)),
                Run("disable during active resize, re-enable before release", f => DisableDuringDrag(f, true)),
                Run("disable while drag is pending", DisablePending),
                Run("disable with a passed-through modifier", DisableWithPassedModifier),
                Run("fresh click clears a missing old release while disabled", FreshClickAfterMissingRelease),
                Run("release modifier with two intercepted buttons", f => InterruptOverlap(f, disable: false)),
                Run("disable with two intercepted buttons", f => InterruptOverlap(f, disable: true)),
                Run("resize disabled: ordinary right click", f => RightResizeDisabled(f, duringMove: false)),
                Run("resize disabled: ordinary right click during a move", f => RightResizeDisabled(f, duringMove: true)),
                Run("pending Alt-to-Win change preserves tap replay and release", PendingSwitchTap),
                Run("new modifier cannot take over a pending gesture or activate on repeat", PendingSwitchWithOverlap),
                Run("active Win-to-Alt change finishes old move but does not re-arm it", ActiveSwitch),
                Run("idle old Alt with no drag keeps ordinary click after switch", IdleSwitch),
                Run("active switch pairs passed-through Alt", f => SwitchAfterAltWasForwarded(f, replay: false)),
                Run("active switch pairs replayed Alt", f => SwitchAfterAltWasForwarded(f, replay: true)),
                Run("switch and disable/re-enable require a fresh modifier down", SwitchThroughDisable),
                Run("switch and disable do not swallow already replayed Alt up", DisableAfterPendingReplay),
                Run("both Alt sides stay forwarded when Alt menu suppression is off",
                    f => SameFamilyOverlap(f, Alt, RightAlt, ownerFirst: false, absorb: false)),
                Run("disable pending drag keeps both intercepted Win releases paired", DisableWithBothSides),
                Run("already forwarded left Win remains forwarded during a right Win drag", ForwardedSide),
                Run("synthetic Ctrl + right Alt does not arm a drag", CtrlWithRightAlt)
            };
            return results.Concat(OverlapCases()).Concat(ModifierOverlapCases()).ToArray().All(passed => passed) ? 0 : 1;
        }
        finally
        {
            storeFactory.SetValue(null, original);
        }
    }

    private static void PairTapAndWheel(Fixture f, bool wheelFirst, bool win = false)
    {
        if (win)
            f.SwitchModifier("win");
        var modifier = win ? Win : Alt;
        f.Replay.AllowPendingLeftClick = true;
        var p = f.PointFor(MouseKey.Left);
        void Scroll()
        {
            var wheel = new MioKit.Sdk.MouseEventArgs(p.X, p.Y, 120, false, NoKeys, MouseKey.Wheel, false, 0);
            Expect(Consumed, f.Service.HandleWheel(wheel), "wheel volume");
        }

        Expect(Consumed, f.Service.HandleKeyDown(modifier), "modifier down");
        if (wheelFirst)
            Scroll();
        Expect(Consumed, f.Service.HandleDown(Mouse(MouseKey.Left, p)), "click down");
        Expect(Consumed, f.Service.HandleUp(Mouse(MouseKey.Left, p)), "click up");
        if (!wheelFirst)
            Scroll();
        Expect((win ? "Win" : "Alt") + " down, Left down, Left up",
            string.Join(", ", f.Replay.PendingEvents), "modified click");
        Expect(Pass, f.Service.HandleKeyUp(modifier), "physical release pairs with the replayed modifier");
    }

    private static void PartialPassthrough(Fixture f)
    {
        f.DisableRightResize();
        f.Replay.AllowRightPassthrough = true;
        f.Replay.PassthroughResult = PassthroughReplay.ModifierOnly;
        Expect(Consumed, f.Service.HandleKeyDown(Alt), "modifier down");
        f.OrdinaryClick(MouseKey.Right, f.PointFor(MouseKey.Right));
        Expect(1, f.Replay.RightPassthroughCount, "partial replay");
        Expect(Pass, f.Service.HandleKeyUp(Alt), "original modifier up");
    }

    private static void ReleaseAfterAnotherKey(Fixture f)
    {
        f.Replay.AllowPendingLeftClick = true;
        var point = f.StartPendingDrag(MouseKey.Left);
        var initial = f.Bounds;
        var other = new KeyboardEventArgs(NoKeys, (KeyCode)0x41, false);
        f.Service.HandleKeyDown(other);
        f.Service.HandleKeyUp(other);
        Expect(Pass, f.Service.HandleKeyUp(Alt), "Alt up pairs with its replay");
        f.Service.HandleMove(Mouse(default, new ScreenPoint(point.X + 100, point.Y + 100)));
        Expect(initial, f.Bounds, "no movement after releasing the drag modifier");
        Expect(false, f.IsInteracting, "pending drag cancelled");
        Expect(Consumed, f.Service.HandleUp(Mouse(MouseKey.Left, point)), "original left up stays paired");
        f.OrdinaryClick(MouseKey.Left, point);
    }

    private static void FinalResizePosition(Fixture f)
    {
        var start = f.StartPendingDrag(MouseKey.Right);
        var (last, resized) = f.AdvanceDrag(MouseKey.Right, start);
        var end = new ScreenPoint(last.X + 23, last.Y + 13);
        Expect(Consumed, f.Service.HandleUp(Mouse(MouseKey.Right, end)), "release resize");
        Expect(resized with { Right = resized.Right + 23, Bottom = resized.Bottom + 13 }, f.Bounds,
            "resize must use the release position even if there was no intermediate update");
    }

    private static void CtrlWheelDoesNotFindMouse(Fixture f)
    {
        f.Settings.Save("volumeScrollEnabled", "false");
        var controller = f.FindMouse;
        controller.Start(new FindMouseSettings { Enabled = true, DoubleCtrlEnabled = true });
        ReadField<FindMouseGestures>(controller, "_gestures")
            .ResetHeldInputs(static _ => false);
        var ctrl = new KeyboardEventArgs(NoKeys, (KeyCode)0xA2, false);
        var wheel = new MioKit.Sdk.MouseEventArgs(1, 1, 120, false, NoKeys, MouseKey.Wheel, false, 0);
        for (var i = 0; i < 2; i++)
        {
            f.Service.HandleKeyDown(ctrl);
            f.Service.HandleWheel(wheel);
            f.Service.HandleKeyUp(ctrl);
        }
        Expect(false, ReadField<bool>(controller, "_showRequested"), "Ctrl + wheel is not a Ctrl tap");
    }

    private static void IgnoreOwnReplayInDoubleClick(Fixture f)
    {
        var tracker = ReadField<DoubleClickTracker>(f.Service, "_doubleClick");
        f.OrdinaryClick(MouseKey.Left, f.PointFor(MouseKey.Left));
        Expect(false, ReadField<bool>(tracker, "_hasLast"), "disabled gestures ignore clicks");
        f.Settings.Save("taskbarShowDesktopEnabled", "true");
        f.Replay.AllowPendingLeftClick = true;
        var p = f.StartPendingDrag(MouseKey.Left);
        f.Service.HandleUp(Mouse(MouseKey.Left, p));
        Expect(true, ReadField<bool>(tracker, "_hasLast"), "first physical click tracked");
        var replay = new MioKit.Sdk.MouseEventArgs(p.X, p.Y, 0, false, NoKeys, MouseKey.Left, true,
            ModifierKeyInjector.ReplayTag);
        f.Service.HandleDown(replay);
        Expect(true, ReadField<bool>(tracker, "_hasLast"), "a replay cannot be another physical click");
    }

    private static void FailedReplay(Fixture f)
    {
        f.Replay.RejectModifier = true;
        var point = f.StartPendingDrag(MouseKey.Left);
        Expect(Consumed, f.Service.HandleUp(Mouse(MouseKey.Left, point)), "pending release");
        Expect(Consumed, f.Service.HandleKeyUp(Alt), "modifier was never forwarded");
        Expect(0, f.Replay.PendingEvents.Count, "no unmodified click after modifier failure");
    }

    private sealed class CaptionProbe : Forms.Form
    {
        public int ReadCount { get; private set; }

        protected override void WndProc(ref Forms.Message message)
        {
            if (message.Msg == 0x000D) // WM_GETTEXT
                ReadCount++;
            base.WndProc(ref message);
        }
    }

    private static void NonblockingTitle(Fixture f)
    {
        using var window = new CaptionProbe { ShowInTaskbar = false, Text = "Review caption 753" };
        var hwnd = window.Handle;
        var reads = window.ReadCount;
        Expect(true, GrabWindowNative.IsExcludedTarget(hwnd, ["CAPTION 753"]), "case-insensitive title");
        Expect(false, GrabWindowNative.IsExcludedTarget(hwnd, ["different title 321"]), "unmatched title");
        Expect(true, GrabWindowNative.IsExcludedTarget(hwnd, [Path.GetFileName(Environment.ProcessPath!)]), "path");
        Expect(reads, window.ReadCount, "no synchronous WM_GETTEXT dispatch");
    }

    private static void SettingsNotification(Fixture f)
    {
        var changes = new List<bool>();
        var dispatcher = Avalonia.Threading.Dispatcher.UIThread;
        f.Settings.WindowDragEnabledChanged += (_, value) => changes.Add(value);
        Task.Run(() => f.Service.DisableWindowDrag()).GetAwaiter().GetResult();
        dispatcher.RunJobs();
        Expect("False", string.Join(",", changes), "hotkey disabled drag");
        f.Service.EnableWindowDrag();
        dispatcher.RunJobs();
        Expect("False,True", string.Join(",", changes), "search enabled drag");
        f.Service.DisableWindowDrag();
        ((IDisposable)f.Settings).Dispose();
        f.Service.EnableWindowDrag();
        dispatcher.RunJobs();
        Expect(2, changes.Count, "closed window drops queued and subsequent events");
    }

    private static T ReadField<T>(object obj, string field) =>
        (T)obj.GetType().GetField(field, BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(obj)!;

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

    private static IEnumerable<bool> OverlapCases()
    {
        foreach (var first in new[] { MouseKey.Left, MouseKey.Right })
        foreach (var duringActive in new[] { false, true })
        foreach (var releaseFirstDownFirst in new[] { false, true })
        {
            var second = Opposite(first);
            var phase = duringActive ? "active" : "pending";
            var firstUp = releaseFirstDownFirst ? first : second;
            yield return Run($"{phase} overlap: {first} then {second} down, {firstUp} up first",
                f => Overlap(f, first, duringActive, firstUp));
        }
    }

    private static void Overlap(Fixture f, MouseKey first, bool duringActive, MouseKey firstUp)
    {
        var second = Opposite(first);
        var start = duringActive ? f.StartActiveDrag(first).Start : f.StartPendingDrag(first);
        var secondDown = duringActive ? f.PointFor(second) : start;
        var beforeSecond = f.Bounds;
        // A pending gesture keeps its owner. An eligible press during an active gesture switches the action.
        Expect(duringActive ? Consumed : Pass, f.Service.HandleDown(Mouse(second, secondDown)), "second down");
        Expect(beforeSecond, f.Bounds, "second down does not itself move or resize the window");

        var owner = duringActive ? second : first;
        var (lastPoint, moved) = f.AdvanceDrag(owner, duringActive ? secondDown : start);

        void Release(MouseKey button)
        {
            // An old or ordinary release must not apply geometry or finalize the current action.
            var upAt = button == owner ? lastPoint : new ScreenPoint(lastPoint.X + 123, lastPoint.Y + 123);
            var result = button == first || duringActive ? Consumed : Pass;
            Expect(result, f.Service.HandleUp(Mouse(button, upAt)), $"{button} up matches its own down");
            Expect(moved, f.Bounds, $"{button} up introduces no other action");
        }

        Release(firstUp);
        Expect(firstUp != owner, f.IsInteracting, "only the current owner can end the gesture");
        Release(Opposite(firstUp));
        Expect(false, f.IsInteracting, "both buttons released");
        Expect(Pass, f.Service.HandleUp(Mouse(first, lastPoint)), "first up cannot be claimed twice");
        Expect(Pass, f.Service.HandleUp(Mouse(second, lastPoint)), "second up cannot be claimed twice");
        Expect(Consumed, f.Service.HandleKeyUp(Alt), "absorbed modifier up");
        f.ExpectStopped(lastPoint, moved);
        f.OrdinaryClick(first, lastPoint);
        f.OrdinaryClick(second, lastPoint);
    }

    private static void InterruptOverlap(Fixture f, bool disable)
    {
        var first = disable ? MouseKey.Right : MouseKey.Left;
        var second = Opposite(first);
        f.StartActiveDrag(first);
        var secondDown = f.PointFor(second);
        Expect(Consumed, f.Service.HandleDown(Mouse(second, secondDown)), "second down switches the action");
        var (lastPoint, moved) = f.AdvanceDrag(second, secondDown);

        if (disable)
        {
            f.Toggle(false);
            Expect(Consumed, f.Service.HandleKeyUp(Alt), "absorbed modifier up while disabled");
        }
        else
        {
            Expect(Consumed, f.Service.HandleKeyUp(Alt), "absorbed modifier up interrupts the gesture");
        }

        f.ExpectStopped(lastPoint, moved);
        var firstUp = disable ? second : first;
        foreach (var button in new[] { firstUp, Opposite(firstUp) })
        {
            Expect(Consumed, f.Service.HandleUp(Mouse(button, lastPoint)), $"{button} up after interruption");
            Expect(Pass, f.Service.HandleUp(Mouse(button, lastPoint)), $"{button} up claimed only once");
            f.OrdinaryClick(button, lastPoint);
        }
    }

    private static void RightResizeDisabled(Fixture f, bool duringMove)
    {
        f.DisableRightResize();
        f.Replay.AllowRightPassthrough = true;
        var initial = f.Bounds;
        var leftDown = duringMove ? f.StartActiveDrag(MouseKey.Left).Start : default;
        if (!duringMove)
            Expect(Consumed, f.Service.HandleKeyDown(Alt), "modifier down");

        var rightDown = f.PointFor(MouseKey.Right);
        var beforeRight = f.Bounds;
        Expect(Consumed, f.Service.HandleDown(Mouse(MouseKey.Right, rightDown)), "physical right down replaced by replay");
        Expect(1, f.Replay.RightPassthroughCount, "exactly one modifier + ordinary right down replay");
        Expect(Pass, f.Service.HandleDown(Mouse(MouseKey.Right, rightDown, ModifierKeyInjector.ReplayTag)),
            "tagged right down passes without starting another action");
        Expect(beforeRight, f.Bounds, "right down does not resize");
        Expect(Pass, f.Service.HandleUp(Mouse(MouseKey.Right, rightDown)), "physical right up pairs with replayed down");
        Expect(duringMove, f.IsInteracting, "ordinary right click cannot start or finish a drag");

        var lastPoint = rightDown;
        if (duringMove)
        {
            // The existing left drag remains in charge, with its original anchor and size.
            lastPoint = new(leftDown.X + 160, leftDown.Y + 160);
            Expect(InputEventHandleResult.Handled, f.Service.HandleMove(Mouse(default, lastPoint)), "left drag continues");
            Expect(MovedBy(initial, 160), f.Bounds, "only the original left move continues");
            Expect(Consumed, f.Service.HandleUp(Mouse(MouseKey.Left, lastPoint)), "left owner up");
            Expect(MovedBy(initial, 160), f.Bounds, "left up does not resize or move again");
        }
        else
        {
            Expect(beforeRight, f.Bounds, "ordinary right click leaves the window unchanged");
        }

        Expect(Pass, f.Service.HandleKeyUp(Alt), "modifier up pairs with replayed down");
        f.ExpectStopped(lastPoint, f.Bounds);
        f.OrdinaryClick(MouseKey.Right, lastPoint);
        Expect(1, f.Replay.RightPassthroughCount, "no extra replay");
    }

    private static void PendingSwitchTap(Fixture f)
    {
        f.Replay.AllowPendingLeftClick = true;
        var initial = f.Bounds;
        var start = f.StartPendingDrag(MouseKey.Left);
        f.SwitchModifier("win");
        Expect(true, f.IsInteracting, "saving the next trigger leaves the old press pending");
        Expect(Pass, f.Service.HandleKeyUp(Alt), "old Alt up follows its replayed down");
        Expect("Alt down, Left down, Left up", string.Join(", ", f.Replay.PendingEvents),
            "only the original pending click is replayed");
        Expect(Consumed, f.Service.HandleUp(Mouse(MouseKey.Left, start)), "old left up is claimed");
        Expect(Pass, f.Service.HandleUp(Mouse(MouseKey.Left, start)), "old left up is claimed once");
        f.ExpectStopped(start, initial);
        VerifyFreshTrigger(f, Alt, Win);
    }

    private static void PendingSwitchWithOverlap(Fixture f)
    {
        var start = f.StartPendingDrag(MouseKey.Left);
        f.SwitchModifier("win");
        Expect(Pass, f.Service.HandleKeyDown(Win), "new Win down cannot replace the pending Alt gesture");
        var (point, moved) = f.AdvanceDrag(MouseKey.Left, start);
        Expect(Consumed, f.Service.HandleKeyUp(Alt), "old absorbed Alt up interrupts its own drag");
        Expect(Consumed, f.Service.HandleUp(Mouse(MouseKey.Left, point)), "old drag button up");
        f.ExpectStopped(point, moved);

        Expect(Pass, f.Service.HandleKeyDown(Win), "repeat of the already forwarded Win down");
        f.OrdinaryClick(MouseKey.Left, point);
        Expect(Pass, f.Service.HandleKeyUp(Win), "Win up pairs with its forwarded down");
        VerifyFreshTrigger(f, Alt, Win);
    }

    private static void ActiveSwitch(Fixture f)
    {
        f.SwitchModifier("win");
        var initial = f.Bounds;
        var (start, moved) = f.StartActiveDrag(MouseKey.Left, key: Win);
        f.SwitchModifier("alt");
        Expect(true, f.IsInteracting, "active Win move survives saving Alt");
        Expect(moved, f.Bounds, "saving does not move the window");
        var last = new ScreenPoint(start.X + 160, start.Y + 160);
        Expect(Consumed, f.Service.HandleUp(Mouse(MouseKey.Left, last)), "old mouse up finishes the Win move");
        Expect(MovedBy(initial, 160), f.Bounds, "old move kept its original anchor");
        f.OrdinaryClick(MouseKey.Left, last);
        Expect(Consumed, f.Service.HandleKeyUp(Win), "old absorbed Win up remains claimed");
        Expect(Pass, f.Service.HandleKeyUp(Win), "old Win up is claimed once");
        f.ExpectStopped(last, MovedBy(initial, 160));
        VerifyFreshTrigger(f, Win, Alt);
    }

    private static void IdleSwitch(Fixture f)
    {
        f.Replay.AllowRightPassthrough = true;
        var initial = f.Bounds;
        var point = f.PointFor(MouseKey.Right);
        Expect(Consumed, f.Service.HandleKeyDown(Alt), "old modifier initially absorbed");
        f.SwitchModifier("win");

        Expect(Consumed, f.Service.HandleDown(Mouse(MouseKey.Right, point)), "ordinary right down is replayed");
        Expect(1, f.Replay.RightPassthroughCount, "unused old Alt is replayed with the ordinary click");
        Expect(Pass, f.Service.HandleUp(Mouse(MouseKey.Right, point)), "right up follows replayed down");
        Expect(Pass, f.Service.HandleKeyUp(Alt), "old Alt up follows replayed down");
        f.ExpectStopped(point, initial);
        VerifyFreshTrigger(f, Alt, Win);
    }

    private static void SwitchAfterAltWasForwarded(Fixture f, bool replay)
    {
        if (replay)
            f.DisableRightResize();
        else
            f.AllowAltPassthrough();

        var (start, moved) = f.StartActiveDrag(MouseKey.Left, modifierDown: replay ? Consumed : Pass);
        if (replay)
        {
            f.Replay.AllowRightPassthrough = true;
            Expect(Consumed, f.Service.HandleDown(Mouse(MouseKey.Right, start)), "right down is replaced by replay");
            Expect(Pass, f.Service.HandleUp(Mouse(MouseKey.Right, start)), "right up pairs with replayed down");
            Expect(1, f.Replay.RightPassthroughCount, "Alt was replayed once");
        }

        f.SwitchModifier("win");
        Expect(Pass, f.Service.HandleKeyUp(Alt), "old Alt up follows the down visible to Windows");
        Expect(Consumed, f.Service.HandleUp(Mouse(MouseKey.Left, start)), "old left still pairs");
        f.ExpectStopped(start, moved);
        VerifyFreshTrigger(f, Alt, Win);
    }

    private static void SwitchThroughDisable(Fixture f)
    {
        f.SwitchModifier("win");
        var start = f.StartPendingDrag(MouseKey.Left, key: Win);
        var initial = f.Bounds;
        f.SwitchModifier("alt");
        f.Toggle(false);
        f.ExpectStopped(start, initial);
        Expect(Pass, f.Service.HandleKeyDown(Alt), "new Alt down is forwarded while disabled");
        f.Toggle(true);
        Expect(Consumed, f.Service.HandleKeyDown(Win), "old absorbed Win repeat is still claimed");
        Expect(Consumed, f.Service.HandleKeyUp(Win), "old Win up remains claimed after re-enable");
        Expect(Consumed, f.Service.HandleUp(Mouse(MouseKey.Left, start)), "old left up stays paired");
        Expect(Pass, f.Service.HandleKeyDown(Alt), "already forwarded Alt cannot activate on repeat after re-enable");
        f.OrdinaryClick(MouseKey.Left, start);
        Expect(Pass, f.Service.HandleKeyUp(Alt), "forwarded Alt up remains paired");
        VerifyFreshTrigger(f, Win, Alt);
    }

    private static void DisableAfterPendingReplay(Fixture f)
    {
        f.Replay.AllowPendingLeftClick = true;
        var start = f.StartPendingDrag(MouseKey.Left);
        var initial = f.Bounds;
        Expect(Consumed, f.Service.HandleUp(Mouse(MouseKey.Left, start)), "pending left up is replaced by replay");
        f.SwitchModifier("win");
        f.Toggle(false);
        f.Toggle(true);
        Expect(Pass, f.Service.HandleKeyUp(Alt), "physical Alt up pairs even though the original down was absorbed");
        Expect("Alt down, Left down, Left up", string.Join(", ", f.Replay.PendingEvents),
            "switch and disable emit no extra replay");
        f.ExpectStopped(start, initial);
        VerifyFreshTrigger(f, Alt, Win);
    }

    private static void VerifyFreshTrigger(Fixture f, KeyboardEventArgs previous, KeyboardEventArgs next)
    {
        var start = f.PointFor(MouseKey.Left);
        Expect(Pass, f.Service.HandleKeyDown(previous), "former modifier down is no longer captured");
        f.OrdinaryClick(MouseKey.Left, start);
        Expect(Pass, f.Service.HandleKeyUp(previous), "former modifier up is no longer captured");

        start = f.StartPendingDrag(MouseKey.Left, key: next);
        var (point, moved) = f.AdvanceDrag(MouseKey.Left, start);
        Expect(Consumed, f.Service.HandleUp(Mouse(MouseKey.Left, point)), "new modifier's drag button up");
        Expect(Consumed, f.Service.HandleKeyUp(next), "new modifier's up");
        f.ExpectStopped(point, moved);
    }

    private static IEnumerable<bool> ModifierOverlapCases()
    {
        foreach (var (left, right) in new[] { (Alt, RightAlt), (Win, RightWin) })
        foreach (var (owner, other) in new[] { (left, right), (right, left) })
        foreach (var ownerFirst in new[] { false, true })
        {
            var firstUp = ownerFirst ? owner : other;
            yield return Run($"modifier overlap: {owner.CurrentKey} then {other.CurrentKey} down, {firstUp.CurrentKey} up first",
                f => SameFamilyOverlap(f, owner, other, ownerFirst));
        }
    }

    private static void SameFamilyOverlap(Fixture f, KeyboardEventArgs owner, KeyboardEventArgs other,
        bool ownerFirst, bool absorb = true)
    {
        if (owner.CurrentKey is KeyCode.LWin or KeyCode.RWin)
            f.SwitchModifier("win");
        if (!absorb)
            f.AllowAltPassthrough();

        var expected = absorb ? Consumed : Pass;
        var (start, moved) = f.StartActiveDrag(MouseKey.Left, modifierDown: expected, key: owner);
        Expect(expected, f.Service.HandleKeyDown(owner), "owner repeat follows owner down");
        Expect(expected, f.Service.HandleKeyDown(other), "other side down keeps the existing menu suppression policy");
        Expect(expected, f.Service.HandleKeyDown(other), "other repeat follows its own down");

        void ReleaseOwner()
        {
            Expect(expected, f.Service.HandleKeyUp(owner), "owner up follows its own down");
            f.ExpectStopped(start, moved);
            Expect(Consumed, f.Service.HandleUp(Mouse(MouseKey.Left, start)), "the original mouse up remains paired");
            f.OrdinaryClick(MouseKey.Left, start);
        }

        void ReleaseOther()
        {
            Expect(expected, f.Service.HandleKeyUp(other), "other up follows its own down");
            Expect(Pass, f.Service.HandleKeyUp(other), "other up is never claimed twice");
        }

        if (ownerFirst)
        {
            ReleaseOwner();
            Expect(expected, f.Service.HandleKeyDown(other), "other repeat does not change disposition after owner up");
            f.OrdinaryClick(MouseKey.Left, start);
            ReleaseOther();
        }
        else
        {
            ReleaseOther();
            Expect(true, f.IsInteracting, "other side up cannot end the owner's drag");
            Expect(moved, f.Bounds, "other side up cannot move the window");
            Expect(expected, f.Service.HandleKeyDown(owner), "owner remains captured until its own up");
            ReleaseOwner();
        }

        Expect(Pass, f.Service.HandleKeyUp(owner), "owner up is never claimed twice");
        VerifyFreshSide(f, other, expected);
    }

    private static void DisableWithBothSides(Fixture f)
    {
        f.SwitchModifier("win");
        var start = f.StartPendingDrag(MouseKey.Left, key: RightWin);
        var initial = f.Bounds;
        Expect(Consumed, f.Service.HandleKeyDown(Win), "secondary left Win down is intercepted");
        f.Toggle(false);
        f.ExpectStopped(start, initial);
        Expect(Consumed, f.Service.HandleKeyDown(Win), "secondary repeat remains intercepted while disabled");
        Expect(Consumed, f.Service.HandleKeyUp(Win), "secondary up remains paired while disabled");
        Expect(Pass, f.Service.HandleKeyUp(Win), "secondary up is claimed only once");
        f.Toggle(true);
        Expect(Consumed, f.Service.HandleKeyDown(RightWin), "owner repeat remains intercepted after re-enable");
        Expect(Consumed, f.Service.HandleKeyUp(RightWin), "owner up remains paired after re-enable");
        Expect(Consumed, f.Service.HandleUp(Mouse(MouseKey.Left, start)), "original pending mouse up is claimed");
        f.OrdinaryClick(MouseKey.Left, start);
        VerifyFreshSide(f, RightWin, Consumed);
    }

    private static void ForwardedSide(Fixture f)
    {
        f.SwitchModifier("win");
        f.Toggle(false);
        Expect(Pass, f.Service.HandleKeyDown(Win), "physical left Win down passed through before enable");
        f.Toggle(true);
        var (start, moved) = f.StartActiveDrag(MouseKey.Left, key: RightWin);
        Expect(Pass, f.Service.HandleKeyDown(Win), "previously forwarded left Win repeat still passes");
        Expect(Pass, f.Service.HandleKeyUp(Win), "previously forwarded left Win up still passes");
        Expect(true, f.IsInteracting, "left Win up cannot release the right Win owner");
        Expect(Consumed, f.Service.HandleKeyUp(RightWin), "right Win is the intercepted owner");
        Expect(Consumed, f.Service.HandleUp(Mouse(MouseKey.Left, start)), "mouse up pairs with captured drag");
        f.ExpectStopped(start, moved);
        VerifyFreshSide(f, Win, Consumed);
    }

    private static void CtrlWithRightAlt(Fixture f)
    {
        // Model only an observed left Ctrl transition and the native aggregate Ctrl-held query.
        var leftCtrl = new KeyboardEventArgs(NoKeys, (KeyCode)0xA2, false);
        var initial = f.Bounds;
        var point = f.PointFor(MouseKey.Left);
        Expect(Pass, f.Service.HandleKeyDown(leftCtrl), "left Ctrl down passes");
        f.ControlHeld = true;
        Expect(Pass, f.Service.HandleKeyDown(RightAlt), "right Alt down with Ctrl held passes");
        Expect(Pass, f.Service.HandleKeyDown(RightAlt), "right Alt repeat passes");
        Expect(Pass, f.Service.HandleDown(Mouse(MouseKey.Left, point)), "mouse down cannot arm a drag");
        Expect(Pass, f.Service.HandleMove(Mouse(default, new ScreenPoint(point.X + 160, point.Y + 160))),
            "large movement with Ctrl and right Alt does not drag");
        Expect(Pass, f.Service.HandleUp(Mouse(MouseKey.Left, point)), "mouse up still passes");
        Expect(Pass, f.Service.HandleKeyUp(RightAlt), "right Alt up passes");
        f.ControlHeld = false;
        Expect(Pass, f.Service.HandleKeyUp(leftCtrl), "left Ctrl up passes");
        f.ExpectStopped(point, initial);
        VerifyFreshSide(f, RightAlt, Consumed);
    }

    private static void VerifyFreshSide(Fixture f, KeyboardEventArgs key, InputEventHandleResult modifierDisposition)
    {
        var start = f.StartPendingDrag(MouseKey.Left, modifierDown: modifierDisposition, key: key);
        var (last, moved) = f.AdvanceDrag(MouseKey.Left, start);
        Expect(Consumed, f.Service.HandleUp(Mouse(MouseKey.Left, last)), "fresh drag mouse up");
        Expect(modifierDisposition, f.Service.HandleKeyUp(key), "fresh modifier up");
        f.ExpectStopped(last, moved);
    }

    private static MouseKey Opposite(MouseKey button) => button == MouseKey.Left ? MouseKey.Right : MouseKey.Left;

    private static WindowRect MovedBy(WindowRect rect, int offset) => new(
        rect.Left + offset, rect.Top + offset, rect.Right + offset, rect.Bottom + offset);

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
            _core = new WindowDragCore(Replay, _ => hwnd, vk => vk == 0x11 && ControlHeld);
            var volume = new VolumeScrollFeature(vk =>
                vk == 0x12 && Replay.PendingEvents.Contains("Alt down") ||
                vk == 0x5B && Replay.PendingEvents.Contains("Win down"), _ => true);
            Service = new MouseEnhanceService(plugin, _core, hook, hook,
                FindMouse, new CursorWrapController(), Log.Logger, volume);
            // Save/Load do not use the app picker or its owner window.
            _settings = new MouseEnhanceSettingsJsService(plugin, Service, null!, null!);
            Service.ReloadSettingsFromPlugin();
        }

        public MouseEnhanceService Service { get; }
        public MouseEnhanceSettingsJsService Settings => _settings;
        public FindMouseController FindMouse { get; } = new(new FindMouseSpotlight(), Log.Logger);
        public ReplayProbe Replay { get; } = new();
        public bool IsInteracting => _core.IsInteracting;
        public bool ControlHeld { get; set; }

        public WindowRect Bounds => GrabWindowNative.TryGetWindowRect(_window.Handle, out var rect)
            ? rect : throw new InvalidOperationException("Fixture window bounds unavailable.");

        public ScreenPoint PointFor(MouseKey button)
        {
            var rect = Bounds;
            return button == MouseKey.Right
                ? new ScreenPoint(rect.Right - 2, rect.Bottom - 2)
                : new ScreenPoint(rect.Left + 80, rect.Top + 80);
        }

        public ScreenPoint StartPendingDrag(MouseKey button, InputEventHandleResult modifierDown = Consumed,
            KeyboardEventArgs? key = null)
        {
            var initial = Bounds;
            var start = PointFor(button);
            Expect(modifierDown, Service.HandleKeyDown(key ?? Alt), "modifier down");
            Expect(Consumed, Service.HandleDown(Mouse(button, start)), "first drag button down");
            Expect(true, IsInteracting, "drag is armed");
            Expect(initial, Bounds, "first down does not itself move or resize the window");
            return start;
        }

        public (ScreenPoint Point, WindowRect Moved) AdvanceDrag(MouseKey button, ScreenPoint start)
        {
            var initial = Bounds;
            var offset = Math.Max(40, Math.Max(GrabWindowNative.DragThresholdX, GrabWindowNative.DragThresholdY) + 1);
            var point = new ScreenPoint(start.X + offset, start.Y + offset);
            Expect(InputEventHandleResult.Handled, Service.HandleMove(Mouse(default, point)), "drag move");
            var moved = Bounds;
            Expect(true, IsInteracting, "drag is active");
            if (button == MouseKey.Right)
                Expect(initial with { Right = initial.Right + offset, Bottom = initial.Bottom + offset },
                    moved, "fixture resizes at the bottom-right without moving");
            else
                Expect(MovedBy(initial, offset), moved, "fixture moves without resizing");
            return (point, moved);
        }

        public (ScreenPoint Start, WindowRect Moved) StartActiveDrag(MouseKey button,
            InputEventHandleResult modifierDown = Consumed, KeyboardEventArgs? key = null)
        {
            var start = StartPendingDrag(button, modifierDown, key);
            return (start, AdvanceDrag(button, start).Moved);
        }

        public void Toggle(bool enabled) =>
            Expect(enabled, _settings.Save("windowDragEnabled", enabled ? "true" : "false").WindowDragEnabled,
                "settings toggle snapshot");

        public void SwitchModifier(string modifier)
        {
            Expect(modifier, _settings.Save("activationModifier", $"\"{modifier}\"").ActivationModifier,
                "save reports new modifier");
            Expect(modifier, _settings.Load().ActivationModifier, "reload reports saved modifier");
        }

        public void DisableRightResize() =>
            Expect(false, _settings.Save("rightClickResizeEnabled", "false").RightClickResizeEnabled,
                "right resize setting snapshot");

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

        public void Dispose()
        {
            ((IDisposable)_settings).Dispose();
            _window.Dispose();
        }
    }

    private sealed class ReplayProbe : IModifierKeyInjector
    {
        public bool AllowRightPassthrough { get; set; }
        public PassthroughReplay PassthroughResult { get; set; } = PassthroughReplay.ModifierAndButton;
        public int RightPassthroughCount { get; private set; }

        public bool AllowPendingLeftClick { get; set; }
        public bool RejectModifier { get; set; }
        public List<string> PendingEvents { get; } = [];

        public bool TryReplayModifier(CapturedKey key, ModifierReplay replay)
        {
            if (RejectModifier)
                return false;
            if (!AllowPendingLeftClick || replay != ModifierReplay.DownOnly)
                throw Unexpected();
            PendingEvents.Add((KeyCode)key.Vk switch
            {
                KeyCode.LMenu => "Alt down",
                KeyCode.LWin => "Win down",
                _ => throw Unexpected()
            });
            return true;
        }

        public bool TryReplayClick(MouseButtonKind button, bool down)
        {
            if (!AllowPendingLeftClick || button != MouseButtonKind.Left)
                throw Unexpected();
            PendingEvents.Add(down ? "Left down" : "Left up");
            return true;
        }

        public PassthroughReplay ReplayModifierThenClick(CapturedKey key, MouseButtonKind button)
        {
            if (!AllowRightPassthrough || button != MouseButtonKind.Right || key.Vk != (uint)KeyCode.LMenu)
                throw Unexpected();
            RightPassthroughCount++;
            return PassthroughResult; // Record the request only. Never inject anything into Windows.
        }

        private static InvalidOperationException Unexpected() => new("Unexpected modifier or click replay.");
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
