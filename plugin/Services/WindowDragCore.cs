using System.Diagnostics;
using MouseEnhance.Models;

namespace MouseEnhance.Services;

/// <summary>
/// Grab And Move interaction state machine.
/// Ported from Microsoft PowerToys <c>src/modules/MouseEnhance/MouseEnhance/main.cpp</c> (MIT).
/// Copyright (c) Microsoft Corporation. Overlay and Game Mode gates are intentionally omitted in v1.
/// </summary>
internal sealed class WindowDragCore
{
    private const long ThrottleIntervalMs = 16;

    private readonly IModifierKeyInjector _injector;
    private readonly Func<ScreenPoint, nint> _resolveTargetWindow;
    private readonly Func<int, bool> _isKeyDown;
    private readonly object _sync = new();
    private readonly bool[] _keyHeld = new bool[256];
    private readonly HashSet<uint> _heldActivationKeys = new();

    private WindowDragSettings _settings = new() { Enabled = false };
    private readonly ModifierSession _modifierSession = new();
    private readonly InteractionState _interaction = new();
    private int _heldNonModifierCount;
    private uint _swallowButtonUpMask;
    private readonly HashSet<uint> _swallowModifierUps = new();
    private long _lastMoveTick;

    public WindowDragCore(ModifierKeyInjector injector)
        : this(injector, point => GrabWindowNative.ResolveTargetWindow(point), GrabWindowNative.IsKeyDown)
    {
    }

    internal WindowDragCore(IModifierKeyInjector injector, Func<ScreenPoint, nint> resolveTargetWindow, Func<int, bool> isKeyDown)
    {
        ArgumentNullException.ThrowIfNull(injector);
        _injector = injector;
        _resolveTargetWindow = resolveTargetWindow;
        _isKeyDown = isKeyDown;
    }

    public void UpdateSettings(WindowDragSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        lock (_sync)
        {
            if (_settings.Enabled && !settings.Enabled)
            {
                // Down events already suppressed still own their matching physical releases.
                if (_interaction.Phase != InteractionPhase.Idle)
                    MarkButtonUpForSwallow(_interaction.Button);
                if (_modifierSession.Absorbed)
                    _swallowModifierUps.Add(_modifierSession.Key.Vk);

                ClearInputStateUnlocked();
            }

            _settings = CloneSettings(settings);
        }
    }

    public bool IsEnabled
    {
        get
        {
            lock (_sync)
                return _settings.Enabled;
        }
    }

    public bool IsInteracting
    {
        get
        {
            lock (_sync)
                return _interaction.Phase != InteractionPhase.Idle;
        }
    }

    public byte AbsorbedModifier
    {
        get
        {
            lock (_sync)
                return _modifierSession.Pressed && _modifierSession.Absorbed ? (byte)_modifierSession.Key.Vk : (byte)0;
        }
    }

    public void MarkAbsorbedModifierConsumed()
    {
        lock (_sync)
        {
            if (_modifierSession.Absorbed)
                _modifierSession.Consumed = true;
        }
    }

    public void Reset()
    {
        lock (_sync)
        {
            ClearInputStateUnlocked();
            _swallowButtonUpMask = 0;
            _swallowModifierUps.Clear();
            _heldActivationKeys.Clear();
        }
    }

    private void ClearInputStateUnlocked()
    {
        StopInteractionUnlocked();
        _modifierSession.Reset();
        Array.Clear(_keyHeld);
        _heldNonModifierCount = 0;
    }

