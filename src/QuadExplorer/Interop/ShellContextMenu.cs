using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;

namespace QuadExplorer.Interop;

/// <summary>탐색기 메뉴 맨 위에 붙일 앱 자체 메뉴 항목.</summary>
public sealed class CustomMenuItem
{
    public CustomMenuItem(string text, Action action, bool enabled = true)
    {
        Text = text;
        Action = action;
        Enabled = enabled;
    }

    public string Text { get; }
    public Action Action { get; }
    public bool Enabled { get; }
    public bool IsSeparator { get; private init; }

    public static CustomMenuItem Separator() => new(string.Empty, () => { }) { IsSeparator = true };
}

/// <summary>
/// Windows 탐색기 기본(셸) 컨텍스트 메뉴. IShellFolder.GetUIObjectOf(IContextMenu)로 선택 항목 메뉴를,
/// IShellFolder.CreateViewObject(IContextMenu)로 폴더 배경 메뉴를 만든다.
/// UI(STA) 스레드에서만 호출한다. 하위 메뉴(보내기, 새로 만들기)는 창 훅에서 HandleMenuMessage로 전달해야 채워진다.
/// </summary>
internal static class ShellContextMenu
{
    private const uint CMF_NORMAL = 0x0;
    private const uint CMF_EXPLORE = 0x4;
    private const uint CMF_CANRENAME = 0x10;
    private const uint CMF_EXTENDEDVERBS = 0x100;
    private const uint CMIC_MASK_UNICODE = 0x00004000;
    private const uint CMIC_MASK_PTINVOKE = 0x20000000;
    private const uint CMIC_MASK_SHIFT_DOWN = 0x10000000;
    private const uint CMIC_MASK_CONTROL_DOWN = 0x40000000;
    private const uint GCS_VERBW = 0x4;
    private const int SW_SHOWNORMAL = 1;
    private const uint FirstShellCommand = 1;
    private const uint LastShellCommand = 0x7FFF;
    private const uint FirstCustomCommand = 0x8000;

    private static readonly Guid IID_IShellFolder = new("000214E6-0000-0000-C000-000000000046");
    private static readonly Guid IID_IContextMenu = new("000214e4-0000-0000-c000-000000000046");

    /// <summary>현재 표시 중인 메뉴(하위 메뉴 메시지 전달용).</summary>
    private static IContextMenu2? s_menu2;
    private static IContextMenu3? s_menu3;

    /// <summary>
    /// 창 프로시저에서 호출: 메뉴가 떠 있는 동안 하위 메뉴 그리기/채우기 메시지를 셸 메뉴로 전달한다.
    /// </summary>
    public static bool HandleMenuMessage(int msg, IntPtr wParam, IntPtr lParam, out IntPtr result)
    {
        result = IntPtr.Zero;
        if (s_menu2 == null && s_menu3 == null) return false;
        if (msg != NativeMethods.WM_INITMENUPOPUP && msg != NativeMethods.WM_DRAWITEM && msg != NativeMethods.WM_MEASUREITEM && msg != NativeMethods.WM_MENUCHAR)
            return false;
        try
        {
            if (s_menu3 != null)
            {
                if (s_menu3.HandleMenuMsg2((uint)msg, wParam, lParam, out result) == 0) return true;
            }
            else if (s_menu2 != null)
            {
                if (s_menu2.HandleMenuMsg((uint)msg, wParam, lParam) == 0)
                {
                    result = msg == NativeMethods.WM_INITMENUPOPUP ? IntPtr.Zero : new IntPtr(1);
                    return true;
                }
            }
        }
        catch (Exception)
        {
        }
        return false;
    }

