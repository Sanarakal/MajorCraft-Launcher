using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace MajorCraftLauncher.Core
{
    /// <summary>
    /// Native Windows 11 DWM & Win32 integration for WPF WindowChrome (AllowsTransparency=False):
    /// - Immersive Dark Mode + Rounded Corners + Branded Border Color + Mica Alt (Build >= 22621)
    /// - Accurate multi-monitor/mixed-DPI Maximize bounds via WM_GETMINMAXINFO (never clips behind taskbar)
    /// - Native Windows 11 Snap Layouts flyout on custom Maximize button via WM_NCHITTEST -> HTMAXBUTTON
    /// </summary>
    public sealed class NativeWindowHelper
    {
        private const int WM_GETMINMAXINFO = 0x0024;
        private const int WM_NCHITTEST = 0x0084;
        private const int WM_NCLBUTTONDOWN = 0x00A1;
        private const int WM_NCLBUTTONUP = 0x00A2;
        private const int WM_NCMOUSELEAVE = 0x02A2;
        private const int WM_CANCELMODE = 0x001F;
        private const int WM_CAPTURECHANGED = 0x0215;
        private const int HTMAXBUTTON = 9;

        private const uint DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
        private const uint DWMWA_WINDOW_CORNER_PREFERENCE = 33;
        private const uint DWMWA_BORDER_COLOR = 34;
        private const uint DWMWA_SYSTEMBACKDROP_TYPE = 38;

        private const int DWMWCP_ROUND = 2;
        private const int DWMSBT_TABBEDWINDOW = 4; // Mica Alt

        private readonly Window window;
        private readonly Func<FrameworkElement> getMaximizeButton;
        private readonly Action toggleMaximize;
        private HwndSource attachedSource;
        private bool isWin11;
        private bool snapHoverPressed;

        public bool IsMicaActive { get; private set; }

        public NativeWindowHelper(Window window, Func<FrameworkElement> getMaximizeButton, Action toggleMaximize)
        {
            this.window = window;
            this.getMaximizeButton = getMaximizeButton;
            this.toggleMaximize = toggleMaximize;
        }

        public void Attach()
        {
            var helper = new WindowInteropHelper(window);
            IntPtr hwnd = helper.Handle;
            if (hwnd == IntPtr.Zero) return;

            var hwndSource = HwndSource.FromHwnd(hwnd);
            if (hwndSource != null)
            {
                attachedSource = hwndSource;
                hwndSource.AddHook(WndProc);
                window.Closed += OnWindowClosed;
            }

            try
            {
                int dark = 1;
                DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));

                isWin11 = IsWindows11OrNewer(out int build);
                if (isWin11)
                {
                    int round = DWMWCP_ROUND;
                    DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref round, sizeof(int));

                    // Subtle violet-slate DWM border tint (#3B2A5A in COLORREF 0x00BBGGRR)
                    int borderColor = 0x005A2A3B;
                    DwmSetWindowAttribute(hwnd, DWMWA_BORDER_COLOR, ref borderColor, sizeof(int));

                    if (build >= 22621 && hwndSource?.CompositionTarget != null)
                    {
                        hwndSource.CompositionTarget.BackgroundColor = Colors.Transparent;
                        var margins = new MARGINS { Left = -1, Right = -1, Top = -1, Bottom = -1 };
                        DwmExtendFrameIntoClientArea(hwnd, ref margins);

                        int backdrop = DWMSBT_TABBEDWINDOW;
                        int hr = DwmSetWindowAttribute(hwnd, DWMWA_SYSTEMBACKDROP_TYPE, ref backdrop, sizeof(int));
                        IsMicaActive = (hr == 0);
                    }
                }
            }
            catch
            {
                IsMicaActive = false;
            }
        }

        private void OnWindowClosed(object sender, EventArgs e)
        {
            window.Closed -= OnWindowClosed;
            if (attachedSource != null)
            {
                try { attachedSource.RemoveHook(WndProc); } catch { }
                attachedSource = null;
            }
        }

        private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == WM_GETMINMAXINFO)
            {
                HandleGetMinMaxInfo(hwnd, lParam);
                handled = true;
                return IntPtr.Zero;
            }

            if (isWin11)
            {
                if (msg == WM_NCHITTEST && IsPointOverMaximizeButton(lParam))
                {
                    handled = true;
                    return new IntPtr(HTMAXBUTTON);
                }

                if (msg == WM_NCLBUTTONDOWN && wParam.ToInt32() == HTMAXBUTTON)
                {
                    snapHoverPressed = true;
                    handled = true;
                    return IntPtr.Zero;
                }

                if (msg == WM_NCLBUTTONUP && wParam.ToInt32() == HTMAXBUTTON && snapHoverPressed)
                {
                    snapHoverPressed = false;
                    toggleMaximize?.Invoke();
                    handled = true;
                    return IntPtr.Zero;
                }

                if (msg == WM_NCMOUSELEAVE || msg == WM_CANCELMODE || msg == WM_CAPTURECHANGED)
                {
                    snapHoverPressed = false;
                }
            }

            return IntPtr.Zero;
        }

        private bool IsPointOverMaximizeButton(IntPtr lParam)
        {
            try
            {
                var btn = getMaximizeButton?.Invoke();
                if (btn == null || !btn.IsVisible || btn.ActualWidth <= 0 || btn.ActualHeight <= 0)
                    return false;

                int rawX = (short)(lParam.ToInt64() & 0xFFFF);
                int rawY = (short)((lParam.ToInt64() >> 16) & 0xFFFF);
                Point topLeft = btn.PointToScreen(new Point(0, 0));
                Point bottomRight = btn.PointToScreen(new Point(btn.ActualWidth, btn.ActualHeight));
                return rawX >= topLeft.X && rawX <= bottomRight.X && rawY >= topLeft.Y && rawY <= bottomRight.Y;
            }
            catch
            {
                return false;
            }
        }

        private void HandleGetMinMaxInfo(IntPtr hwnd, IntPtr lParam)
        {
            var mmi = Marshal.PtrToStructure<MINMAXINFO>(lParam);
            IntPtr hMonitor = MonitorFromWindow(hwnd, 0x00000002); // MONITOR_DEFAULTTONEAREST
            if (hMonitor != IntPtr.Zero)
            {
                var info = new MONITORINFO { cbSize = Marshal.SizeOf(typeof(MONITORINFO)) };
                if (GetMonitorInfo(hMonitor, ref info))
                {
                    RECT work = info.rcWork;
                    RECT mon = info.rcMonitor;
                    mmi.ptMaxPosition.X = Math.Abs(work.Left - mon.Left);
                    mmi.ptMaxPosition.Y = Math.Abs(work.Top - mon.Top);
                    mmi.ptMaxSize.X = Math.Abs(work.Right - work.Left);
                    mmi.ptMaxSize.Y = Math.Abs(work.Bottom - work.Top);
                    if (mmi.ptMaxTrackSize.X > 0 && mmi.ptMaxTrackSize.X < mmi.ptMaxSize.X)
                        mmi.ptMaxTrackSize.X = mmi.ptMaxSize.X;
                    if (mmi.ptMaxTrackSize.Y > 0 && mmi.ptMaxTrackSize.Y < mmi.ptMaxSize.Y)
                        mmi.ptMaxTrackSize.Y = mmi.ptMaxSize.Y;

                    // Respect WPF MinWidth / MinHeight scaled to monitor DPI
                    var source = PresentationSource.FromVisual(window);
                    double dpiX = source?.CompositionTarget?.TransformToDevice.M11 ?? 1.0;
                    double dpiY = source?.CompositionTarget?.TransformToDevice.M22 ?? 1.0;
                    if (window.MinWidth > 0)
                        mmi.ptMinTrackSize.X = (int)Math.Ceiling(window.MinWidth * dpiX);
                    if (window.MinHeight > 0)
                        mmi.ptMinTrackSize.Y = (int)Math.Ceiling(window.MinHeight * dpiY);
                }
            }
            Marshal.StructureToPtr(mmi, lParam, true);
        }

        public static bool IsWindows11OrNewer(out int buildNumber)
        {
            buildNumber = 0;
            try
            {
                var info = new RTL_OSVERSIONINFOW { dwOSVersionInfoSize = (uint)Marshal.SizeOf(typeof(RTL_OSVERSIONINFOW)) };
                if (RtlGetVersion(ref info) == 0)
                {
                    buildNumber = (int)info.dwBuildNumber;
                    return info.dwMajorVersion >= 10 && info.dwBuildNumber >= 22000;
                }
            }
            catch { }
            buildNumber = Environment.OSVersion.Version.Build;
            return Environment.OSVersion.Version.Major >= 10 && buildNumber >= 22000;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MARGINS { public int Left, Right, Top, Bottom; }

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT { public int X, Y; }

        [StructLayout(LayoutKind.Sequential)]
        private struct MINMAXINFO
        {
            public POINT ptReserved;
            public POINT ptMaxSize;
            public POINT ptMaxPosition;
            public POINT ptMinTrackSize;
            public POINT ptMaxTrackSize;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT { public int Left, Top, Right, Bottom; }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
        private struct MONITORINFO
        {
            public int cbSize;
            public RECT rcMonitor;
            public RECT rcWork;
            public uint dwFlags;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct RTL_OSVERSIONINFOW
        {
            public uint dwOSVersionInfoSize;
            public uint dwMajorVersion;
            public uint dwMinorVersion;
            public uint dwBuildNumber;
            public uint dwPlatformId;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
            public string szCSDVersion;
        }

        [DllImport("dwmapi.dll", PreserveSig = true)]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, uint attr, ref int attrValue, int attrSize);

        [DllImport("dwmapi.dll", PreserveSig = true)]
        private static extern int DwmExtendFrameIntoClientArea(IntPtr hwnd, ref MARGINS pMarInset);

        [DllImport("user32.dll")]
        private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

        [DllImport("ntdll.dll", ExactSpelling = true)]
        private static extern int RtlGetVersion(ref RTL_OSVERSIONINFOW lpVersionInformation);
    }
}