    public HookDisposition HandleKeyDown(uint vk, uint scanCode, bool extended, bool isSimulator)
    {
        if (isSimulator)
            return HookDisposition.Chain;

        lock (_sync)
        {
            // Track physical Alt/Win holds even while disabled or configured for the other key.
            var repeatedActivationDown = IsActivationKey(vk) && !_heldActivationKeys.Add(vk);

            // A repeat must not forward a down whose matching up we still own.
            if (_swallowModifierUps.Contains(vk))
                return HookDisposition.Swallow;

            if (!_settings.Enabled)
                return HookDisposition.Chain;

            if (HasModifierSession() && IsModifierKey(vk, _modifierSession.Modifier))
            {
                if (!_modifierSession.Absorbed)
                    return HookDisposition.Chain;

                if (vk != _modifierSession.Key.Vk)
                {
                    // A hold already passed through cannot be swallowed on repeat.
                    if (repeatedActivationDown)
                        return HookDisposition.Chain;

                    // Preserve suppression for a fresh second side without giving it the drag.
                    _swallowModifierUps.Add(vk);
                }

                return HookDisposition.Swallow;
            }

            // Do not adopt a forwarded hold or hand a live session to a newly configured key.
            if (repeatedActivationDown || (HasModifierSession() && IsModifierKey(vk, _settings.ModifierKey)))
                return HookDisposition.Chain;

            if (HasModifierSession() &&
                !IsModifierKey(vk, _modifierSession.Modifier) &&
                _modifierSession.Absorbed &&
                !_modifierSession.Consumed)
            {
                // A keyboard chord takes over this hold. Finish a suppressed click before
                // forwarding the chord and keep tracking the physical modifier until key up.
                _modifierSession.Disposition = ModifierHoldDisposition.Passthrough;
                if (_interaction.Phase == InteractionPhase.Pending)
                    FinishPendingBeforeButtonUp();
                else
                    ReplayModifierDown();
            }

            TrackHeldNonModifierKey(vk, isDown: true);

            if (!IsModifierKey(vk, _settings.ModifierKey) || HasModifierSession())
                return HookDisposition.Chain;

            if (_settings.ModifierExcludedApps.Count != 0 &&
                GrabWindowNative.MatchesExcludedApps(GrabWindowNative.GetForegroundRoot(), _settings.ModifierExcludedApps))
            {
                return HookDisposition.Chain;
            }

            if (HasConflictingInput(_settings.ModifierKey))
                return HookDisposition.Chain;

            // Game Mode suppression is documented for a later release.
            _modifierSession.Reset();
            _modifierSession.Modifier = _settings.ModifierKey;
            _modifierSession.Pressed = true;
            _modifierSession.Absorbed =
                _settings.ModifierKey == MouseEnhanceModifier.Win || _settings.ShouldAbsorbAlt;
            _modifierSession.Key = new CapturedKey
            {
                Vk = vk,
                ScanCode = scanCode,
                Extended = extended
            };

            return _modifierSession.Absorbed ? HookDisposition.Swallow : HookDisposition.Chain;
        }
    }

    public HookDisposition HandleKeyUp(uint vk, bool isSimulator)
    {
        if (isSimulator)
            return HookDisposition.Chain;

        lock (_sync)
        {
            _heldActivationKeys.Remove(vk);

            if (_swallowModifierUps.Remove(vk))
                return HookDisposition.Swallow;

            if (!_settings.Enabled)
                return HookDisposition.Chain;

            if (HasModifierSession() && vk == _modifierSession.Key.Vk)
                return ReleaseModifierSessionUnlocked();

            TrackHeldNonModifierKey(vk, isDown: false);
            return HookDisposition.Chain;
        }
    }

    public HookDisposition HandleMouseDown(MouseButtonKind button, ScreenPoint point, nuint extraInfo)
    {
        if (extraInfo == ModifierKeyInjector.ReplayTag)
            return HookDisposition.Chain;

        lock (_sync)
        {
            ClearStaleSwallowedButtonUp(button);

            if (!_settings.Enabled)
                return HookDisposition.Chain;

            if (!IsActivationModifierPressed())
            {
                RecoverStaleInteractionUnlocked(button);
                return HookDisposition.Chain;
            }

            // A gesture already in flight keeps its modifier, but the old hold cannot arm another one.
            if (_interaction.Phase == InteractionPhase.Idle && _modifierSession.Modifier != _settings.ModifierKey)
            {
                return _modifierSession.Consumed
                    ? HookDisposition.Chain
                    : EnterModifierPassthroughUnlocked(button, latchHold: true);
            }

            if (button == MouseButtonKind.Right && !_settings.UseRightClickResize)
            {
                return EnterModifierPassthroughUnlocked(button, latchHold: false);
            }

            return HandleActionButtonDownUnlocked(button, point);
        }
    }

