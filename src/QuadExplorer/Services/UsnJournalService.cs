using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using QuadExplorer.Models;

namespace QuadExplorer.Services;

/// <summary>USN 레코드(V2) 한 건.</summary>
public readonly record struct UsnRecord(ulong FileReferenceNumber, ulong ParentFileReferenceNumber, long Usn, uint Reason, uint FileAttributes, string FileName)
{
    public bool IsDirectory => (FileAttributes & 0x10) != 0;
}

public sealed class UsnJournalInfo
{
    public UsnJournalInfo(ulong journalId, long firstUsn, long nextUsn)
    {
        JournalId = journalId;
        FirstUsn = firstUsn;
        NextUsn = nextUsn;
    }

    public ulong JournalId { get; }
    public long FirstUsn { get; }
    public long NextUsn { get; }
}

/// <summary>저널이 초기화되었거나 필요한 레코드가 이미 삭제된 경우.</summary>
public sealed class UsnJournalResetException : Exception
{
    public UsnJournalResetException(string message) : base(message) { }
}

/// <summary>드라이브가 분리되었거나 준비되지 않은 경우.</summary>
public sealed class VolumeUnavailableException : Exception
{
    public VolumeUnavailableException(string message) : base(message) { }
}

/// <summary>
/// NTFS USN Change Journal 읽기(DeviceIoControl).
/// 볼륨 핸들(\\.\D:)은 보통 관리자 권한이 필요하므로, 실패하면 루트 폴더 핸들과
/// FSCTL_READ_UNPRIVILEGED_USN_JOURNAL(Windows 10 1709 이상)을 시도한다. 둘 다 안 되면 사용 불가로 보고한다.
/// </summary>
public sealed class UsnJournalService : IDisposable
{
    private const uint FSCTL_QUERY_USN_JOURNAL = 0x000900F4;
    private const uint FSCTL_READ_USN_JOURNAL = 0x000900BB;
    private const uint FSCTL_READ_UNPRIVILEGED_USN_JOURNAL = 0x000903AB;

    public const uint USN_REASON_DATA_OVERWRITE = 0x00000001;
    public const uint USN_REASON_DATA_EXTEND = 0x00000002;
    public const uint USN_REASON_DATA_TRUNCATION = 0x00000004;
    public const uint USN_REASON_FILE_CREATE = 0x00000100;
    public const uint USN_REASON_FILE_DELETE = 0x00000200;
    public const uint USN_REASON_RENAME_OLD_NAME = 0x00001000;
    public const uint USN_REASON_RENAME_NEW_NAME = 0x00002000;
    public const uint USN_REASON_BASIC_INFO_CHANGE = 0x00008000;
    public const uint USN_REASON_CLOSE = 0x80000000;

    private const int ERROR_JOURNAL_DELETE_IN_PROGRESS = 1178;
    private const int ERROR_JOURNAL_NOT_ACTIVE = 1179;
    private const int ERROR_JOURNAL_ENTRY_DELETED = 1181;
    private const int ERROR_NOT_READY = 21;
    private const int ERROR_INVALID_HANDLE = 6;
    private const int ERROR_DEVICE_NOT_CONNECTED = 1167;
    private const int ERROR_FILE_NOT_FOUND = 2;
    private const int ERROR_PATH_NOT_FOUND = 3;
    private const int ERROR_HANDLE_EOF = 38;

    private const uint GENERIC_READ = 0x80000000;
    private const uint FILE_SHARE_READ = 1, FILE_SHARE_WRITE = 2, FILE_SHARE_DELETE = 4;
    private const uint OPEN_EXISTING = 3;
    private const uint FILE_FLAG_BACKUP_SEMANTICS = 0x02000000;
    private const uint FILE_READ_ATTRIBUTES = 0x80;

    private readonly string _root;
    private SafeFileHandle? _ioctlHandle;
    private SafeFileHandle? _rootHandle;
    private bool _unprivileged;
    private readonly Dictionary<ulong, string?> _dirCache = new();

    public UsnJournalService(string root)
    {
        _root = root.EndsWith(PathUtil.Sep) ? root : root + PathUtil.Sep;
    }

    public bool IsOpen => _ioctlHandle != null && !_ioctlHandle.IsInvalid;
    public string ModeDescription => _unprivileged ? "USN 저널(일반 권한)" : "USN 저널";