    /// <summary>
    /// 선택 항목(모두 같은 폴더) 메뉴 표시. 실패하면 false를 돌려주며, 호출자는 WPF 메뉴로 대체한다.
    /// onRename: 셸의 "이름 바꾸기"는 셸 뷰가 필요하므로 앱의 이름 바꾸기로 처리한다.
    /// afterInvoke: 셸 명령이 실행된 뒤(새로고침 등).
    /// </summary>
    public static bool ShowForItems(IntPtr hwnd, IReadOnlyList<string> paths, int screenX, int screenY, bool extended,
        IReadOnlyList<CustomMenuItem> custom, Action? onRename, Action<string?>? afterInvoke)
    {
        if (!OperatingSystem.IsWindows() || paths.Count == 0) return false;
        string? parent = Path.GetDirectoryName(paths[0]);
        if (parent == null || paths.Any(p => !string.Equals(Path.GetDirectoryName(p), parent, StringComparison.OrdinalIgnoreCase)))
            return false;

        var fullPidls = new List<IntPtr>();
        IntPtr parentFolderPtr = IntPtr.Zero;
        IntPtr menuPtr = IntPtr.Zero;
        try
        {
            var childPidls = new IntPtr[paths.Count];
            for (int i = 0; i < paths.Count; i++)
            {
                if (SHParseDisplayName(paths[i], IntPtr.Zero, out IntPtr pidl, 0, out _) != 0 || pidl == IntPtr.Zero) return false;
                fullPidls.Add(pidl);
                Guid iid = IID_IShellFolder;
                IntPtr folderPtr;
                if (SHBindToParent(pidl, ref iid, out folderPtr, out IntPtr last) != 0) return false;
                childPidls[i] = last;
                if (i == 0) parentFolderPtr = folderPtr;
                else Marshal.Release(folderPtr);
            }
            var folder = (IShellFolder)Marshal.GetObjectForIUnknown(parentFolderPtr);
            try
            {
                Guid iidMenu = IID_IContextMenu;
                folder.GetUIObjectOf(hwnd, (uint)childPidls.Length, childPidls, ref iidMenu, IntPtr.Zero, out menuPtr);
            }
            finally
            {
                Marshal.ReleaseComObject(folder);
            }
            if (menuPtr == IntPtr.Zero) return false;
            return ShowMenu(hwnd, menuPtr, parent, screenX, screenY, extended, true, custom, onRename, afterInvoke);
        }
        catch (Exception)
        {
            return false;
        }
        finally
        {
            if (menuPtr != IntPtr.Zero) Marshal.Release(menuPtr);
            if (parentFolderPtr != IntPtr.Zero) Marshal.Release(parentFolderPtr);
            foreach (IntPtr p in fullPidls) Marshal.FreeCoTaskMem(p);
        }
    }

    /// <summary>폴더 빈 공간(배경) 메뉴: 새로 만들기, 붙여넣기, 속성 등.</summary>
    public static bool ShowForFolderBackground(IntPtr hwnd, string folderPath, int screenX, int screenY, bool extended,
        IReadOnlyList<CustomMenuItem> custom, Action<string?>? afterInvoke)
    {
        if (!OperatingSystem.IsWindows()) return false;
        IntPtr pidl = IntPtr.Zero;
        IntPtr folderPtr = IntPtr.Zero;
        IntPtr menuPtr = IntPtr.Zero;
        IShellFolder? desktop = null;
        try
        {
            if (SHParseDisplayName(folderPath, IntPtr.Zero, out pidl, 0, out _) != 0 || pidl == IntPtr.Zero) return false;
            if (SHGetDesktopFolder(out desktop) != 0 || desktop == null) return false;
            Guid iid = IID_IShellFolder;
            desktop.BindToObject(pidl, IntPtr.Zero, ref iid, out folderPtr);
            if (folderPtr == IntPtr.Zero) return false;
            var folder = (IShellFolder)Marshal.GetObjectForIUnknown(folderPtr);
            try
            {
                Guid iidMenu = IID_IContextMenu;
                folder.CreateViewObject(hwnd, ref iidMenu, out menuPtr);
            }
            finally
            {
                Marshal.ReleaseComObject(folder);
            }
            if (menuPtr == IntPtr.Zero) return false;
            return ShowMenu(hwnd, menuPtr, folderPath, screenX, screenY, extended, false, custom, null, afterInvoke);
        }
        catch (Exception)
        {
            return false;
        }
        finally
        {
            if (menuPtr != IntPtr.Zero) Marshal.Release(menuPtr);
            if (folderPtr != IntPtr.Zero) Marshal.Release(folderPtr);
            if (desktop != null) Marshal.ReleaseComObject(desktop);
            if (pidl != IntPtr.Zero) Marshal.FreeCoTaskMem(pidl);
        }
    }

