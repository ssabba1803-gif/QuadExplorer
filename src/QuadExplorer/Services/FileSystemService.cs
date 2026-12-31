using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using QuadExplorer.Models;
using QuadExplorer.Services.Interop;

namespace QuadExplorer.Services;

public sealed class DirectoryListing
{
    public DirectoryListing(string path, List<FileItem> items, string? error)
    {
        Path = path;
        Items = items;
        Error = error;
    }

    public string Path { get; }
    public List<FileItem> Items { get; }
    public string? Error { get; }

    /// <summary>볼륨의 사용 가능 공간(바이트). 알 수 없으면 null.</summary>
    public long? FreeBytes { get; init; }
}

public sealed class DriveEntry
{
    public DriveEntry(string root, string label, DriveType type, bool isReady)
    {
        Root = root;
        Label = label;
        Type = type;
        IsReady = isReady;
    }

    public string Root { get; }
    public string Label { get; }
    public DriveType Type { get; }
    public bool IsReady { get; }
}

/// <summary>폴더 탐색과 단순 파일 동작(열기, 속성, 새 폴더, 이름 변경).</summary>
public sealed class FileSystemService
{
    public bool ShowHidden { get; set; }

    private EnumerationOptions CreateOptions() => new()
    {
        // false: 접근이 거부된 폴더를 "빈 폴더"로 보여 주지 않고 오류로 알린다(비재귀 목록이라 항목 단위 거부는 없음).
        IgnoreInaccessible = false,
        RecurseSubdirectories = false,
        ReturnSpecialDirectories = false,
        AttributesToSkip = ShowHidden ? 0 : (FileAttributes.Hidden | FileAttributes.System),
    };

    /// <summary>폴더 내용을 읽는다. UI 스레드에서 호출하지 않는다(ListDirectoryAsync 사용).</summary>
    public DirectoryListing ListDirectory(string path, CancellationToken ct)
    {
        var items = new List<FileItem>();
        try
        {
            string io = PathUtil.ToIo(path);
            if (!Directory.Exists(io)) return new DirectoryListing(path, items, "폴더를 찾을 수 없습니다.");
            int n = 0;
            // FileSystemInfo 객체를 만들지 않고 FindNextFile 결과에서 바로 FileItem을 만든다(5만 개 폴더에서 임시 할당을 크게 줄임).
            var entries = new System.IO.Enumeration.FileSystemEnumerable<FileItem>(io,
                (ref System.IO.Enumeration.FileSystemEntry e) => ToItem(ref e), CreateOptions());
            foreach (FileItem item in entries)
            {
                if ((++n & 255) == 0) ct.ThrowIfCancellationRequested();
                items.Add(item);
            }
            return new DirectoryListing(path, items, null) { FreeBytes = ShellNative.GetFreeSpace(PathUtil.ToIo(path)) };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new DirectoryListing(path, items, PathUtil.DescribeError(ex));
        }
    }

    public Task<DirectoryListing> ListDirectoryAsync(string path, CancellationToken ct) =>
        Task.Run(() => ListDirectory(path, ct), ct);

    private static FileItem ToItem(ref System.IO.Enumeration.FileSystemEntry e)
    {
        FileAttributes attr = e.Attributes;
        bool isDir = e.IsDirectory;
        DateTime? modified;
        try { modified = e.LastWriteTimeUtc.LocalDateTime; } catch (Exception) { modified = null; }
        return new FileItem(e.FileName.ToString(), PathUtil.FromIo(e.ToFullPath()), isDir, isDir ? null : e.Length, modified,
            (attr & FileAttributes.ReparsePoint) != 0);
    }

    internal static FileItem? ToItem(FileSystemInfo fsi)
    {
        try
        {
            FileAttributes attr = fsi.Attributes;
            bool isDir = (attr & FileAttributes.Directory) != 0;
            long? size = null;
            if (!isDir && fsi is FileInfo fi)
            {
                try { size = fi.Length; } catch (Exception) { size = null; }
            }
            DateTime? modified = null;
            try { modified = fsi.LastWriteTime; } catch (Exception) { modified = null; }
            return new FileItem(fsi.Name, PathUtil.FromIo(fsi.FullName), isDir, size, modified, (attr & FileAttributes.ReparsePoint) != 0);
        }
        catch (Exception)
        {
            return null;
        }
    }

    public static FileItem? GetItem(string path)
    {
        try
        {
            string io = PathUtil.ToIo(path);
            if (Directory.Exists(io)) return ToItem(new DirectoryInfo(io));
            if (File.Exists(io)) return ToItem(new FileInfo(io));
        }
        catch (Exception)
        {
        }
        return null;
    }