    public HookDisposition HandleMouseUp(MouseButtonKind button, ScreenPoint point, nuint extraInfo)
    {
        if (extraInfo == ModifierKeyInjector.ReplayTag)
            return HookDisposition.Chain;

        lock (_sync)
        {
            if (ConsumeSwallowedButtonUp(button))
                return HookDisposition.Swallow;

            if (button == _interaction.Button && _interaction.Phase == InteractionPhase.Pending)
            {
                _modifierSession.Disposition = ModifierHoldDisposition.Passthrough;
                var pendingButton = _interaction.Button;
                StopInteractionUnlocked();
                ReplayPendingClickUnlocked(pendingButton);
                return HookDisposition.Swallow;
            }

            if (button == _interaction.Button && _interaction.Phase == InteractionPhase.Active)
            {
                if (_interaction.Action == InteractionAction.Move)
                {
                    var dx = point.X - _interaction.StartPoint.X;
                    var dy = point.Y - _interaction.StartPoint.Y;
                    var finalRect = new WindowRect(
                        _interaction.WindowRect.Left + dx,
                        _interaction.WindowRect.Top + dy,
                        _interaction.WindowRect.Right + dx,
                        _interaction.WindowRect.Bottom + dy);
                    GrabWindowNative.MoveWindow(_interaction.Target, finalRect);
                }
                else if (point != _interaction.LastPoint)
                {
                    HandleDragResizeUnlocked(point);
                }

                StopInteractionUnlocked();
                return HookDisposition.Swallow;
            }

            return HookDisposition.Chain;
        }
    }

    public HookDisposition HandleMouseMove(ScreenPoint point, nuint extraInfo)
    {
        if (extraInfo == ModifierKeyInjector.ReplayTag)
            return HookDisposition.Chain;

        lock (_sync)
        {
            if (_interaction.Phase == InteractionPhase.Pending)
            {
                var dx = Math.Abs(point.X - _interaction.StartPoint.X);
                var dy = Math.Abs(point.Y - _interaction.StartPoint.Y);
                if (dx >= GrabWindowNative.DragThresholdX || dy >= GrabWindowNative.DragThresholdY)
                {
                    var pending = SnapshotInteraction();
                    StopInteractionUnlocked();
                    if (BeginInteractionUnlocked(
                            pending.Action,
                            pending.Button,
                            pending.Target,
                            pending.StartPoint))
                    {
                        if (pending.Action == InteractionAction.Resize)
                            HandleDragResizeUnlocked(point);
                        else
                            HandleDragMoveUnlocked(point);
                    }
                    else
                    {
                        _modifierSession.Disposition = ModifierHoldDisposition.Passthrough;
                        ReplayPendingClickUnlocked(pending.Button);
                        MarkButtonUpForSwallow(pending.Button);
                    }
                }

                return HookDisposition.PassWithoutChaining;
            }

            if (_interaction.Phase == InteractionPhase.Active)
            {
                var now = Stopwatch.GetTimestamp() * 1000 / Stopwatch.Frequency;
                if (now - _lastMoveTick >= ThrottleIntervalMs)
                {
                    _lastMoveTick = now;
                    if (_interaction.Action == InteractionAction.Resize)
                        HandleDragResizeUnlocked(point);
                    else
                        HandleDragMoveUnlocked(point);
                }

                return HookDisposition.PassWithoutChaining;
            }

            return HookDisposition.Chain;
        }
    }

    private HookDisposition HandleActionButtonDownUnlocked(MouseButtonKind button, ScreenPoint point)
    {
        var action = button == MouseButtonKind.Right
            ? InteractionAction.Resize
            : InteractionAction.Move;

        var target = ResolveActionTarget(point, action);
        if (target.Eligibility != TargetEligibility.Eligible)
            return EnterModifierPassthroughUnlocked(button, latchHold: false);

        if (_modifierSession.Disposition == ModifierHoldDisposition.Activated)
        {
            return BeginInteractionUnlocked(action, button, target.Window, point)
                ? HookDisposition.Swallow
                : EnterModifierPassthroughUnlocked(button, latchHold: false);
        }

        if (_interaction.Phase == InteractionPhase.Pending)
            return HookDisposition.Chain;

        ArmPendingInteractionUnlocked(action, button, target.Window, point);
        return HookDisposition.Swallow;
    }

