using System;
using System.Runtime.InteropServices;

namespace QuadExplorer.Interop;

/// <summary>
/// 최소한의 트레이 아이콘(Shell_NotifyIcon). 창이 숨겨졌을 때 다시 열거나 종료하는 용도만 제공한다.
/// 메시지는 주 창의 HWND로 전달되며 MainWindow의 HwndSource 훅에서 HandleMessage를 호출한다.
/// </summary>
internal sealed class TrayIcon : IDisposable
{
    public const int CallbackMessage = NativeMethods.WM_APP + 1;
    private const int CmdOpen = 1;
    private const int CmdExit = 2;

    private readonly IntPtr _hwnd;
    private readonly uint _taskbarCreated;
    private IntPtr _hIcon;
    private bool _ownsIcon;
    private bool _added;

    public TrayIcon(IntPtr hwnd)
    {
        _hwnd = hwnd;
        _taskbarCreated = NativeMethods.RegisterWindowMessage("TaskbarCreated");
        LoadIcon();
    }

    public event Action? OpenRequested;
    public event Action? ExitRequested;

    private void LoadIcon()
    {
        try
        {
            string? exe = Environment.ProcessPath;
            if (exe != null)
            {
                var small = new IntPtr[1];
                if (NativeMethods.ExtractIconEx(exe, 0, null, small, 1) > 0 && small[0] != IntPtr.Zero)
                {
                    _hIcon = small[0];
                    _ownsIcon = true;
                    return;
                }
            }
        }
        catch (Exception)
        {
        }
        _hIcon = NativeMethods.LoadIcon(IntPtr.Zero, NativeMethods.IDI_APPLICATION);
        _ownsIcon = false;
    }

    private NativeMethods.NOTIFYICONDATA CreateData()
    {
        return new NativeMethods.NOTIFYICONDATA
        {
            cbSize = Marshal.SizeOf<NativeMethods.NOTIFYICONDATA>(),
            hWnd = _hwnd,
            uID = 1,
            uFlags = NativeMethods.NIF_MESSAGE | NativeMethods.NIF_ICON | NativeMethods.NIF_TIP,
            uCallbackMessage = CallbackMessage,
            hIcon = _hIcon,
            szTip = "QuadExplorer (F8: 열기/숨기기)",
            szInfo = string.Empty,
            szInfoTitle = string.Empty,
        };
    }

    public void Show()
    {
        var data = CreateData();
        _added = NativeMethods.Shell_NotifyIcon(NativeMethods.NIM_ADD, ref data);
    }

    public void Remove()
    {
        if (!_added) return;
        var data = CreateData();
        NativeMethods.Shell_NotifyIcon(NativeMethods.NIM_DELETE, ref data);
        _added = false;
    }

    /// <summary>창 프로시저 메시지 처리. 처리했으면 true.</summary>
    public bool HandleMessage(int msg, IntPtr wParam, IntPtr lParam)
    {
        if (_taskbarCreated != 0 && msg == (int)_taskbarCreated)
        {
            // 탐색기가 다시 시작되면 아이콘을 다시 등록한다.
            _added = false;
            Show();
            return false;
        }
        if (msg != CallbackMessage) return false;
        int mouse = NativeMethods.LoWord(lParam);
        switch (mouse)
        {
            case NativeMethods.WM_LBUTTONUP:
            case NativeMethods.WM_LBUTTONDBLCLK:
                OpenRequested?.Invoke();
                return true;
            case NativeMethods.WM_RBUTTONUP:
            case NativeMethods.WM_CONTEXTMENU:
                ShowMenu();
                return true;
        }
        return false;
    }

    private void ShowMenu()
    {
        IntPtr menu = NativeMethods.CreatePopupMenu();
        try
        {
            NativeMethods.AppendMenu(menu, NativeMethods.MF_STRING, (UIntPtr)CmdOpen, "열기");
            NativeMethods.AppendMenu(menu, NativeMethods.MF_SEPARATOR, UIntPtr.Zero, null);
            NativeMethods.AppendMenu(menu, NativeMethods.MF_STRING, (UIntPtr)CmdExit, "종료");
            NativeMethods.GetCursorPos(out NativeMethods.POINT pt);
            NativeMethods.SetForegroundWindow(_hwnd);
            int cmd = NativeMethods.TrackPopupMenuEx(menu, NativeMethods.TPM_RETURNCMD | NativeMethods.TPM_RIGHTBUTTON, pt.X, pt.Y, _hwnd, IntPtr.Zero);
            NativeMethods.PostMessage(_hwnd, NativeMethods.WM_NULL, IntPtr.Zero, IntPtr.Zero);
            if (cmd == CmdOpen) OpenRequested?.Invoke();
            else if (cmd == CmdExit) ExitRequested?.Invoke();
        }
        finally
        {
            NativeMethods.DestroyMenu(menu);
        }
    }

    public void Dispose()
    {
        Remove();
        if (_ownsIcon && _hIcon != IntPtr.Zero) NativeMethods.DestroyIcon(_hIcon);
        _hIcon = IntPtr.Zero;
    }
}
