---
name: miokit-mouse-enhance-hooks
description: 在 MioKit.MouseEnhance 仓库中实现或排查鼠标 Hook、输入监听生命周期和寻找鼠标手势时使用。记录本插件使用独立鼠标 Hook 的约定。
---

# MioKit.MouseEnhance 输入 Hook

- 本插件可以自行实现和持有 Windows 鼠标 Hook，允许独立于宿主 `IMouseHook` 工作。此约定仅适用于本仓库的鼠标 Hook。键盘输入沿用宿主 `IKeyboardHook`。
- 采用独立鼠标 Hook 时，由插件管理其安装、消息线程和卸载。通过宿主 Hook 注册处理器时，插件卸载只注销自身的处理器。
- 排查「寻找鼠标」时，沿设置更新追踪到 `FindMouseController`。共享 Hook 可能只把按下事件分发给插件，遗漏松开会让两种手势一起误判鼠标仍被按住。验证启动时关闭、运行一段时间后首次启用，以及关闭后重新启用。
