using System.Runtime.InteropServices;
using MouseEnhance.Models;

namespace MouseEnhance.Services.Features;

/// <summary>Runs on an MTA worker. Windows 11 buttons can share the background HWND.</summary>
internal static class TaskbarHitTest
{
    private const int ControlTypeProperty = 30003;
    private const int ClassNameProperty = 30012;
    private const int Pane = 50033;
    private const int ToolBar = 50021;

    public static bool IsBackground(ScreenPoint point)
    {
        IUIAutomation? automation = null;
        IUIAutomationElement? element = null;
        try
        {
            automation = (IUIAutomation)new CUIAutomation();
            element = automation.ElementFromPoint(new Point(point.X, point.Y));
            return element?.GetCurrentPropertyValue(ControlTypeProperty) is int type &&
                   element.GetCurrentPropertyValue(ClassNameProperty) is string name &&
                   IsBackgroundElement(type, name);
        }
        catch (COMException)
        {
            return false;
        }
        finally
        {
            if (element is not null)
                Marshal.ReleaseComObject(element);
            if (automation is not null)
                Marshal.ReleaseComObject(automation);
        }
    }

    // Fail closed on unknown controls, including notification-area panes and buttons.
    internal static bool IsBackgroundElement(int controlType, string className) => className switch
    {
        "Taskbar.TaskbarFrameAutomationPeer" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd" => controlType == Pane,
        "MSTaskSwWClass" or "MSTaskListWClass" or "ReBarWindow32" => controlType is Pane or ToolBar,
        _ => false
    };

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct Point(int x, int y)
    {
        public readonly int X = x;
        public readonly int Y = y;
    }

    [ComImport, Guid("FF48DBA4-60EF-4201-AA87-54103EEF594E")]
    private class CUIAutomation;

    // UIAutomationClient.h, in vtable order. Only these two methods are called.
    [ComImport, Guid("30CBE57D-D9D0-452A-AB13-7AC5AC4825EE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IUIAutomation
    {
        void CompareElements();
        void CompareRuntimeIds();
        void GetRootElement();
        void ElementFromHandle();
        IUIAutomationElement ElementFromPoint(Point point);
    }

    [ComImport, Guid("D22108AA-8AC5-49A5-837B-37BBB3D7591E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IUIAutomationElement
    {
        void SetFocus();
        void GetRuntimeId();
        void FindFirst();
        void FindAll();
        void FindFirstBuildCache();
        void FindAllBuildCache();
        void BuildUpdatedCache();
        [return: MarshalAs(UnmanagedType.Struct)]
        object GetCurrentPropertyValue(int propertyId);
    }
}