    private ActionTarget ResolveActionTarget(ScreenPoint point, InteractionAction action)
    {
        var window = _resolveTargetWindow(point);
        if (window == 0)
            return default;

        if (GrabWindowNative.IsExcludedTarget(window, _settings.ExcludedApps))
        {
            return new ActionTarget(window, TargetEligibility.Excluded);
        }

        if (action == InteractionAction.Resize && !GrabWindowNative.HasThickFrame(window))
            return new ActionTarget(window, TargetEligibility.NotResizable);

        return new ActionTarget(window, TargetEligibility.Eligible);
    }

    private bool BeginInteractionUnlocked(
        InteractionAction action,
        MouseButtonKind button,
        nint hwnd,
        ScreenPoint pt)
    {
        if (!GrabWindowNative.TryGetWindowRect(hwnd, out var windowRect))
            return false;

        // Switching the drag owner does not release the previous suppressed button down.
        if (_interaction.Phase == InteractionPhase.Active && _interaction.Button != button)
            MarkButtonUpForSwallow(_interaction.Button);

        _interaction.Phase = InteractionPhase.Active;
        _lastMoveTick = 0;
        _interaction.Action = action;
        _interaction.Button = button;
        _interaction.Target = hwnd;
        _interaction.StartPoint = pt;
        _interaction.LastPoint = pt;
        _interaction.WindowRect = windowRect;
        _interaction.FirstUpdate = true;
        _interaction.ResizeHandle = action == InteractionAction.Resize
            ? GetClosestHandle(pt, windowRect)
            : ResizeHandle.None;

        _modifierSession.Consumed = true;
        _modifierSession.Disposition = ModifierHoldDisposition.Activated;
        return true;
    }

    private void ArmPendingInteractionUnlocked(
        InteractionAction action,
        MouseButtonKind button,
        nint hwnd,
        ScreenPoint pt)
    {
        _interaction.Reset();
        _interaction.Phase = InteractionPhase.Pending;
        _interaction.Action = action;
        _interaction.Button = button;
        _interaction.Target = hwnd;
        _interaction.StartPoint = pt;
    }

    private void HandleDragMoveUnlocked(ScreenPoint pt)
    {
        if (_interaction.Phase != InteractionPhase.Active ||
            _interaction.Action != InteractionAction.Move ||
            _interaction.Target == 0)
        {
            return;
        }

        if (_interaction.FirstUpdate)
        {
            _interaction.FirstUpdate = false;
            if (GrabWindowNative.IsZoomed(_interaction.Target))
            {
                GrabWindowNative.TryGetWindowRect(_interaction.Target, out var maxRect);
                var maxW = maxRect.Width;
                var maxH = maxRect.Height;

                GrabWindowNative.Restore(_interaction.Target);
                GrabWindowNative.TryGetWindowRect(_interaction.Target, out var restored);
                var restoredW = restored.Width;
                var restoredH = restored.Height;

                var ratioL = maxW > 0
                    ? (_interaction.StartPoint.X - maxRect.Left) / (float)maxW
                    : 0.5f;
                var ratioT = maxH > 0
                    ? (_interaction.StartPoint.Y - maxRect.Top) / (float)maxH
                    : 0.5f;
                var newX = _interaction.StartPoint.X - (int)(restoredW * ratioL);
                var newY = _interaction.StartPoint.Y - (int)(restoredH * ratioT);
                _interaction.StartPoint = pt;
                _interaction.WindowRect = new WindowRect(newX, newY, newX + restoredW, newY + restoredH);
                GrabWindowNative.MoveWindow(_interaction.Target, _interaction.WindowRect);
            }
        }

        var dx = pt.X - _interaction.StartPoint.X;
        var dy = pt.Y - _interaction.StartPoint.Y;
        var desired = new WindowRect(
            _interaction.WindowRect.Left + dx,
            _interaction.WindowRect.Top + dy,
            _interaction.WindowRect.Right + dx,
            _interaction.WindowRect.Bottom + dy);
        GrabWindowNative.MoveWindow(_interaction.Target, desired);
    }

