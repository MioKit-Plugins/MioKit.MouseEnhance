using System.Text.Json;
using Avalonia.Threading;
using MioKit.Webview2.Core;
using MouseEnhance.Models;

namespace MouseEnhance.Services;

[JsService("MouseEnhanceSettings")]
internal sealed class MouseEnhanceSettingsJsService : IDisposable
{
    private readonly MouseEnhancePlugin _plugin;
    private readonly MouseEnhanceService _service;
    private readonly ExcludeAppPicker _picker;
    private readonly Window _owner;
    private bool _disposed;

    public MouseEnhanceSettingsJsService(MouseEnhancePlugin plugin, MouseEnhanceService service,
        ExcludeAppPicker picker, Window owner)
    {
        _plugin = plugin;
        _service = service;
        _picker = picker;
        _owner = owner;
        _service.WindowDragEnabledChanged += OnWindowDragEnabledChanged;
    }

    public event EventHandler<AppPickTarget>? PickTargetChanged;
    public event EventHandler<bool>? WindowDragEnabledChanged;

    private void OnWindowDragEnabledChanged(object? sender, EventArgs args)
    {
        if (WindowDragEnabledChanged is null)
            return;

        Dispatcher.UIThread.Post(() =>
        {
            if (!_disposed)
                WindowDragEnabledChanged?.Invoke(this, _service.IsWindowDragEnabled);
        });
    }

    void IDisposable.Dispose()
    {
        _disposed = true;
        _service.WindowDragEnabledChanged -= OnWindowDragEnabledChanged;
    }

    public MouseEnhanceSettingsSnapshot Load() => _service.WithSettingsLock(ReadSnapshot);

    private MouseEnhanceSettingsSnapshot ReadSnapshot() => new(
        _service.IsWindowDragEnabled,
        _plugin.GetVolumeScrollEnabled() != false,
        _plugin.GetDesktopIconsToggleEnabled() == true,
        _plugin.GetTaskbarShowDesktopEnabled() == true,
        _plugin.GetActivationModifier() == MouseEnhanceModifier.Win ? "win" : "alt",
        _plugin.GetRightClickResizeEnabled() != false,
        _plugin.GetPreventAltWindowMenu() != false,
        _plugin.GetExcludedApps() ?? string.Empty,
        _plugin.GetModifierExcludedApps() ?? string.Empty);

    public MouseEnhanceSettingsSnapshot Save(string field, string valueJson)
    {
        using var document = ParseValue(valueJson);
        return _service.WithSettingsLock(() => SaveValue(field, document.RootElement));
    }

    private MouseEnhanceSettingsSnapshot SaveValue(string field, JsonElement value)
    {
        switch (field)
        {
            case "windowDragEnabled":
                if (ReadBoolean(value))
                    _service.EnableWindowDrag();
                else
                    _service.DisableWindowDrag();
                return ReadSnapshot();
            case "volumeScrollEnabled":
                _plugin.SetVolumeScrollEnabled(ReadBoolean(value));
                break;
            case "desktopIconsToggleEnabled":
                _plugin.SetDesktopIconsToggleEnabled(ReadBoolean(value));
                break;
            case "taskbarShowDesktopEnabled":
                _plugin.SetTaskbarShowDesktopEnabled(ReadBoolean(value));
                break;
            case "activationModifier":
                _plugin.SetActivationModifier(ReadModifier(value));
                break;
            case "rightClickResizeEnabled":
                _plugin.SetRightClickResizeEnabled(ReadBoolean(value));
                break;
            case "preventAltWindowMenu":
                _plugin.SetPreventAltWindowMenu(ReadBoolean(value));
                break;
            default:
                throw new ArgumentException("未知的鼠标增强设置。", nameof(field));
        }

        _service.ReloadSettingsFromPlugin();
        return ReadSnapshot();
    }

    public MouseEnhanceSettingsSnapshot ApplyExclusions(string? excludedApps, string? modifierExcludedApps)
    {
        var excluded = NormalizeLines(excludedApps);
        var modifierExcluded = NormalizeLines(modifierExcludedApps);

        return _service.WithSettingsLock(() =>
        {
            _plugin.SetExcludedApps(excluded);
            _plugin.SetModifierExcludedApps(modifierExcluded);
            _service.ReloadSettingsFromPlugin();
            return ReadSnapshot();
        });
    }

    public Task<string?> PickApplication(int requestId) => _picker.PickAsync(_owner, requestId, process =>
        PickTargetChanged?.Invoke(this, new AppPickTarget(requestId, process)));

    public void CancelPick(int requestId) => _picker.Cancel(requestId);

    private static JsonDocument ParseValue(string? valueJson)
    {
        if (valueJson is null || valueJson.Length > 32)
            throw InvalidValue();

        try
        {
            return JsonDocument.Parse(valueJson);
        }
        catch (JsonException)
        {
            throw InvalidValue();
        }
    }

    private static bool ReadBoolean(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        _ => throw InvalidValue()
    };

    private static MouseEnhanceModifier ReadModifier(JsonElement value) =>
        (value.ValueKind == JsonValueKind.String ? value.GetString() : null) switch
        {
            "alt" => MouseEnhanceModifier.Alt,
            "win" => MouseEnhanceModifier.Win,
            _ => throw InvalidValue()
        };

    private static string NormalizeLines(string? text) => string.Join(
        Environment.NewLine,
        (text ?? string.Empty).Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

    private static ArgumentException InvalidValue() => new("鼠标增强设置值的格式有误。");
}

internal sealed record AppPickTarget(int RequestId, string? Process);

internal sealed record MouseEnhanceSettingsSnapshot(
    bool WindowDragEnabled,
    bool VolumeScrollEnabled,
    bool DesktopIconsToggleEnabled,
    bool TaskbarShowDesktopEnabled,
    string ActivationModifier,
    bool RightClickResizeEnabled,
    bool PreventAltWindowMenu,
    string ExcludedApps,
    string ModifierExcludedApps);
