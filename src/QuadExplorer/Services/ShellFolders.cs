using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;

namespace QuadExplorer.Services;

/// <summary>폴더 트리 맨 위의 빠른 접근 항목 하나(바탕 화면·다운로드).</summary>
public sealed class QuickFolder
{
    public QuickFolder(string label, string path)
    {
        Label = label;
        Path = path;
    }

    /// <summary>화면에 보여 줄 이름.</summary>
    public string Label { get; }

    /// <summary>실제 폴더 경로(OneDrive 등으로 옮겨진 위치).</summary>
    public string Path { get; }
}

/// <summary>
/// 바탕 화면·다운로드처럼 Windows가 정하는 표준 폴더의 실제 경로를 찾는다.
/// Known Folder API(SHGetKnownFolderPath)는 OneDrive로 옮겨진 위치나 한글 Windows의 표시 이름과 관계없이
/// 실제 경로를 돌려준다. 존재하는 폴더만 돌려준다.
/// </summary>
public static class ShellFolders
{
    // FOLDERID_Desktop / FOLDERID_Downloads
    public static readonly Guid DesktopFolderId = new("B4BFCC3A-DB2C-424C-B029-7FE99A87C641");
    public static readonly Guid DownloadsFolderId = new("374DE290-123F-4565-9164-39C4925E467B");

    public const string DesktopLabel = "바탕 화면";
    public const string DownloadsLabel = "다운로드";

    /// <summary>현재 사용자의 바탕 화면·다운로드 폴더 중 실제로 있는 것. Windows가 아니면 빈 목록.</summary>
    public static IReadOnlyList<QuickFolder> GetQuickFolders()
    {
        if (!OperatingSystem.IsWindows()) return Array.Empty<QuickFolder>();
        return Resolve(
            TryGetKnownFolder,
            specialFolder =>
            {
                try { return Environment.GetFolderPath(specialFolder); }
                catch (Exception) { return null; }
            },
            () =>
            {
                try { return Environment.GetFolderPath(Environment.SpecialFolder.UserProfile); }
                catch (Exception) { return null; }
            },
            PathUtil.DirExists);
    }

    /// <summary>
    /// 경로 조회 방법을 인자로 받아 빠른 접근 목록을 만든다(테스트용).
    /// 알려진 폴더 조회 → 표준 폴더 대체 → (다운로드는) 사용자 폴더\Downloads 순으로 찾고,
    /// 비어 있거나 존재하지 않는 폴더는 뺀다.
    /// </summary>
    public static IReadOnlyList<QuickFolder> Resolve(
        Func<Guid, string?> knownFolder,
        Func<Environment.SpecialFolder, string?> specialFolder,
        Func<string?> userProfile,
        Func<string, bool> dirExists)
    {
        var list = new List<QuickFolder>();

        string? desktop = TryCall(() => knownFolder(DesktopFolderId));
        if (string.IsNullOrWhiteSpace(desktop)) desktop = TryCall(() => specialFolder(Environment.SpecialFolder.DesktopDirectory));
        Add(list, DesktopLabel, desktop, dirExists);

        string? downloads = TryCall(() => knownFolder(DownloadsFolderId));
        if (string.IsNullOrWhiteSpace(downloads))
        {
            string? profile = TryCall(userProfile);
            if (!string.IsNullOrWhiteSpace(profile)) downloads = Path.Combine(profile, "Downloads");
        }
        Add(list, DownloadsLabel, downloads, dirExists);

        return list;
    }

    private static void Add(List<QuickFolder> list, string label, string? path, Func<string, bool> dirExists)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        string normalized;
        try { normalized = PathUtil.Normalize(path.Trim()); }
        catch (Exception) { return; }
        if (string.IsNullOrWhiteSpace(normalized)) return;
        if (list.Exists(f => PathUtil.PathEquals(f.Path, normalized))) return;
        bool exists;
        try { exists = dirExists(normalized); }
        catch (Exception) { return; }
        if (!exists) return;
        list.Add(new QuickFolder(label, normalized));
    }

    private static string? TryCall(Func<string?> get)
    {
        try { return get(); }
        catch (Exception) { return null; }
    }

    /// <summary>SHGetKnownFolderPath로 표준 폴더의 실제 경로를 읽는다. 실패하면 null.</summary>
    private static string? TryGetKnownFolder(Guid folderId)
    {
        if (!OperatingSystem.IsWindows()) return null;
        IntPtr buffer = IntPtr.Zero;
        try
        {
            Guid id = folderId;
            int hr = SHGetKnownFolderPath(ref id, 0, IntPtr.Zero, out buffer);
            if (hr != 0 || buffer == IntPtr.Zero) return null;
            string? path = Marshal.PtrToStringUni(buffer);
            return string.IsNullOrWhiteSpace(path) ? null : path;
        }
        catch (Exception)
        {
            return null;
        }
        finally
        {
            if (buffer != IntPtr.Zero) Marshal.FreeCoTaskMem(buffer);
        }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int SHGetKnownFolderPath(ref Guid rfid, uint dwFlags, IntPtr hToken, out IntPtr ppszPath);
}