    /// <summary>트리용 하위 폴더 목록(이름순).</summary>
    public List<string> GetSubdirectories(string path, CancellationToken ct)
    {
        var result = new List<string>();
        var dir = new DirectoryInfo(PathUtil.ToIo(path));
        foreach (DirectoryInfo d in dir.EnumerateDirectories("*", CreateOptions()))
        {
            ct.ThrowIfCancellationRequested();
            result.Add(PathUtil.FromIo(d.FullName));
        }
        result.Sort((a, b) => NaturalStringComparer.Instance.Compare(Path.GetFileName(a), Path.GetFileName(b)));
        return result;
    }

    public bool HasSubdirectories(string path)
    {
        try
        {
            return new DirectoryInfo(PathUtil.ToIo(path)).EnumerateDirectories("*", CreateOptions()).Any();
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>드라이브 목록. 레이블 조회는 느릴 수 있으므로 백그라운드에서 호출한다.</summary>
    public static List<DriveEntry> GetDrives()
    {
        var list = new List<DriveEntry>();
        DriveInfo[] drives;
        try
        {
            drives = DriveInfo.GetDrives();
        }
        catch (Exception)
        {
            return list;
        }
        foreach (DriveInfo d in drives)
        {
            string label = string.Empty;
            bool ready = false;
            DriveType type = DriveType.Unknown;
            try
            {
                type = d.DriveType;
                ready = d.IsReady;
                if (ready) label = d.VolumeLabel;
            }
            catch (Exception)
            {
                ready = false;
            }
            string root = d.Name;
            if (string.IsNullOrEmpty(label))
            {
                label = type switch
                {
                    DriveType.Fixed => "로컬 디스크",
                    DriveType.Removable => "이동식 디스크",
                    DriveType.Network => "네트워크 드라이브",
                    DriveType.CDRom => "CD 드라이브",
                    DriveType.Ram => "RAM 디스크",
                    _ => "드라이브",
                };
            }
            string letter = root.TrimEnd(PathUtil.Sep);
            list.Add(new DriveEntry(root, $"{label} ({letter})", type, ready));
        }
        return list;
    }

    public static void OpenWithShell(string path)
    {
        Process.Start(new ProcessStartInfo(path) { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(path) ?? string.Empty })?.Dispose();
    }

    public static void OpenWithDialog(string path)
    {
        // Windows "연결 프로그램" 대화상자
        Process.Start(new ProcessStartInfo("rundll32.exe", $"shell32.dll,OpenAs_RunDLL {path}") { UseShellExecute = false })?.Dispose();
    }

    /// <summary>폴더에서 터미널 열기. Windows Terminal(wt.exe)이 있으면 그것을, 없으면 PowerShell, cmd 순으로.</summary>
    public static bool OpenTerminal(string folder)
    {
        if (!OperatingSystem.IsWindows()) return false;
        string dir = PathUtil.FromIo(folder);
        var candidates = new (string file, string args)[]
        {
            ("wt.exe", $"-d \"{dir.TrimEnd('\\')}\\.\""),
            ("powershell.exe", "-NoExit"),
            ("cmd.exe", string.Empty),
        };
        foreach (var (file, args) in candidates)
        {
            try
            {
                using Process? p = Process.Start(new ProcessStartInfo(file, args) { UseShellExecute = true, WorkingDirectory = dir });
                if (p != null || file == "wt.exe") return true;
            }
            catch (Exception)
            {
                // 다음 후보
            }
        }
        return false;
    }

    public static bool ShowProperties(string path)
    {
        return ShellNative.ShowProperties(path);
    }

    public static string CreateFolder(string parent, string name)
    {
        string? error = PathUtil.ValidateName(name);
        if (error != null) throw new ArgumentException(error);
        string target = Path.Combine(parent, name);
        string io = PathUtil.ToIo(target);
        if (Directory.Exists(io) || File.Exists(io)) throw new IOException("같은 이름의 항목이 이미 있습니다.");
        Directory.CreateDirectory(io);
        return target;
    }

    /// <summary>테스트용 훅: 대소문자 전용 폴더 이름 변경의 두 번째 이동 직전에 호출된다(실패 시 롤백 재현용).</summary>
    internal static Action<string, string>? BeforeCaseOnlySecondMoveHookForTest;

    public static string Rename(string path, string newName)
    {
        string? error = PathUtil.ValidateName(newName);
        if (error != null) throw new ArgumentException(error);
        path = PathUtil.Normalize(path);
        string parent = Path.GetDirectoryName(path) ?? throw new IOException("상위 폴더를 확인할 수 없습니다.");
        string target = Path.Combine(parent, newName);
        if (string.Equals(path, target, StringComparison.Ordinal)) return target;
        bool caseOnly = string.Equals(path, target, StringComparison.OrdinalIgnoreCase);
        string ioSrc = PathUtil.ToIo(path), ioDst = PathUtil.ToIo(target);
        bool isDir = Directory.Exists(ioSrc);
        if (!isDir && !File.Exists(ioSrc)) throw new FileNotFoundException("원본 항목을 찾을 수 없습니다.", path);
        if (!caseOnly && (Directory.Exists(ioDst) || File.Exists(ioDst))) throw new IOException("같은 이름의 항목이 이미 있습니다.");
        if (isDir)
        {
            if (caseOnly)
            {
                string temp = PathUtil.ToIo(Path.Combine(parent, "~qe_" + Guid.NewGuid().ToString("N")));
                Directory.Move(ioSrc, temp);
                try
                {
                    BeforeCaseOnlySecondMoveHookForTest?.Invoke(temp, ioDst);
                    Directory.Move(temp, ioDst);
                }
                catch (Exception ex)
                {
                    // 두 번째 이동이 실패하면 폴더가 ~qe_... 임시 이름으로 남지 않게 반드시 원래 이름으로 되돌린다.
                    try
                    {
                        Directory.Move(temp, ioSrc);
                    }
                    catch (Exception restoreEx)
                    {
                        throw new IOException($"대소문자 이름 변경에 실패했고 원래 이름으로 되돌리지도 못했습니다: {ex.Message} ({restoreEx.Message})", ex);
                    }
                    throw;
                }
            }
            else
            {
                Directory.Move(ioSrc, ioDst);
            }
        }
        else
        {
            File.Move(ioSrc, ioDst);
        }
        return target;
    }
}

/// <summary>Windows 탐색기와 비슷한 자연 정렬(숫자 부분을 수치로 비교).</summary>
public sealed class NaturalStringComparer : IComparer<string>
{
    public static readonly NaturalStringComparer Instance = new();

    public int Compare(string? x, string? y)
    {
        if (ReferenceEquals(x, y)) return 0;
        if (x is null) return -1;
        if (y is null) return 1;
        int i = 0, j = 0;
        while (i < x.Length && j < y.Length)
        {
            char cx = x[i], cy = y[j];
            if (char.IsDigit(cx) && char.IsDigit(cy))
            {
                int si = i, sj = j;
                while (si < x.Length && x[si] == '0') si++;
                while (sj < y.Length && y[sj] == '0') sj++;
                int ei = si, ej = sj;
                while (ei < x.Length && char.IsDigit(x[ei])) ei++;
                while (ej < y.Length && char.IsDigit(y[ej])) ej++;
                int lenX = ei - si, lenY = ej - sj;
                if (lenX != lenY) return lenX.CompareTo(lenY);
                for (int k = 0; k < lenX; k++)
                {
                    int d = x[si + k].CompareTo(y[sj + k]);
                    if (d != 0) return d;
                }
                i = ei;
                j = ej;
                continue;
            }
            int c = string.Compare(x, i, y, j, 1, StringComparison.CurrentCultureIgnoreCase);
            if (c != 0) return c;
            i++;
            j++;
        }
        return (x.Length - i).CompareTo(y.Length - j);
    }
}

/// <summary>파일 목록 정렬: 폴더 우선, 그다음 선택한 기준.</summary>
public sealed class FileItemComparer : IComparer<FileItem>
{
    public FileItemComparer(SortField field, bool descending)
    {
        Field = field;
        Descending = descending;
    }

    public SortField Field { get; }
    public bool Descending { get; }

    public int Compare(FileItem? a, FileItem? b)
    {
        if (ReferenceEquals(a, b)) return 0;
        if (a is null) return -1;
        if (b is null) return 1;
        if (a.IsDirectory != b.IsDirectory) return a.IsDirectory ? -1 : 1;
        int r = Field switch
        {
            SortField.Type => string.Compare(a.TypeName, b.TypeName, StringComparison.CurrentCultureIgnoreCase),
            SortField.Size => Nullable.Compare(a.Size, b.Size),
            SortField.Modified => Nullable.Compare(a.Modified, b.Modified),
            SortField.Path => NaturalStringComparer.Instance.Compare(a.ParentPath, b.ParentPath),
            _ => 0,
        };
        if (r == 0) r = NaturalStringComparer.Instance.Compare(a.Name, b.Name);
        return Descending ? -r : r;
    }

    public static void Sort(List<FileItem> items, SortField field, bool descending)
    {
        items.Sort(new FileItemComparer(field, descending));
    }
}
