using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;

namespace McloudClient.Services;

/// <summary>
/// 系统托盘（纯 Win32）。专用 STA 线程持有消息窗口与消息循环，
/// Shell_NotifyIcon 回调与 TrackPopupMenu 均在该线程执行，满足
/// "菜单窗口须由调用线程创建且线程有消息泵" 的 Win32 约束。
/// </summary>
public sealed class TrayService : IDisposable
{
    private const int WM_TRAYICON = 0x8001;
    private const int WM_RBUTTONUP = 0x0205;
    private const int WM_LBUTTONDBLCLK = 0x0203;
    private const int WM_DESTROY = 0x0002;
    private const int WM_NULL = 0x0000;

    private const uint NIF_MESSAGE = 0x01, NIF_ICON = 0x02, NIF_TIP = 0x04;
    private const uint NIM_ADD = 0x00, NIM_DELETE = 0x02;
    private const uint MF_STRING = 0x00, MF_SEPARATOR = 0x800;
    private const uint TPM_RETURNCMD = 0x0100, TPM_NONOTIFY = 0x0080;
    private const uint IMAGE_ICON = 1, LR_LOADFROMFILE = 0x10, LR_DEFAULTSIZE = 0x40;

    private const int CmdShow = 1, CmdProxy = 2, CmdExit = 3;

    private Window? _window;
    private Thread? _thread;
    private IntPtr _msgHwnd;
    private IntPtr _icon;
    private NOTIFYICONDATA _nid;
    private WndProc? _wndProc; // 保持引用，防止回调被 GC 回收

    public void Initialize(Window window)
    {
        _window = window;
        _thread = new Thread(TrayThreadMain) { IsBackground = true, Name = "McloudTray" };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
    }

    private void TrayThreadMain()
    {
        _wndProc = HandleMessage;
        var wc = new WNDCLASS
        {
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProc),
            hInstance = GetModuleHandle(null),
            lpszClassName = "McloudTrayMsg",
        };
        RegisterClass(ref wc);
        _msgHwnd = CreateWindowEx(0, "McloudTrayMsg", "", 0, 0, 0, 0, 0, HWND_MESSAGE, IntPtr.Zero, wc.hInstance, IntPtr.Zero);

        _icon = LoadImage(IntPtr.Zero, IconPath(), IMAGE_ICON, 0, 0, LR_LOADFROMFILE | LR_DEFAULTSIZE);
        if (_icon == IntPtr.Zero) _icon = LoadIcon(IntPtr.Zero, (IntPtr)32512); // IDI_APPLICATION

        _nid = new NOTIFYICONDATA
        {
            cbSize = Marshal.SizeOf<NOTIFYICONDATA>(),
            hWnd = _msgHwnd,
            uID = 1,
            uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP,
            uCallbackMessage = WM_TRAYICON,
            hIcon = _icon,
            szTip = "McloudClient",
        };
        Shell_NotifyIcon(NIM_ADD, ref _nid);

