namespace MDViewer.Services;

internal static partial class NativeMethods
{
    // Tells Explorer that file associations changed (SHCNE_ASSOCCHANGED).
    [System.Runtime.InteropServices.LibraryImport("shell32.dll")]
    internal static partial void SHChangeNotify(int wEventId, int uFlags, IntPtr dwItem1, IntPtr dwItem2);

    // Natural ("file2" < "file10") ordering, as used by Windows Explorer.
    [System.Runtime.InteropServices.LibraryImport("shlwapi.dll",
        StringMarshalling = System.Runtime.InteropServices.StringMarshalling.Utf16)]
    internal static partial int StrCmpLogicalW(string psz1, string psz2);

    // Window attributes such as the dark title bar (DWMWA_USE_IMMERSIVE_DARK_MODE).
    [System.Runtime.InteropServices.LibraryImport("dwmapi.dll")]
    internal static partial int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    // Work area of the monitor under the cursor, for the startup placement of
    // the main window (the monitor WPF's CenterScreen would have used).
    internal const uint MONITOR_DEFAULTTONEAREST = 2;

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    internal struct POINT { public int X; public int Y; }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    internal struct RECT { public int Left; public int Top; public int Right; public int Bottom; }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    internal struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    [System.Runtime.InteropServices.LibraryImport("user32.dll")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    internal static partial bool GetCursorPos(out POINT point);

    [System.Runtime.InteropServices.LibraryImport("user32.dll")]
    internal static partial IntPtr MonitorFromPoint(POINT point, uint flags);

    [System.Runtime.InteropServices.LibraryImport("user32.dll", EntryPoint = "GetMonitorInfoW")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    internal static partial bool GetMonitorInfo(IntPtr monitor, ref MONITORINFO info);
}
