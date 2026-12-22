using System.Runtime.InteropServices;
using LLMTray.Core.Settings;

namespace LLMTray.App.Interop;

/// <summary>
/// The screens' work areas, in the screen's pixels (what AppWindow positions
/// use), from Win32. Not DisplayArea.FindAll(): on some PCs C#/WinRT can't
/// make a list of its result, and the exception, thrown while a window was
/// being made at start, ended the app before it showed anything.
/// </summary>
static class Monitors
{
    public static List<WindowPlace.Area> WorkAreas()
    {
        var areas = new List<WindowPlace.Area>();
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (monitor, _, _, _) =>
        {
            var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
            if (GetMonitorInfo(monitor, ref info))
            {
                var work = info.Work;
                areas.Add(new WindowPlace.Area(work.Left, work.Top, work.Right - work.Left, work.Bottom - work.Top));
            }
            return true;
        }, IntPtr.Zero);
        return areas;
    }

    delegate bool MonitorEnumProc(IntPtr monitor, IntPtr hdc, IntPtr rect, IntPtr data);

    [StructLayout(LayoutKind.Sequential)]
    struct Rect
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct MonitorInfo
    {
        public int Size;
        public Rect Monitor;
        public Rect Work;
        public uint Flags;
    }

    [DllImport("user32.dll")]
    static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr clip, MonitorEnumProc callback, IntPtr data);

    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW")]
    static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);
}