    private void HandleDragResizeUnlocked(ScreenPoint pt)
    {
        if (_interaction.Phase != InteractionPhase.Active ||
            _interaction.Action != InteractionAction.Resize ||
            _interaction.Target == 0)
        {
            return;
        }

        if (_interaction.FirstUpdate)
        {
            _interaction.FirstUpdate = false;
            if (GrabWindowNative.IsZoomed(_interaction.Target))
            {
                var maxRect = _interaction.WindowRect;
                var maxW = maxRect.Width;
                var maxH = maxRect.Height;
                var ratioL = maxW > 0 ? (pt.X - maxRect.Left) / (float)maxW : 0.5f;
                var ratioT = maxH > 0 ? (pt.Y - maxRect.Top) / (float)maxH : 0.5f;

                GrabWindowNative.Restore(_interaction.Target);
                GrabWindowNative.TryGetWindowRect(_interaction.Target, out var restored);
                var newW = restored.Width;
                var newH = restored.Height;
                var newLeft = pt.X - (int)(ratioL * newW);
                var newTop = pt.Y - (int)(ratioT * newH);
                _interaction.WindowRect = new WindowRect(newLeft, newTop, newLeft + newW, newTop + newH);
                GrabWindowNative.MoveResizeWindow(_interaction.Target, _interaction.WindowRect);
                _interaction.LastPoint = pt;
                _interaction.ResizeHandle = GetClosestHandle(pt, _interaction.WindowRect);
            }
        }

        var dx = pt.X - _interaction.LastPoint.X;
        var dy = pt.Y - _interaction.LastPoint.Y;
        _interaction.ResizeHandle = GetClosestHandle(pt, _interaction.WindowRect);

        var nr = _interaction.WindowRect;
        switch (_interaction.ResizeHandle)
        {
            case ResizeHandle.TopLeft:
                nr = nr with { Left = nr.Left + dx, Top = nr.Top + dy };
                break;
            case ResizeHandle.Top:
                nr = nr with { Top = nr.Top + dy };
                break;
            case ResizeHandle.TopRight:
                nr = nr with { Right = nr.Right + dx, Top = nr.Top + dy };
                break;
            case ResizeHandle.Right:
                nr = nr with { Right = nr.Right + dx };
                break;
            case ResizeHandle.BottomRight:
                nr = nr with { Right = nr.Right + dx, Bottom = nr.Bottom + dy };
                break;
            case ResizeHandle.Bottom:
                nr = nr with { Bottom = nr.Bottom + dy };
                break;
            case ResizeHandle.BottomLeft:
                nr = nr with { Left = nr.Left + dx, Bottom = nr.Bottom + dy };
                break;
            case ResizeHandle.Left:
                nr = nr with { Left = nr.Left + dx };
                break;
        }

        var leftMoving = _interaction.ResizeHandle is
            ResizeHandle.TopLeft or ResizeHandle.BottomLeft or ResizeHandle.Left;
        var topMoving = _interaction.ResizeHandle is
            ResizeHandle.TopLeft or ResizeHandle.Top or ResizeHandle.TopRight;

        if (nr.Width < GrabWindowNative.MinWindowWidth)
        {
            nr = leftMoving
                ? nr with { Left = nr.Right - GrabWindowNative.MinWindowWidth }
                : nr with { Right = nr.Left + GrabWindowNative.MinWindowWidth };
        }

        if (nr.Height < GrabWindowNative.MinWindowHeight)
        {
            nr = topMoving
                ? nr with { Top = nr.Bottom - GrabWindowNative.MinWindowHeight }
                : nr with { Bottom = nr.Top + GrabWindowNative.MinWindowHeight };
        }

        _interaction.WindowRect = nr;
        _interaction.LastPoint = pt;
        GrabWindowNative.MoveResizeWindow(_interaction.Target, nr);
    }