    private static bool ShowMenu(IntPtr hwnd, IntPtr menuPtr, string directory, int x, int y, bool extended, bool canRename,
        IReadOnlyList<CustomMenuItem> custom, Action? onRename, Action<string?>? afterInvoke)
    {
        var menu = (IContextMenu)Marshal.GetObjectForIUnknown(menuPtr);
        IntPtr hmenu = NativeMethods.CreatePopupMenu();
        try
        {
            uint flags = CMF_NORMAL | CMF_EXPLORE | (canRename ? CMF_CANRENAME : 0) | (extended ? CMF_EXTENDEDVERBS : 0);
            int hr = menu.QueryContextMenu(hmenu, 0, FirstShellCommand, LastShellCommand, flags);
            if (hr < 0) return false;

            // 앱 자체 항목을 맨 위에 추가(+ 구분선)
            uint pos = 0;
            for (int i = 0; i < custom.Count; i++)
            {
                CustomMenuItem c = custom[i];
                if (c.IsSeparator)
                    NativeMethods.InsertMenu(hmenu, pos++, NativeMethods.MF_BYPOSITION | NativeMethods.MF_SEPARATOR, UIntPtr.Zero, null);
                else
                    NativeMethods.InsertMenu(hmenu, pos++, NativeMethods.MF_BYPOSITION | NativeMethods.MF_STRING | (c.Enabled ? 0 : NativeMethods.MF_GRAYED),
                        (UIntPtr)(FirstCustomCommand + (uint)i), c.Text);
            }
            if (custom.Count > 0 && NativeMethods.GetMenuItemCount(hmenu) > custom.Count)
                NativeMethods.InsertMenu(hmenu, pos, NativeMethods.MF_BYPOSITION | NativeMethods.MF_SEPARATOR, UIntPtr.Zero, null);

            s_menu2 = menu as IContextMenu2;
            s_menu3 = menu as IContextMenu3;
            int cmd;
            try
            {
                cmd = NativeMethods.TrackPopupMenuEx(hmenu, NativeMethods.TPM_RETURNCMD | NativeMethods.TPM_RIGHTBUTTON, x, y, hwnd, IntPtr.Zero);
            }
            finally
            {
                s_menu2 = null;
                s_menu3 = null;
            }
            if (cmd <= 0) return true;

            if (cmd >= FirstCustomCommand)
            {
                int index = cmd - (int)FirstCustomCommand;
                if (index >= 0 && index < custom.Count) custom[index].Action();
                return true;
            }

            uint offset = (uint)cmd - FirstShellCommand;
            string? verb = GetVerb(menu, offset);
            if (string.Equals(verb, "rename", StringComparison.OrdinalIgnoreCase) && onRename != null)
            {
                onRename();
                return true;
            }

            bool shift = (System.Windows.Input.Keyboard.Modifiers & System.Windows.Input.ModifierKeys.Shift) != 0;
            bool ctrl = (System.Windows.Input.Keyboard.Modifiers & System.Windows.Input.ModifierKeys.Control) != 0;
            var info = new CMINVOKECOMMANDINFOEX
            {
                cbSize = Marshal.SizeOf<CMINVOKECOMMANDINFOEX>(),
                fMask = CMIC_MASK_UNICODE | CMIC_MASK_PTINVOKE | (shift ? CMIC_MASK_SHIFT_DOWN : 0) | (ctrl ? CMIC_MASK_CONTROL_DOWN : 0),
                hwnd = hwnd,
                lpVerb = (IntPtr)offset,
                lpVerbW = (IntPtr)offset,
                lpDirectory = directory,
                lpDirectoryW = directory,
                nShow = SW_SHOWNORMAL,
                ptInvoke = new NativeMethods.POINT { X = x, Y = y },
            };
            menu.InvokeCommand(ref info);
            afterInvoke?.Invoke(verb);
            return true;
        }
        finally
        {
            NativeMethods.DestroyMenu(hmenu);
            Marshal.ReleaseComObject(menu);
        }
    }

    private static string? GetVerb(IContextMenu menu, uint offset)
    {
        try
        {
            var sb = new StringBuilder(256);
            int hr = menu.GetCommandString((UIntPtr)offset, GCS_VERBW, IntPtr.Zero, sb, sb.Capacity);
            return hr == 0 ? sb.ToString() : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    // ---------------- COM 정의 ----------------

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHParseDisplayName(string pszName, IntPtr pbc, out IntPtr ppidl, uint sfgaoIn, out uint psfgaoOut);

    [DllImport("shell32.dll")]
    private static extern int SHBindToParent(IntPtr pidl, ref Guid riid, out IntPtr ppv, out IntPtr ppidlLast);

    [DllImport("shell32.dll")]
    private static extern int SHGetDesktopFolder(out IShellFolder ppshf);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct CMINVOKECOMMANDINFOEX
    {
        public int cbSize;
        public uint fMask;
        public IntPtr hwnd;
        public IntPtr lpVerb;
        [MarshalAs(UnmanagedType.LPStr)] public string? lpParameters;
        [MarshalAs(UnmanagedType.LPStr)] public string? lpDirectory;
        public int nShow;
        public uint dwHotKey;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.LPStr)] public string? lpTitle;
        public IntPtr lpVerbW;
        [MarshalAs(UnmanagedType.LPWStr)] public string? lpParametersW;
        [MarshalAs(UnmanagedType.LPWStr)] public string? lpDirectoryW;
        [MarshalAs(UnmanagedType.LPWStr)] public string? lpTitleW;
        public NativeMethods.POINT ptInvoke;
    }