        while (GetMessage(out var msg, IntPtr.Zero, 0, 0) > 0)
        {
            TranslateMessage(ref msg);
            DispatchMessage(ref msg);
        }
    }

    private IntPtr HandleMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        switch (msg)
        {
            case WM_TRAYICON:
                switch ((int)(lParam.ToInt64() & 0xFFFF))
                {
                    case WM_RBUTTONUP: ShowContextMenu(); break;
                    case WM_LBUTTONDBLCLK: ShowWindow(); break;
                }
                return IntPtr.Zero;
            case WM_DESTROY:
                PostQuitMessage(0);
                return IntPtr.Zero;
            default:
                return DefWindowProc(hWnd, msg, wParam, lParam);
        }
    }

    private void ShowContextMenu()
    {
        var menu = CreatePopupMenu();
        AppendMenu(menu, MF_STRING, CmdShow, "显示主界面");
        AppendMenu(menu, MF_STRING, CmdProxy, SystemProxy.IsEnabled ? "关闭系统代理" : "开启系统代理");
        AppendMenu(menu, MF_SEPARATOR, 0, null);
        AppendMenu(menu, MF_STRING, CmdExit, "退出");

        GetCursorPos(out var pt);
        SetForegroundWindow(_msgHwnd);
        var cmd = TrackPopupMenu(menu, TPM_RETURNCMD | TPM_NONOTIFY, pt.X, pt.Y, 0, _msgHwnd, IntPtr.Zero);
        PostMessage(_msgHwnd, WM_NULL, IntPtr.Zero, IntPtr.Zero); // 修复菜单不消失的 Win32 已知问题
        DestroyMenu(menu);

        switch (cmd)
        {
            case CmdShow: ShowWindow(); break;
            case CmdProxy: ToggleProxy(); break;
            case CmdExit: ExitApp(); break;
        }
    }

    private void ShowWindow() =>
        _window?.DispatcherQueue.TryEnqueue(() =>
        {
            _window.AppWindow.Show();
            _window.Activate();
        });

    private static void ToggleProxy()
    {
        if (SystemProxy.IsEnabled) SystemProxy.Disable();
        else SystemProxy.Enable("127.0.0.1:1080");
    }

    private void ExitApp()
    {
        SystemProxy.Disable();
        RemoveIcon();
        App.ShutdownKernel();
        Environment.Exit(0);
    }

    public void Dispose()
    {
        RemoveIcon();
        if (_msgHwnd != IntPtr.Zero)
        {
            PostMessage(_msgHwnd, WM_DESTROY, IntPtr.Zero, IntPtr.Zero);
            _msgHwnd = IntPtr.Zero;
        }
    }

    private void RemoveIcon()
    {
        if (_nid.hWnd != IntPtr.Zero)
        {
            Shell_NotifyIcon(NIM_DELETE, ref _nid);
            _nid.hWnd = IntPtr.Zero;
        }
    }

    private static string IconPath() => Path.Combine(AppContext.BaseDirectory, "Assets", "icon.ico");

    private static readonly IntPtr HWND_MESSAGE = new(-3);

    private delegate IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATA
    {
        public int cbSize; public IntPtr hWnd; public uint uID; public uint uFlags;
        public uint uCallbackMessage; public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szTip;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASS
    {
        public uint style; public IntPtr lpfnWndProc; public int cbClsExtra; public int cbWndExtra;
        public IntPtr hInstance; public IntPtr hIcon; public IntPtr hCursor; public IntPtr hbrBackground;
        public string? lpszMenuName; public string lpszClassName;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG { public IntPtr hwnd; public uint message; public IntPtr wParam; public IntPtr lParam; public uint time; public POINT pt; }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern bool Shell_NotifyIcon(uint dwMessage, ref NOTIFYICONDATA lpData);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern ushort RegisterClass(ref WNDCLASS lpWndClass);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr CreateWindowEx(uint dwExStyle, string lpClassName, string lpWindowName, uint dwStyle, int x, int y, int nWidth, int nHeight, IntPtr hWndParent, IntPtr hMenu, IntPtr hInstance, IntPtr lpParam);
    [DllImport("user32.dll")] private static extern IntPtr DefWindowProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern int GetMessage(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);
    [DllImport("user32.dll")] private static extern bool TranslateMessage(ref MSG lpMsg);
    [DllImport("user32.dll")] private static extern IntPtr DispatchMessage(ref MSG lpMsg);
    [DllImport("user32.dll")] private static extern void PostQuitMessage(int nExitCode);
    [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern IntPtr LoadIcon(IntPtr hInstance, IntPtr lpIconName);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr LoadImage(IntPtr hInst, string lpszName, uint uType, int cxDesired, int cyDesired, uint fuLoad);
    [DllImport("user32.dll")] private static extern IntPtr CreatePopupMenu();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool AppendMenu(IntPtr hMenu, uint uFlags, uint uIDNewItem, string? lpNewItem);
    [DllImport("user32.dll")] private static extern int TrackPopupMenu(IntPtr hMenu, uint uFlags, int x, int y, int nReserved, IntPtr hWnd, IntPtr prcRect);
    [DllImport("user32.dll")] private static extern bool DestroyMenu(IntPtr hMenu);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT lpPoint);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandle(string? lpModuleName);
}