    internal static ResizeHandle GetClosestHandle(ScreenPoint pt, WindowRect rc)
    {
        var cx = (rc.Left + rc.Right) / 2;
        var cy = (rc.Top + rc.Bottom) / 2;
        ReadOnlySpan<(int X, int Y, ResizeHandle H)> handles =
        [
            (rc.Left, rc.Top, ResizeHandle.TopLeft),
            (cx, rc.Top, ResizeHandle.Top),
            (rc.Right, rc.Top, ResizeHandle.TopRight),
            (rc.Right, cy, ResizeHandle.Right),
            (rc.Right, rc.Bottom, ResizeHandle.BottomRight),
            (cx, rc.Bottom, ResizeHandle.Bottom),
            (rc.Left, rc.Bottom, ResizeHandle.BottomLeft),
            (rc.Left, cy, ResizeHandle.Left)
        ];

        var closest = ResizeHandle.BottomRight;
        var minDist = long.MaxValue;
        foreach (var e in handles)
        {
            long ddx = pt.X - e.X;
            long ddy = pt.Y - e.Y;
            var dist = ddx * ddx + ddy * ddy;
            if (dist < minDist)
            {
                minDist = dist;
                closest = e.H;
            }
        }

        return closest;
    }

    private HookDisposition EnterModifierPassthroughUnlocked(MouseButtonKind button, bool latchHold)
    {
        var disposition = HookDisposition.Chain;
        if (_modifierSession.Absorbed)
        {
            var replay = _injector.ReplayModifierThenClick(_modifierSession.Key, button);
            if (replay == PassthroughReplay.Failed)
            {
                MarkButtonUpForSwallow(button);
                _modifierSession.Consumed = true;
            }
            else
                _modifierSession.Absorbed = false;

            // If only the modifier was sent, the physical button down must still pass.
            if (replay != PassthroughReplay.ModifierOnly)
                disposition = HookDisposition.Swallow;
        }

        if (latchHold)
            _modifierSession.Disposition = ModifierHoldDisposition.Passthrough;

        return disposition;
    }

    private bool ReplayModifierDown()
    {
        if (!_modifierSession.Absorbed)
            return true;

        if (!_injector.TryReplayModifier(_modifierSession.Key, ModifierReplay.DownOnly))
        {
            _modifierSession.Consumed = true;
            return false;
        }

        _modifierSession.Absorbed = false;
        return true;
    }

    private void ReplayPendingClickUnlocked(MouseButtonKind button)
    {
        if (ReplayModifierDown() && _injector.TryReplayClick(button, down: true))
            _injector.TryReplayClick(button, down: false);
    }

    private void FinishPendingBeforeButtonUp()
    {
        var button = _interaction.Button;
        StopInteractionUnlocked();
        ReplayPendingClickUnlocked(button);
        MarkButtonUpForSwallow(button);
    }

    private HookDisposition ReleaseModifierSessionUnlocked()
    {
        var disposition = HookDisposition.Chain;
        var wasDragging = _interaction.Phase == InteractionPhase.Active;
        var wasPending = _interaction.Phase == InteractionPhase.Pending;

        if (wasPending)
        {
            FinishPendingBeforeButtonUp();
        }
        else if (wasDragging)
        {
            MarkButtonUpForSwallow(_interaction.Button);
            StopInteractionUnlocked();
        }

        if (_modifierSession.Absorbed)
        {
            if (!wasDragging && !_modifierSession.Consumed)
                _injector.TryReplayModifier(_modifierSession.Key, ModifierReplay.DownAndUp);
            disposition = HookDisposition.Swallow;
        }

        _modifierSession.Reset();
        return disposition;
    }

    private void RecoverStaleInteractionUnlocked(MouseButtonKind incomingButton)
    {
        if (_interaction.Phase == InteractionPhase.Idle)
            return;

        var button = _interaction.Button;
        if (_interaction.Phase == InteractionPhase.Pending)
        {
            StopInteractionUnlocked();
            ReplayPendingClickUnlocked(button);
        }
        else
        {
            StopInteractionUnlocked();
        }

        if (incomingButton != button)
            MarkButtonUpForSwallow(button);
    }

    private void StopInteractionUnlocked() => _interaction.Reset();

