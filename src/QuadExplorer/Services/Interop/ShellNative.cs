using System;
using System.IO;
using System.Runtime.InteropServices;

namespace QuadExplorer.Services.Interop;

/// <summary>셸/커널 P/Invoke. Windows가 아니면 호출하지 않는다(OperatingSystem.IsWindows 확인).</summary>
internal static class ShellNative
{
    private const int SW_SHOW = 5;
    private const uint SEE_MASK_INVOKEIDLIST = 0x0000000C;
    private const uint SEE_MASK_FLAG_NO_UI = 0x00000400;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHELLEXECUTEINFO
    {
        public int cbSize;
        public uint fMask;
        public IntPtr hwnd;
        [MarshalAs(UnmanagedType.LPWStr)] public string? lpVerb;
        [MarshalAs(UnmanagedType.LPWStr)] public string? lpFile;
        [MarshalAs(UnmanagedType.LPWStr)] public string? lpParameters;
        [MarshalAs(UnmanagedType.LPWStr)] public string? lpDirectory;
        public int nShow;
        public IntPtr hInstApp;
        public IntPtr lpIDList;
        [MarshalAs(UnmanagedType.LPWStr)] public string? lpClass;
        public IntPtr hkeyClass;
        public uint dwHotKey;
        public IntPtr hIcon;
        public IntPtr hProcess;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool ShellExecuteEx(ref SHELLEXECUTEINFO lpExecInfo);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetDiskFreeSpaceExW(string lpDirectoryName, out ulong freeBytesAvailable, out ulong totalBytes, out ulong totalFreeBytes);

    /// <summary>폴더가 있는 볼륨의 사용 가능 공간(사용자 할당량 반영). 알 수 없으면 null.</summary>
    public static long? GetFreeSpace(string folder)
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            string dir = folder.EndsWith('\\') ? folder : folder + "\\";
            return GetDiskFreeSpaceExW(dir, out ulong free, out _, out _) ? (long)Math.Min(free, long.MaxValue) : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    public static bool ShowProperties(string path)
    {
        if (!OperatingSystem.IsWindows()) return false;
        var info = new SHELLEXECUTEINFO
        {
            cbSize = Marshal.SizeOf<SHELLEXECUTEINFO>(),
            fMask = SEE_MASK_INVOKEIDLIST | SEE_MASK_FLAG_NO_UI,
            lpVerb = "properties",
            lpFile = path,
            nShow = SW_SHOW,
        };
        return ShellExecuteEx(ref info);
    }

    private const uint FO_DELETE = 0x0003;
    private const ushort FOF_SILENT = 0x0004;
    private const ushort FOF_NOCONFIRMATION = 0x0010;
    private const ushort FOF_ALLOWUNDO = 0x0040;
    private const ushort FOF_NOERRORUI = 0x0400;
    private const ushort FOF_WANTNUKEWARNING = 0x4000;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHFILEOPSTRUCT
    {
        public IntPtr hwnd;
        public uint wFunc;
        [MarshalAs(UnmanagedType.LPWStr)] public string pFrom;
        [MarshalAs(UnmanagedType.LPWStr)] public string? pTo;
        public ushort fFlags;
        public int fAnyOperationsAborted;
        public IntPtr hNameMappings;
        [MarshalAs(UnmanagedType.LPWStr)] public string? lpszProgressTitle;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHFileOperation(ref SHFILEOPSTRUCT lpFileOp);

    /// <summary>휴지통으로 이동. 실패하면 IOException.</summary>
    public static void MoveToRecycleBin(string path)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("휴지통은 Windows에서만 지원됩니다.");
        var op = new SHFILEOPSTRUCT
        {
            wFunc = FO_DELETE,
            pFrom = path + "\0\0",
            fFlags = (ushort)(FOF_ALLOWUNDO | FOF_NOCONFIRMATION | FOF_SILENT | FOF_NOERRORUI | FOF_WANTNUKEWARNING),
        };
        int rc = SHFileOperation(ref op);
        if (rc != 0) throw new IOException($"휴지통으로 이동하지 못했습니다. (코드 0x{rc:X})");
        if (op.fAnyOperationsAborted != 0) throw new OperationCanceledException("삭제가 취소되었습니다.");
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetVolumeInformation(string rootPathName, char[]? volumeNameBuffer, int volumeNameSize,
        out uint volumeSerialNumber, out uint maximumComponentLength, out uint fileSystemFlags, char[]? fileSystemNameBuffer, int nFileSystemNameSize);

    /// <summary>볼륨 일련 번호와 파일 시스템 이름. 실패 시 null.</summary>
    public static (uint serial, string fileSystem)? GetVolumeInfo(string root)
    {
        if (!OperatingSystem.IsWindows()) return null;
        var fs = new char[64];
        if (!GetVolumeInformation(root, null, 0, out uint serial, out _, out _, fs, fs.Length)) return null;
        return (serial, new string(fs).TrimEnd('\0'));
    }

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentThread();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetThreadPriority(IntPtr hThread, int nPriority);

    private const int THREAD_MODE_BACKGROUND_BEGIN = 0x00010000;
    private const int THREAD_MODE_BACKGROUND_END = 0x00020000;

    /// <summary>현재 스레드를 백그라운드 모드로 전환(CPU·디스크 I/O 우선순위 낮춤).</summary>
    public static void BeginBackgroundMode()
    {
        if (!OperatingSystem.IsWindows()) return;
        try { SetThreadPriority(GetCurrentThread(), THREAD_MODE_BACKGROUND_BEGIN); } catch (Exception) { }
    }

    public static void EndBackgroundMode()
    {
        if (!OperatingSystem.IsWindows()) return;
        try { SetThreadPriority(GetCurrentThread(), THREAD_MODE_BACKGROUND_END); } catch (Exception) { }
    }
}
