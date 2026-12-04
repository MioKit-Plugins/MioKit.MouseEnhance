using Avalonia.Threading;
using MouseEnhance.Models;

namespace MouseEnhance.Services;

internal sealed class ExcludeAppPicker
{
    private const int Escape = 0x1B;
    private Window? _owner;
    private nint _ownerHandle;
    private DispatcherTimer? _timer;
    private TaskCompletionSource<string?>? _completion;
    private int _requestId;
    private Action<string?>? _reportTarget;
    private ScreenPoint _origin;
    private int _buttonVirtualKey;
    private bool _hasDragged;
    private nint _targetHandle;
    private string? _targetProcess;

    public Task<string?> PickAsync(Window owner, int requestId, Action<string?> reportTarget) => Dispatcher.UIThread.CheckAccess()
        ? BeginPick(owner, requestId, reportTarget)
        : Dispatcher.UIThread.InvokeAsync(() => BeginPick(owner, requestId, reportTarget));

    public void Cancel(int? requestId = null)
    {
        void CancelCurrent()
        {
            if (requestId is null || _requestId == requestId)
                Complete(null);
        }

        if (Dispatcher.UIThread.CheckAccess())
            CancelCurrent();
        else
            Dispatcher.UIThread.Post(CancelCurrent);
    }

    private Task<string?> BeginPick(Window owner, int requestId, Action<string?> reportTarget)
    {
        var handle = owner.TryGetPlatformHandle()?.Handle ?? 0;
        var button = GrabWindowNative.PrimaryMouseButtonVirtualKey;
        if (_completion is not null || !owner.IsVisible || handle == 0 || !GrabWindowNative.IsKeyDown(button) ||
            !GrabWindowNative.TryGetCursorPosition(out var x, out var y))
        {
            return Task.FromResult<string?>(null);
        }

        _owner = owner;
        _ownerHandle = handle;
        _origin = new ScreenPoint(x, y);
        _buttonVirtualKey = button;
        _hasDragged = false;
        var completion = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _completion = completion;
        _requestId = requestId;
        _reportTarget = reportTarget;
        _owner.Closed += OnOwnerClosed;
        _timer = new DispatcherTimer(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(16) };
        _timer.Tick += OnTick;
        _timer.Start();
        return completion.Task;
    }

    private void OnTick(object? sender, EventArgs args)
    {
        try
        {
            Poll();
        }
        catch (Exception exception)
        {
            Complete(null, exception);
        }
    }

    private void Poll()
    {
        if (_owner is not { IsVisible: true } || !GrabWindowNative.IsWindow(_ownerHandle) ||
            GrabWindowNative.IsKeyDown(Escape) || !GrabWindowNative.TryGetCursorPosition(out var x, out var y))
        {
            Complete(null);
            return;
        }

        var released = !GrabWindowNative.IsKeyDown(_buttonVirtualKey);
        _hasDragged = _hasDragged || Math.Abs(x - _origin.X) >= GrabWindowNative.DragThresholdX ||
                      Math.Abs(y - _origin.Y) >= GrabWindowNative.DragThresholdY;
        if (!_hasDragged)
        {
            if (released)
                Complete(null);
            return;
        }

        // In a remote session the drag feature prefers the foreground application, which
        // is the settings window during an exclusion pick. Here we need the window under the pointer.
        var handle = GrabWindowNative.ResolveTargetWindow(new ScreenPoint(x, y), preferRemoteForeground: false);
        if (handle == 0 || handle == _ownerHandle ||
            !GrabWindowNative.TryGetWindowRect(handle, out var bounds) || bounds.Width <= 0 || bounds.Height <= 0)
        {
            if (released)
                Complete(null);
            else
                SetTarget(0);
            return;
        }

        if (released)
        {
            var process = GrabWindowNative.GetProcessFileName(handle);
            Complete(string.IsNullOrWhiteSpace(process) ? null : process);
            return;
        }

        SetTarget(handle);
    }

    private void SetTarget(nint handle)
    {
        if (_targetHandle == handle)
            return;

        _targetHandle = handle;
        var process = handle == 0 ? null : GrabWindowNative.GetProcessFileName(handle);
        if (string.IsNullOrWhiteSpace(process))
            process = null;
        if (_targetProcess == process)
            return;

        _targetProcess = process;
        _reportTarget!(process);
    }

    private void OnOwnerClosed(object? sender, EventArgs args) => Complete(null);

    private void Complete(string? process, Exception? error = null)
    {
        var completion = _completion;
        if (completion is null)
            return;

        _completion = null;
        _timer!.Stop();
        _timer.Tick -= OnTick;
        _timer = null;
        _owner!.Closed -= OnOwnerClosed;
        _owner = null;
        _ownerHandle = 0;
        _targetHandle = 0;
        _targetProcess = null;
        _reportTarget = null;

        if (error is null)
            completion.SetResult(process);
        else
            completion.SetException(error);
    }
}