    private bool IsActivationModifierPressed() =>
        _modifierSession.Pressed &&
        _modifierSession.Disposition != ModifierHoldDisposition.Passthrough;

    private bool HasModifierSession() => _modifierSession.Pressed;

    private bool HasConflictingInput(MouseEnhanceModifier modifier)
    {
        if (_heldNonModifierCount > 0)
            return true;

        // Mirror PowerToys: other modifiers already down suppress activation.
        const int vkControl = 0x11;
        const int vkShift = 0x10;
        const int vkMenu = 0x12;
        const int vkLWin = 0x5B;
        const int vkRWin = 0x5C;

        return modifier switch
        {
            MouseEnhanceModifier.Alt =>
                _isKeyDown(vkControl) ||
                _isKeyDown(vkShift) ||
                _isKeyDown(vkLWin) ||
                _isKeyDown(vkRWin),
            MouseEnhanceModifier.Win =>
                _isKeyDown(vkControl) ||
                _isKeyDown(vkShift) ||
                _isKeyDown(vkMenu),
            _ => false
        };
    }

    private void TrackHeldNonModifierKey(uint vk, bool isDown)
    {
        if (vk > 255)
            return;

        if (IsAnyModifierVk(vk))
            return;

        if (isDown)
        {
            if (!_keyHeld[vk])
            {
                _keyHeld[vk] = true;
                _heldNonModifierCount++;
            }
        }
        else if (_keyHeld[vk])
        {
            _keyHeld[vk] = false;
            if (_heldNonModifierCount > 0)
                _heldNonModifierCount--;
        }
    }

    private void MarkButtonUpForSwallow(MouseButtonKind button)
    {
        _swallowButtonUpMask |= ButtonMask(button);
    }

    private bool ConsumeSwallowedButtonUp(MouseButtonKind button)
    {
        var mask = ButtonMask(button);
        if ((_swallowButtonUpMask & mask) == 0)
            return false;

        _swallowButtonUpMask &= ~mask;
        return true;
    }

    private void ClearStaleSwallowedButtonUp(MouseButtonKind button) =>
        _swallowButtonUpMask &= ~ButtonMask(button);

    private InteractionState SnapshotInteraction() => new()
    {
        Phase = _interaction.Phase,
        Action = _interaction.Action,
        Button = _interaction.Button,
        Target = _interaction.Target,
        StartPoint = _interaction.StartPoint,
        LastPoint = _interaction.LastPoint,
        WindowRect = _interaction.WindowRect,
        ResizeHandle = _interaction.ResizeHandle,
        FirstUpdate = _interaction.FirstUpdate
    };

    private static uint ButtonMask(MouseButtonKind button) => button switch
    {
        MouseButtonKind.Left => 1u,
        MouseButtonKind.Right => 2u,
        _ => 0u
    };

    private static bool IsActivationKey(uint vk) =>
        IsModifierKey(vk, MouseEnhanceModifier.Alt) || IsModifierKey(vk, MouseEnhanceModifier.Win);

    private static bool IsModifierKey(uint vk, MouseEnhanceModifier modifier) => modifier switch
    {
        MouseEnhanceModifier.Alt => vk is 0x12 or 0xA4 or 0xA5, // VK_MENU / LMENU / RMENU
        MouseEnhanceModifier.Win => vk is 0x5B or 0x5C, // LWIN / RWIN
        _ => false
    };

    private static bool IsAnyModifierVk(uint vk) =>
        vk is 0x10 or 0xA0 or 0xA1 or // Shift
            0x11 or 0xA2 or 0xA3 or // Ctrl
            0x12 or 0xA4 or 0xA5 or // Alt
            0x5B or 0x5C; // Win

    private static WindowDragSettings CloneSettings(WindowDragSettings source) => new()
    {
        ModifierKey = source.ModifierKey,
        ShouldAbsorbAlt = source.ShouldAbsorbAlt,
        UseRightClickResize = source.UseRightClickResize,
        Enabled = source.Enabled,
        ExcludedApps = source.ExcludedApps.ToArray(),
        ModifierExcludedApps = source.ModifierExcludedApps.ToArray()
    };
}
