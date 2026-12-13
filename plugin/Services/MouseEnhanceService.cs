using MouseEnhance.Models;
using MouseEnhance.Services.Features;
using Serilog;

namespace MouseEnhance.Services;

/// <summary>
/// Suite orchestrator: window drag, volume scroll, desktop / taskbar double-click.
/// Registers on shared <see cref="IMouseHook"/> / <see cref="IKeyboardHook"/> (does not own them).
/// </summary>
internal sealed class MouseEnhanceService :
    IPluginLifecycleComponent,
    IMouseInputHandler,
    IKeyboardInputHandler
{
    private const InputEventHandleResult Consumed =
        InputEventHandleResult.Handled | InputEventHandleResult.SuppressEvent;

    private readonly MouseEnhancePlugin _plugin;
    private readonly WindowDragCore _windowDrag;
    private readonly IMouseHook _mouseHook;
    private readonly IKeyboardHook _keyboardHook;
    private readonly FindMouseController _findMouse;
    private readonly CursorWrapController _cursorWrap;
    private readonly ILogger _logger;
    private readonly VolumeScrollFeature _volumeScroll;
    private readonly DoubleClickTracker _doubleClick = new();
    private readonly object _settingsSync = new();
    private readonly object _sync = new();
    private readonly object _topologySync = new();

    private bool _volumeScrollEnabled;
    private bool _desktopIconsEnabled;
    private bool _taskbarShowDesktopEnabled;
    private MouseEnhanceModifier _activationModifier = MouseEnhanceModifier.Alt;
    private bool _handlersRegistered;
    private Timer? _cursorWrapTopologyTimer;

    public MouseEnhanceService(
        MouseEnhancePlugin plugin,
        WindowDragCore windowDrag,
        IMouseHook mouseHook,
        IKeyboardHook keyboardHook,
        FindMouseController findMouse,
        CursorWrapController cursorWrap,
        ILogger logger,
        VolumeScrollFeature? volumeScroll = null)
    {
        ArgumentNullException.ThrowIfNull(plugin);
        ArgumentNullException.ThrowIfNull(windowDrag);
        ArgumentNullException.ThrowIfNull(mouseHook);
        ArgumentNullException.ThrowIfNull(keyboardHook);
        ArgumentNullException.ThrowIfNull(findMouse);
        ArgumentNullException.ThrowIfNull(logger);
        _plugin = plugin;
        _windowDrag = windowDrag;
        _mouseHook = mouseHook;
        _keyboardHook = keyboardHook;
        _findMouse = findMouse;
        _cursorWrap = cursorWrap;
        _volumeScroll = volumeScroll ?? new VolumeScrollFeature();
        _logger = logger;
    }

    public string InputHandlerId => MouseEnhanceConst.InputHandlerId;
    public ushort InputHandlerOrder => MouseEnhanceConst.InputHandlerOrder;
    public bool IsEnableHandler { get; set; } = true;

    public bool SupportKeyDown => true;
    public bool SupportKeyUp => true;
    public bool SupportUp => true;
    public bool SupportDown => true;
    public bool SupportMove => true;
    public bool SupportWhere => true;
    public bool SupportDoubleClick => false;

    public bool IsWindowDragEnabled => _windowDrag.IsEnabled;
    public event EventHandler? WindowDragEnabledChanged;

    public void EnableWindowDrag(bool persist = true)
    {
        lock (_settingsSync)
        {
            ReloadSettingsCore(windowDragEnabled: true);

            if (persist)
                _plugin.SetWindowDragEnabled(true);
        }

        _logger.Information("Window drag enabled");
    }

    public void DisableWindowDrag(bool persist = true)
    {
        lock (_settingsSync)
        {
            ReloadSettingsCore(windowDragEnabled: false);

            if (persist)
                _plugin.SetWindowDragEnabled(false);
        }

        _logger.Information("Window drag disabled");
    }

    // Settings writes and reloads may come from the UI or hotkey threads.
    public T WithSettingsLock<T>(Func<T> action)
    {
        lock (_settingsSync)
            return action();
    }

    public void ReloadSettingsFromPlugin()
    {
        lock (_settingsSync)
            ReloadSettingsCore();
    }

    private void ReloadSettingsCore(bool? windowDragEnabled = null)
    {
        var windowDragOn = windowDragEnabled ?? (_plugin.GetWindowDragEnabled() != false);
        var volumeOn = _plugin.GetVolumeScrollEnabled() != false;
        var desktopOn = _plugin.GetDesktopIconsToggleEnabled() == true;
        var taskbarOn = _plugin.GetTaskbarShowDesktopEnabled() == true;
        var modifier = _plugin.GetActivationModifier() ?? MouseEnhanceModifier.Alt;

        lock (_sync)
        {
            _volumeScrollEnabled = volumeOn;
            if (desktopOn != _desktopIconsEnabled || taskbarOn != _taskbarShowDesktopEnabled)
                _doubleClick.Reset();
            _desktopIconsEnabled = desktopOn;
            _taskbarShowDesktopEnabled = taskbarOn;
            _activationModifier = modifier;
        }

        var settings = new WindowDragSettings
        {
            Enabled = windowDragOn,
            ModifierKey = modifier,
            ShouldAbsorbAlt = _plugin.GetPreventAltWindowMenu() != false,
            UseRightClickResize = _plugin.GetRightClickResizeEnabled() != false,
            ExcludedApps = ParseExcludedLines(_plugin.GetExcludedApps()),
            ModifierExcludedApps = ParseExcludedLines(_plugin.GetModifierExcludedApps())
        };

        var changed = _windowDrag.IsEnabled != settings.Enabled;
        _windowDrag.UpdateSettings(settings);
        if (changed)
            WindowDragEnabledChanged?.Invoke(this, EventArgs.Empty);
    }

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        await _keyboardHook.StartAsync(cancellationToken).ConfigureAwait(false);
        await _mouseHook.StartAsync(cancellationToken).ConfigureAwait(false);

        ReloadSettingsFromPlugin();
        _findMouse.Start(_plugin.ReadFindMouseSettings());

        try
        {
            _cursorWrap.Start(_plugin.ReadCursorWrapSettings());

            _keyboardHook.RegisterHandler(this);
            _mouseHook.RegisterHandler(this);
            _handlersRegistered = true;
            if (_mouseHook is IInputHookDispatcher)
            {
                _cursorWrapTopologyTimer = new Timer(_ => RefreshCursorWrapMonitors());
                _cursorWrap.StateChanged += OnCursorWrapStateChanged;
                OnCursorWrapStateChanged(this, EventArgs.Empty);
            }
            else
            {
                _logger.Warning("CursorWrap requires the host mouse hook dispatcher");
            }
        }
        catch
        {
            _mouseHook.UnregisterHandler(this);
            _keyboardHook.UnregisterHandler(this);
            _handlersRegistered = false;
            await StopMonitorTimerAsync().ConfigureAwait(false);
            _cursorWrap.Stop();
            await _findMouse.StopAsync().ConfigureAwait(false);
            throw;
        }

        _logger.Information(
            "MouseEnhance handlers registered (drag={Drag}, volume={Volume}, desktop={Desktop}, taskbar={Taskbar})",
            IsWindowDragEnabled,
            _plugin.GetVolumeScrollEnabled() != false,
            _plugin.GetDesktopIconsToggleEnabled() == true,
            _plugin.GetTaskbarShowDesktopEnabled() == true);
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        _cursorWrap.Stop();
        await StopMonitorTimerAsync().ConfigureAwait(false);

        var stopSpotlight = _findMouse.StopAsync();
        if (_handlersRegistered)
        {
            _mouseHook.UnregisterHandler(this);
            _keyboardHook.UnregisterHandler(this);
            _handlersRegistered = false;
        }

        _windowDrag.Reset();
        lock (_sync)
            _doubleClick.Reset();
        await stopSpotlight.ConfigureAwait(false);
        _logger.Information("MouseEnhance handlers unregistered");
    }

    public InputEventHandleResult HandleKeyDown(KeyboardEventArgs args)
    {
        _findMouse.ObserveKey(args, down: true, _windowDrag.IsInteracting);
        if (args.IsSimulator)
            return InputEventHandleResult.None;

        var vk = (uint)(int)args.CurrentKey;
        var scanCode = vk is 0x12 or 0xA4 or 0xA5 or 0x5B or 0x5C ? MapScanCode(vk) : 0;
        var disposition = _windowDrag.HandleKeyDown(vk, scanCode, IsExtended(vk), args.IsSimulator);
        return ToResult(disposition);
    }

    public InputEventHandleResult HandleKeyUp(KeyboardEventArgs args)
    {
        _findMouse.ObserveKey(args, down: false, _windowDrag.IsInteracting);
        if (args.IsSimulator)
            return InputEventHandleResult.None;

        var disposition = _windowDrag.HandleKeyUp((uint)(int)args.CurrentKey, args.IsSimulator);
        return ToResult(disposition);
    }

    public InputEventHandleResult HandleDown(MouseEventArgs args)
    {
        if (args.ExtraInfo == ModifierKeyInjector.ReplayTag)
            return InputEventHandleResult.None;

        _findMouse.ObserveButton(args, down: true);
        var button = ToButton(args.CurrentKey);
        var point = new ScreenPoint((int)args.Position.X, (int)args.Position.Y);

        if (button == MouseButtonKind.Left && !args.IsSimulator)
            ObserveDesktopOrTaskbarClick(point);

        if (button == MouseButtonKind.None)
            return InputEventHandleResult.None;

        return ToResult(_windowDrag.HandleMouseDown(button, point, args.ExtraInfo));
    }

    public InputEventHandleResult HandleUp(MouseEventArgs args)
    {
        if (args.ExtraInfo == ModifierKeyInjector.ReplayTag)
            return InputEventHandleResult.None;

        _findMouse.ObserveButton(args, down: false);
        var button = ToButton(args.CurrentKey);
        if (button == MouseButtonKind.None)
            return InputEventHandleResult.None;

        var point = new ScreenPoint((int)args.Position.X, (int)args.Position.Y);
        return ToResult(_windowDrag.HandleMouseUp(button, point, args.ExtraInfo));
    }

    public InputEventHandleResult HandleMove(MouseEventArgs args)
    {
        if (args.ExtraInfo == CursorWrapNative.MoveTag)
            return InputEventHandleResult.None;

        var point = new ScreenPoint((int)args.Position.X, (int)args.Position.Y);
        var windowDragActive = _windowDrag.IsInteracting;
        _findMouse.ObserveMove(args, windowDragActive);
        var result = ToResult(_windowDrag.HandleMouseMove(point, args.ExtraInfo));

        if (_cursorWrap.MovementSettings is { } settings && _mouseHook is IInputHookDispatcher dispatcher)
        {
            var input = ReadCursorWrapInput(settings, windowDragActive || result != InputEventHandleResult.None,
                args.IsSimulator);
            if (_cursorWrap.ObserveMove(point, input) is { } movement)
                _ = MoveCursorAsync(dispatcher, movement);
        }

        return result;
    }

    private static CursorWrapInput ReadCursorWrapInput(CursorWrapSettings settings, bool windowDragActive,
        bool isSynthetic = false)
    {
        if (windowDragActive || isSynthetic)
            return new(WindowDragActive: windowDragActive, IsSynthetic: isSynthetic);

        return new(
            ControlHeld: settings.Activation == CursorWrapActivation.Control && GrabWindowNative.IsKeyDown(0x11),
            ShiftHeld: settings.Activation == CursorWrapActivation.Shift && GrabWindowNative.IsKeyDown(0x10),
            ButtonHeld: settings.DisableWhileDragging && (GrabWindowNative.IsKeyDown(0x01) ||
                GrabWindowNative.IsKeyDown(0x02) || GrabWindowNative.IsKeyDown(0x04) ||
                GrabWindowNative.IsKeyDown(0x05) || GrabWindowNative.IsKeyDown(0x06)));
    }

    private async Task MoveCursorAsync(IInputHookDispatcher dispatcher, CursorWrapMove move)
    {
        try
        {
            await dispatcher.DispatchAsync(() =>
            {
                if (_cursorWrap.MovementSettings is { } settings &&
                    _cursorWrap.TryExecuteMove(move, ReadCursorWrapInput(settings, _windowDrag.IsInteracting),
                        CursorWrapNative.TryMove))
                    _findMouse.ResetShake();
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // The host can stop its shared dispatcher while the move is queued.
        }
        catch (Exception error)
        {
            _logger.Warning(error, "CursorWrap could not move the cursor");
        }
    }

    private void OnCursorWrapStateChanged(object? sender, EventArgs args)
    {
        lock (_topologySync)
        {
            if (_cursorWrap.IsActive)
                _cursorWrapTopologyTimer?.Change(0, 1000);
            else
                _cursorWrapTopologyTimer?.Change(Timeout.Infinite, Timeout.Infinite);
        }
    }

    private async Task StopMonitorTimerAsync()
    {
        _cursorWrap.StateChanged -= OnCursorWrapStateChanged;
        Timer? timer;
        lock (_topologySync)
        {
            timer = _cursorWrapTopologyTimer;
            _cursorWrapTopologyTimer = null;
        }
        if (timer is not null)
            await timer.DisposeAsync().ConfigureAwait(false);
    }

    private void RefreshCursorWrapMonitors()
    {
        if (_cursorWrap.IsActive)
            _cursorWrap.UpdateMonitors(CursorWrapNative.ReadMonitors());
    }

    public InputEventHandleResult HandleDoubleClick(MouseEventArgs args) => InputEventHandleResult.None;

    public InputEventHandleResult HandleWheel(MouseEventArgs args)
    {
        _findMouse.ObserveWheel(args);
        bool volumeEnabled;
        MouseEnhanceModifier modifier;
        lock (_sync)
        {
            volumeEnabled = _volumeScrollEnabled;
            modifier = _activationModifier;
        }

        if (!volumeEnabled || _windowDrag.IsInteracting)
            return InputEventHandleResult.None;

        var absorbedModifier = _windowDrag.AbsorbedModifier;
        if (!_volumeScroll.TryHandleWheel(modifier, absorbedModifier, args.Delta))
            return InputEventHandleResult.None;

        if (absorbedModifier != 0)
            _windowDrag.MarkAbsorbedModifierConsumed();
        return Consumed;
    }

    private void ObserveDesktopOrTaskbarClick(ScreenPoint point)
    {
        bool desktopOn;
        bool taskbarOn;
        lock (_sync)
        {
            desktopOn = _desktopIconsEnabled;
            taskbarOn = _taskbarShowDesktopEnabled;
            if ((!desktopOn && !taskbarOn) || !_doubleClick.TryRegisterLeftDown(point))
                return;
        }

        // Never SendMessage into Explorer from this WH_MOUSE_LL callback.
        // Desktop: only class-walk here; defer hit-test + toggle. Do not swallow —
        // so icon double-clicks still open, empty area toggle runs after the hook returns.
        if (desktopOn && DesktopShellFeature.IsDesktopSurface(point))
        {
            DesktopShellFeature.ScheduleToggleDesktopIconsIfEmpty(point);
            return;
        }

        // A taskbar child may be an application button. Pass the original pair through
        // while the worker verifies that the point is actually on the background.
        if (taskbarOn && DesktopShellFeature.IsTaskbarArea(point))
            DesktopShellFeature.ScheduleToggleShowDesktop(point);
    }

    private static InputEventHandleResult ToResult(HookDisposition disposition) => disposition switch
    {
        HookDisposition.Swallow => Consumed,
        HookDisposition.PassWithoutChaining => InputEventHandleResult.Handled,
        _ => InputEventHandleResult.None
    };

    private static MouseButtonKind ToButton(MouseKey key) => key switch
    {
        MouseKey.Left => MouseButtonKind.Left,
        MouseKey.Right => MouseButtonKind.Right,
        _ => MouseButtonKind.None
    };

    private static IReadOnlyList<string> ParseExcludedLines(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return [];

        return text
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(static line => line.Length > 0)
            .ToArray();
    }

    private static uint MapScanCode(uint vk)
    {
        const uint mapVkToVsc = 0;
        return MapVirtualKeyW(vk, mapVkToVsc);
    }

    private static bool IsExtended(uint vk) =>
        vk is 0xA5 or 0x5C; // RMENU / RWIN commonly extended

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern uint MapVirtualKeyW(uint uCode, uint uMapType);
}
