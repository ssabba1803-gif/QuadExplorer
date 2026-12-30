using System;
using System.Collections.Generic;
using System.IO;
using QuadExplorer.Services;
using Xunit;

namespace QuadExplorer.Tests;

public class ShellFoldersTests
{
    private static Func<Environment.SpecialFolder, string?> NoSpecialFolder => _ => null;
    private static Func<string?> NoProfile => () => null;

    [Fact]
    public void Resolve_UsesKnownFolderPaths_ForDesktopAndDownloads()
    {
        using var tmp = new TempDir();
        string desktop = tmp.Dir(Path.Combine("OneDrive", "바탕 화면"));
        string downloads = tmp.Dir(Path.Combine("OneDrive", "다운로드"));
        var listed = new List<Guid>();

        IReadOnlyList<QuickFolder> folders = ShellFolders.Resolve(
            id =>
            {
                listed.Add(id);
                if (id == ShellFolders.DesktopFolderId) return desktop;
                if (id == ShellFolders.DownloadsFolderId) return downloads;
                return null;
            },
            _ => throw new InvalidOperationException("알려진 폴더가 있으면 대체 경로를 읽지 않는다"),
            () => throw new InvalidOperationException("알려진 폴더가 있으면 사용자 폴더를 읽지 않는다"),
            Directory.Exists);

        Assert.Equal(new[] { ShellFolders.DesktopFolderId, ShellFolders.DownloadsFolderId }, listed);
        Assert.Equal(2, folders.Count);
        Assert.Equal(ShellFolders.DesktopLabel, folders[0].Label);
        Assert.Equal(PathUtil.Normalize(desktop), folders[0].Path);
        Assert.Equal(ShellFolders.DownloadsLabel, folders[1].Label);
        Assert.Equal(PathUtil.Normalize(downloads), folders[1].Path);
    }

    [Fact]
    public void Resolve_FallsBackToSpecialFolder_AndProfileDownloads()
    {
        using var tmp = new TempDir();
        string desktop = tmp.Dir("Desktop");
        string profileDownloads = tmp.Dir("Downloads");

        IReadOnlyList<QuickFolder> folders = ShellFolders.Resolve(
            _ => null,
            sf => sf == Environment.SpecialFolder.DesktopDirectory ? desktop : null,
            () => tmp.Path,
            Directory.Exists);

        Assert.Equal(2, folders.Count);
        Assert.Equal(PathUtil.Normalize(desktop), folders[0].Path);
        Assert.Equal(ShellFolders.DownloadsLabel, folders[1].Label);
        Assert.Equal(PathUtil.Normalize(profileDownloads), folders[1].Path);
    }

    [Fact]
    public void Resolve_SkipsFoldersThatDoNotExist()
    {
        using var tmp = new TempDir();
        string missing = tmp.Combine("missing");
        string missingDownloads = tmp.Combine("profile", "Downloads");

        IReadOnlyList<QuickFolder> folders = ShellFolders.Resolve(
            id => id == ShellFolders.DesktopFolderId ? missing : missingDownloads,
            _ => missing,
            () => tmp.Combine("profile"),
            Directory.Exists);

        Assert.Empty(folders);
    }

    [Fact]
    public void Resolve_TrimsTrailingSeparator_AndSkipsDuplicatePaths()
    {
        using var tmp = new TempDir();
        string same = tmp.Dir("same");
        string withSeparator = same + Path.DirectorySeparatorChar;

        IReadOnlyList<QuickFolder> folders = ShellFolders.Resolve(
            _ => withSeparator,
            _ => null,
            NoProfile,
            Directory.Exists);

        Assert.Single(folders);
        Assert.Equal(ShellFolders.DesktopLabel, folders[0].Label);
        Assert.Equal(PathUtil.Normalize(same), folders[0].Path);
        Assert.False(folders[0].Path.EndsWith(Path.DirectorySeparatorChar));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Resolve_IgnoresEmptyPaths(string? empty)
    {
        IReadOnlyList<QuickFolder> folders = ShellFolders.Resolve(_ => empty, _ => null, NoProfile, _ => true);
        Assert.Empty(folders);
    }

    [Fact]
    public void Resolve_TreatsLookupErrorsAsMissing()
    {
        using var tmp = new TempDir();
        string desktop = tmp.Dir("Desktop");

        IReadOnlyList<QuickFolder> folders = ShellFolders.Resolve(
            id =>
            {
                if (id == ShellFolders.DesktopFolderId) throw new InvalidOperationException("레지스트리 오류");
                return null;
            },
            sf => sf == Environment.SpecialFolder.DesktopDirectory ? desktop : null,
            () => tmp.Path,
            Directory.Exists);

        // 바탕 화면은 알려진 폴더 조회가 실패해도 표준 폴더 대체 경로로 찾는다. Downloads 폴더는 없으므로 빠진다.
        Assert.Single(folders);
        Assert.Equal(ShellFolders.DesktopLabel, folders[0].Label);
        Assert.Equal(PathUtil.Normalize(desktop), folders[0].Path);
    }

    [Fact]
    public void GetQuickFolders_ReturnsOnlyExistingFolders()
    {
        IReadOnlyList<QuickFolder> folders = ShellFolders.GetQuickFolders();

        if (!OperatingSystem.IsWindows())
        {
            Assert.Empty(folders);
            return;
        }
        Assert.True(folders.Count <= 2);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (QuickFolder f in folders)
        {
            Assert.True(Directory.Exists(f.Path), f.Path);
            Assert.Contains(f.Label, new[] { ShellFolders.DesktopLabel, ShellFolders.DownloadsLabel });
            Assert.True(seen.Add(f.Path), "중복: " + f.Path);
        }
    }
}