    [ComImport, Guid("000214E6-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellFolder
    {
        void ParseDisplayName(IntPtr hwnd, IntPtr pbc, [MarshalAs(UnmanagedType.LPWStr)] string pszDisplayName, out uint pchEaten, out IntPtr ppidl, ref uint pdwAttributes);
        void EnumObjects(IntPtr hwnd, int grfFlags, out IntPtr ppenumIDList);
        void BindToObject(IntPtr pidl, IntPtr pbc, ref Guid riid, out IntPtr ppv);
        void BindToStorage(IntPtr pidl, IntPtr pbc, ref Guid riid, out IntPtr ppv);
        [PreserveSig] int CompareIDs(IntPtr lParam, IntPtr pidl1, IntPtr pidl2);
        void CreateViewObject(IntPtr hwndOwner, ref Guid riid, out IntPtr ppv);
        void GetAttributesOf(uint cidl, [MarshalAs(UnmanagedType.LPArray)] IntPtr[] apidl, ref uint rgfInOut);
        void GetUIObjectOf(IntPtr hwndOwner, uint cidl, [MarshalAs(UnmanagedType.LPArray)] IntPtr[] apidl, ref Guid riid, IntPtr rgfReserved, out IntPtr ppv);
        void GetDisplayNameOf(IntPtr pidl, uint uFlags, IntPtr pName);
        void SetNameOf(IntPtr hwnd, IntPtr pidl, [MarshalAs(UnmanagedType.LPWStr)] string pszName, uint uFlags, out IntPtr ppidlOut);
    }

    [ComImport, Guid("000214e4-0000-0000-c000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IContextMenu
    {
        [PreserveSig] int QueryContextMenu(IntPtr hmenu, uint indexMenu, uint idCmdFirst, uint idCmdLast, uint uFlags);
        [PreserveSig] int InvokeCommand(ref CMINVOKECOMMANDINFOEX pici);
        [PreserveSig] int GetCommandString(UIntPtr idcmd, uint uflags, IntPtr reserved, [MarshalAs(UnmanagedType.LPWStr)] StringBuilder commandstring, int cch);
    }

    [ComImport, Guid("000214f4-0000-0000-c000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IContextMenu2
    {
        [PreserveSig] int QueryContextMenu(IntPtr hmenu, uint indexMenu, uint idCmdFirst, uint idCmdLast, uint uFlags);
        [PreserveSig] int InvokeCommand(ref CMINVOKECOMMANDINFOEX pici);
        [PreserveSig] int GetCommandString(UIntPtr idcmd, uint uflags, IntPtr reserved, [MarshalAs(UnmanagedType.LPWStr)] StringBuilder commandstring, int cch);
        [PreserveSig] int HandleMenuMsg(uint uMsg, IntPtr wParam, IntPtr lParam);
    }

    [ComImport, Guid("bcfce0a0-ec17-11d0-8d10-00a0c90f2719"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IContextMenu3
    {
        [PreserveSig] int QueryContextMenu(IntPtr hmenu, uint indexMenu, uint idCmdFirst, uint idCmdLast, uint uFlags);
        [PreserveSig] int InvokeCommand(ref CMINVOKECOMMANDINFOEX pici);
        [PreserveSig] int GetCommandString(UIntPtr idcmd, uint uflags, IntPtr reserved, [MarshalAs(UnmanagedType.LPWStr)] StringBuilder commandstring, int cch);
        [PreserveSig] int HandleMenuMsg(uint uMsg, IntPtr wParam, IntPtr lParam);
        [PreserveSig] int HandleMenuMsg2(uint uMsg, IntPtr wParam, IntPtr lParam, out IntPtr plResult);
    }
}