    /// <summary>저널 핸들을 연다. 실패하면 false(대체 감시 방식을 써야 함).</summary>
    public bool TryOpen(out string? reason)
    {
        reason = null;
        if (!OperatingSystem.IsWindows())
        {
            reason = "Windows가 아님";
            return false;
        }
        Close();
        try
        {
            _rootHandle = CreateFile(_root, FILE_READ_ATTRIBUTES, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, IntPtr.Zero, OPEN_EXISTING, FILE_FLAG_BACKUP_SEMANTICS, IntPtr.Zero);
            if (_rootHandle.IsInvalid)
            {
                reason = "루트 폴더를 열 수 없음: " + new Win32Exception(Marshal.GetLastWin32Error()).Message;
                Close();
                return false;
            }

            // 1) 볼륨 핸들(관리자 권한 필요할 수 있음)
            string volume = @"\\.\" + _root.TrimEnd(PathUtil.Sep);
            var vh = CreateFile(volume, GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
            if (!vh.IsInvalid)
            {
                _ioctlHandle = vh;
                _unprivileged = false;
                if (TryQueryInternal(out _, out _)) return true;
                vh.Dispose();
                _ioctlHandle = null;
            }
            else
            {
                vh.Dispose();
            }

            // 2) 일반 권한: 루트 폴더 핸들 + FSCTL_READ_UNPRIVILEGED_USN_JOURNAL
            var dh = CreateFile(_root, GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, IntPtr.Zero, OPEN_EXISTING, FILE_FLAG_BACKUP_SEMANTICS, IntPtr.Zero);
            if (!dh.IsInvalid)
            {
                _ioctlHandle = dh;
                _unprivileged = true;
                if (TryQueryInternal(out UsnJournalInfo? info, out int err) && info != null && ProbeUnprivilegedRead(info))
                    return true;
                reason = err != 0 ? new Win32Exception(err).Message : "일반 권한 USN 읽기를 지원하지 않음";
                dh.Dispose();
                _ioctlHandle = null;
            }
            else
            {
                reason = new Win32Exception(Marshal.GetLastWin32Error()).Message;
                dh.Dispose();
            }
        }
        catch (Exception ex)
        {
            reason = ex.Message;
        }
        Close();
        reason ??= "USN 저널을 열 수 없음";
        return false;
    }

    private bool ProbeUnprivilegedRead(UsnJournalInfo info)
    {
        try
        {
            ReadChanges(info.JournalId, info.NextUsn, out _);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private bool TryQueryInternal(out UsnJournalInfo? info, out int error)
    {
        info = null;
        error = 0;
        if (_ioctlHandle == null) return false;
        byte[] buffer = new byte[80];
        if (!DeviceIoControl(_ioctlHandle, FSCTL_QUERY_USN_JOURNAL, IntPtr.Zero, 0, buffer, buffer.Length, out _, IntPtr.Zero))
        {
            error = Marshal.GetLastWin32Error();
            return false;
        }
        // USN_JOURNAL_DATA_V0: UsnJournalID(8), FirstUsn(8), NextUsn(8), LowestValidUsn(8), MaxUsn(8), MaximumSize(8), AllocationDelta(8)
        info = new UsnJournalInfo(BitConverter.ToUInt64(buffer, 0), BitConverter.ToInt64(buffer, 8), BitConverter.ToInt64(buffer, 16));
        return true;
    }

    public UsnJournalInfo Query()
    {
        if (!TryQueryInternal(out UsnJournalInfo? info, out int err) || info == null) throw Translate(err);
        return info;
    }

    private static Exception Translate(int err)
    {
        return err switch
        {
            ERROR_JOURNAL_ENTRY_DELETED or ERROR_JOURNAL_NOT_ACTIVE or ERROR_JOURNAL_DELETE_IN_PROGRESS
                => new UsnJournalResetException(new Win32Exception(err).Message),
            ERROR_NOT_READY or ERROR_INVALID_HANDLE or ERROR_DEVICE_NOT_CONNECTED or ERROR_FILE_NOT_FOUND or ERROR_PATH_NOT_FOUND
                => new VolumeUnavailableException(new Win32Exception(err).Message),
            _ => new IOException(new Win32Exception(err).Message),
        };
    }

    /// <summary>startUsn 이후 변경 레코드를 읽는다. nextUsn에 다음 시작 위치를 돌려준다.</summary>
    public List<UsnRecord> ReadChanges(ulong journalId, long startUsn, out long nextUsn, int maxRecords = 20000)
    {
        if (_ioctlHandle == null) throw new InvalidOperationException("USN 저널이 열려 있지 않습니다.");
        var all = new List<UsnRecord>();
        nextUsn = startUsn;
        byte[] output = new byte[64 * 1024];
        IntPtr input = Marshal.AllocHGlobal(40);
        try
        {
            while (all.Count < maxRecords)
            {
                // READ_USN_JOURNAL_DATA_V0: StartUsn(8), ReasonMask(4), ReturnOnlyOnClose(4), Timeout(8), BytesToWaitFor(8), UsnJournalID(8)
                Marshal.WriteInt64(input, 0, nextUsn);
                Marshal.WriteInt32(input, 8, unchecked((int)0xFFFFFFFF));
                Marshal.WriteInt32(input, 12, 0);
                Marshal.WriteInt64(input, 16, 0);
                Marshal.WriteInt64(input, 24, 0);
                Marshal.WriteInt64(input, 32, unchecked((long)journalId));
                uint code = _unprivileged ? FSCTL_READ_UNPRIVILEGED_USN_JOURNAL : FSCTL_READ_USN_JOURNAL;
                if (!DeviceIoControl(_ioctlHandle, code, input, 40, output, output.Length, out int returned, IntPtr.Zero))
                {
                    int err = Marshal.GetLastWin32Error();
                    if (err == ERROR_HANDLE_EOF) break;
                    throw Translate(err);
                }
                if (returned < 8) break;
                long newNext = BitConverter.ToInt64(output, 0);
                int before = all.Count;
                ParseRecords(output, returned, all);
                if (newNext == nextUsn || all.Count == before)
                {
                    nextUsn = newNext;
                    break;
                }
                nextUsn = newNext;
            }
        }
        finally
        {
            Marshal.FreeHGlobal(input);
        }
        return all;
    }

    /// <summary>FSCTL_READ_USN_JOURNAL 출력 버퍼(앞 8바이트는 다음 USN)를 USN_RECORD_V2 목록으로 해석한다.</summary>
    public static void ParseRecords(byte[] buffer, int length, List<UsnRecord> into)
    {
        int offset = 8;
        while (offset + 60 <= length)
        {
            int recordLength = BitConverter.ToInt32(buffer, offset);
            if (recordLength <= 0 || offset + recordLength > length) break;
            ushort major = BitConverter.ToUInt16(buffer, offset + 4);
            if (major == 2)
            {
                ulong frn = BitConverter.ToUInt64(buffer, offset + 8);
                ulong parent = BitConverter.ToUInt64(buffer, offset + 16);
                long usn = BitConverter.ToInt64(buffer, offset + 24);
                uint reason = BitConverter.ToUInt32(buffer, offset + 40);
                uint attrs = BitConverter.ToUInt32(buffer, offset + 52);
                ushort nameLen = BitConverter.ToUInt16(buffer, offset + 56);
                ushort nameOff = BitConverter.ToUInt16(buffer, offset + 58);
                if (nameOff + nameLen <= recordLength)
                {
                    string name = Encoding.Unicode.GetString(buffer, offset + nameOff, nameLen);
                    into.Add(new UsnRecord(frn, parent, usn, reason, attrs, name));
                }
            }
            offset += recordLength;
        }
    }

    /// <summary>
    /// USN 레코드를 경로 기반 변경 이벤트로 바꾼다. 부모 폴더 경로는 파일 ID로 열어(OpenFileById) 알아낸다.
    /// </summary>
    public List<ChangeEvent> ToChangeEvents(List<UsnRecord> records)
    {
        var events = new List<ChangeEvent>(records.Count);
        var pendingOld = new Dictionary<ulong, string>();
        _dirCache.Clear();
        foreach (UsnRecord r in records)
        {
            if ((r.Reason & (USN_REASON_FILE_CREATE | USN_REASON_FILE_DELETE | USN_REASON_RENAME_OLD_NAME | USN_REASON_RENAME_NEW_NAME |
                             USN_REASON_DATA_EXTEND | USN_REASON_DATA_OVERWRITE | USN_REASON_DATA_TRUNCATION | USN_REASON_BASIC_INFO_CHANGE)) == 0)
                continue;
            string? parent = ResolveDirectory(r.ParentFileReferenceNumber);
            if (parent == null) continue;
            string path = Path.Combine(parent, r.FileName);
            if ((r.Reason & USN_REASON_RENAME_OLD_NAME) != 0)
            {
                pendingOld[r.FileReferenceNumber] = path;
                if (r.IsDirectory) _dirCache.Remove(r.FileReferenceNumber);
                continue;
            }
            if ((r.Reason & USN_REASON_RENAME_NEW_NAME) != 0)
            {
                if (pendingOld.TryGetValue(r.FileReferenceNumber, out string? old))
                {
                    pendingOld.Remove(r.FileReferenceNumber);
                    events.Add(new ChangeEvent(ChangeKind.Renamed, path, old));
                }
                else
                {
                    events.Add(new ChangeEvent(ChangeKind.CreatedOrChanged, path));
                }
                if (r.IsDirectory) _dirCache.Remove(r.FileReferenceNumber);
                continue;
            }
            if ((r.Reason & USN_REASON_FILE_DELETE) != 0)
            {
                events.Add(new ChangeEvent(ChangeKind.Deleted, path));
                if (r.IsDirectory) _dirCache.Remove(r.FileReferenceNumber);
                continue;
            }
            events.Add(new ChangeEvent(ChangeKind.CreatedOrChanged, path));
        }
        // 새 이름 없이 끝난 이름 변경(배치 경계)은 삭제로 처리하고, 새 이름은 다음 배치에서 생성으로 처리된다.
        foreach (string old in pendingOld.Values) events.Add(new ChangeEvent(ChangeKind.Deleted, old));
        return events;
    }

    private string? ResolveDirectory(ulong frn)
    {
        if (_dirCache.TryGetValue(frn, out string? cached)) return cached;
        string? path = null;
        if (_rootHandle != null && !_rootHandle.IsInvalid)
        {
            var desc = new FILE_ID_DESCRIPTOR { dwSize = Marshal.SizeOf<FILE_ID_DESCRIPTOR>(), Type = 0, FileId = (long)frn };
            using SafeFileHandle h = OpenFileById(_rootHandle, ref desc, FILE_READ_ATTRIBUTES, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, IntPtr.Zero, FILE_FLAG_BACKUP_SEMANTICS);
            if (!h.IsInvalid)
            {
                var sb = new StringBuilder(1024);
                uint n = GetFinalPathNameByHandle(h, sb, (uint)sb.Capacity, 0);
                if (n > sb.Capacity)
                {
                    sb = new StringBuilder((int)n + 1);
                    n = GetFinalPathNameByHandle(h, sb, (uint)sb.Capacity, 0);
                }
                if (n > 0) path = StripDevicePrefix(sb.ToString());
            }
        }
        if (_dirCache.Count > 4096) _dirCache.Clear();
        _dirCache[frn] = path;
        return path;
    }

    public static string StripDevicePrefix(string p)
    {
        if (p.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) return @"\\" + p.Substring(8);
        if (p.StartsWith(@"\\?\", StringComparison.Ordinal)) return p.Substring(4);
        return p;
    }

    public void Close()
    {
        _ioctlHandle?.Dispose();
        _ioctlHandle = null;
        _rootHandle?.Dispose();
        _rootHandle = null;
        _dirCache.Clear();
    }

    public void Dispose() => Close();

    [StructLayout(LayoutKind.Sequential)]
    private struct FILE_ID_DESCRIPTOR
    {
        public int dwSize;
        public int Type;
        public long FileId;
        public long Padding; // GUID 공용체 크기 맞춤(16바이트)
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string lpFileName, uint dwDesiredAccess, uint dwShareMode, IntPtr lpSecurityAttributes,
        uint dwCreationDisposition, uint dwFlagsAndAttributes, IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle hDevice, uint dwIoControlCode, IntPtr lpInBuffer, int nInBufferSize,
        [Out] byte[] lpOutBuffer, int nOutBufferSize, out int lpBytesReturned, IntPtr lpOverlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeFileHandle OpenFileById(SafeFileHandle hVolumeHint, ref FILE_ID_DESCRIPTOR lpFileId, uint dwDesiredAccess,
        uint dwShareMode, IntPtr lpSecurityAttributes, uint dwFlagsAndAttributes);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandle(SafeFileHandle hFile, StringBuilder lpszFilePath, uint cchFilePath, uint dwFlags);
}
