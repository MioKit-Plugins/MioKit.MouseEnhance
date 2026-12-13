using Avalonia.Threading;
using MouseEnhance.Models;
using MouseEnhance.Services.Features;
using Serilog;

namespace MouseEnhance.Services;

internal sealed class FindMouseController(FindMouseSpotlight spotlight, ILogger logger)
{
    private readonly FindMouseGestures _gestures = new();
    private readonly object _sync = new();
    private FindMouseSettings _settings = new();
    private bool _running;
    private bool _showRequested;
    private long _presentationVersion;

    public void Start(FindMouseSettings settings)
    {
        lock (_sync)
        {
            _settings = settings;
            ResetInputState(settings.Enabled);
            _running = true;
        }
    }

    public async Task StopAsync()
    {
        long version;
        lock (_sync)
        {
            _running = false;
            _showRequested = false;
            version = ++_presentationVersion;
            _gestures.Reset();
        }

        if (Dispatcher.UIThread.CheckAccess())
            HideIfCurrent(version);
        else
            await Dispatcher.UIThread.InvokeAsync(() => HideIfCurrent(version));
    }

    public void UpdateSettings(FindMouseSettings settings)
    {
        lock (_sync)
        {
            if (_settings.Enabled != settings.Enabled)
                ResetInputState(_running && settings.Enabled);
            else if (_settings.DoubleCtrlEnabled != settings.DoubleCtrlEnabled ||
                _settings.ShakeEnabled != settings.ShakeEnabled ||
                _settings.ShakeThreshold != settings.ShakeThreshold)
                _gestures.ResetSequences();

            if (_settings.Enabled && !settings.Enabled)
                DismissLocked();

            _settings = settings;
        }
    }

    public async Task<FindMouseSettings> PreviewAsync()
    {
        long version;
        lock (_sync)
        {
            if (!_running)
                throw new InvalidOperationException("鼠标增强插件尚未启动。");

            _showRequested = true;
            version = ++_presentationVersion;
        }

        return await Dispatcher.UIThread.InvokeAsync(() => ShowIfCurrent(version));
    }

    public void ObserveKey(KeyboardEventArgs args, bool down, bool windowDragActive)
    {
        if (args.IsSimulator)
            return;

        var key = (int)args.CurrentKey;
        var now = Environment.TickCount64;
        lock (_sync)
        {
            if (!_running)
                return;

            if (down && key == 0x1b)
                DismissLocked();
            if (!_settings.Enabled)
                return;

            var enabled = _settings.DoubleCtrlEnabled && !windowDragActive;
            if (down)
            {
                if (enabled)
                    _gestures.ForgetReleasedMouseButtons(GrabWindowNative.IsKeyDown);
                _gestures.KeyDown(key, now, enabled);
            }
            else if (_gestures.KeyUp(key, now, enabled))
            {
                RequestShowLocked();
            }
        }
    }

    public void ObserveButton(MouseEventArgs args, bool down)
    {
        if (args.IsSimulator)
            return;

        var button = args.CurrentKey switch
        {
            MouseKey.Left => 0,
            MouseKey.Right => 1,
            MouseKey.Middle => 2,
            MouseKey.XButton1 => 3,
            MouseKey.XButton2 => 4,
            _ => -1
        };
        if (button < 0)
            return;

        lock (_sync)
        {
            if (!_running)
                return;

            if (_settings.Enabled)
                _gestures.SetMouseButton(button, down);
            if (down)
                DismissLocked();
        }
    }

    public void ObserveWheel(MouseEventArgs args)
    {
        if (!args.IsSimulator && args.Delta != 0)
            _gestures.CancelCtrlTap();
    }

    public void ObserveMove(MouseEventArgs args, bool windowDragActive)
    {
        if (args.IsSimulator)
            return;

        lock (_sync)
        {
            if (!_running || !_settings.Enabled || !_settings.ShakeEnabled)
                return;
            if (windowDragActive)
            {
                _gestures.ResetShake();
                return;
            }

            _gestures.ForgetReleasedMouseButtons(GrabWindowNative.IsKeyDown);
            var point = args.Position;
            if (_gestures.MouseMove((int)point.X, (int)point.Y, Environment.TickCount64,
                    _settings.ShakeThreshold, enabled: true))
                RequestShowLocked();
        }
    }

    public void ResetShake() => _gestures.ResetShake();

    private void ResetInputState(bool enabled)
    {
        // A shared handler can miss a release. Start each enabled session with current input state.
        if (enabled)
            _gestures.ResetHeldInputs(GrabWindowNative.IsKeyDown);
        else
            _gestures.Reset();
    }

    private void RequestShowLocked()
    {
        _showRequested = true;
        var version = ++_presentationVersion;
        Dispatcher.UIThread.Post(() =>
        {
            try { ShowIfCurrent(version); }
            catch (Exception error) { logger.Warning(error, "Could not show Find Mouse spotlight"); }
        });
    }

    private void DismissLocked()
    {
        if (!_showRequested)
            return;

        _showRequested = false;
        var version = ++_presentationVersion;
        Dispatcher.UIThread.Post(() => HideIfCurrent(version));
    }

    private FindMouseSettings ShowIfCurrent(long version)
    {
        FindMouseSettings settings;
        lock (_sync)
        {
            settings = _settings;
            if (!_running || version != _presentationVersion)
                return settings;
        }

        spotlight.Show(settings);
        return settings;
    }

    private void HideIfCurrent(long version)
    {
        lock (_sync)
        {
            if (version != _presentationVersion)
                return;
        }

        spotlight.Hide();
    }
}
