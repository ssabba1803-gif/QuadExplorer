using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using QuadExplorer.Models;
using QuadExplorer.Services;
using Xunit;

namespace QuadExplorer.Tests;

/// <summary>4인 수렴(4차) 수정 회귀 테스트: 긴 경로 비교, 링크(재분석 지점) 폴더 비교·삭제, 대소문자 키 충돌.</summary>
public class Round4RegressionTests
{
    private static readonly DateTime T0 = new(2024, 1, 1, 12, 0, 0);

    private sealed class FakeRecycleBin : IRecycleBin
    {
        public void Recycle(string path)
        {
            string io = PathUtil.ToIo(path);
            if (Directory.Exists(io)) Directory.Delete(io, true);
            else File.Delete(io);
        }
    }

    private static Func<ConflictInfo, Task<ConflictDecision>> Always(ConflictAction a) =>
        _ => Task.FromResult(new ConflictDecision(a, true));

    private static FileItem F(string name, long size, DateTime time) => new(name, "/l/" + name, false, size, time);
    private static FileItem D(string name) => new(name, "/l/" + name, true, null, T0);

    private static bool TryCreateDirLink(string linkPath, string targetPath)
    {
        try { Directory.CreateSymbolicLink(linkPath, targetPath); return true; }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or PlatformNotSupportedException) { return false; }
    }

    private static bool TryCreateFileLink(string linkPath, string targetPath)
    {
        try { File.CreateSymbolicLink(linkPath, targetPath); return true; }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or PlatformNotSupportedException) { return false; }
    }

    private static bool PathEntryExists(string path)
    {
        if (File.Exists(path) || Directory.Exists(path)) return true;
        try { return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0; }
        catch (Exception) { }
        try { if (new FileInfo(path).LinkTarget != null) return true; } catch (Exception) { }
        try { if (new DirectoryInfo(path).LinkTarget != null) return true; } catch (Exception) { }
        return false;
    }

    // ---------------- 1. 260자 초과 경로: PathUtil.ToIo() 적용 ----------------

    private static string DeepRelativePath()
    {
        var parts = new List<string>();
        for (int i = 0; i < 6; i++) parts.Add($"seg{i}_" + new string('x', 40));
        return Path.Combine(parts.ToArray());
    }

    [Fact]
    public void LongPath_Over260Chars_CompareContentAndFolderTrees_Work()
    {
        using var tmp = new TempDir();
        string deep = DeepRelativePath();
        string lDir = tmp.Combine("L", deep);
        string rDir = tmp.Combine("R", deep);
        string lFile = Path.Combine(lDir, "same.txt");
        string rFile = Path.Combine(rDir, "same.txt");
        Assert.True(lFile.Length > 260, $"긴 경로여야 함({lFile.Length}자)");

        Directory.CreateDirectory(PathUtil.ToIo(lDir));
        Directory.CreateDirectory(PathUtil.ToIo(rDir));
        File.WriteAllText(PathUtil.ToIo(lFile), "hello");
        File.WriteAllText(PathUtil.ToIo(rFile), "hello");
        File.SetLastWriteTime(PathUtil.ToIo(lFile), T0);
        File.SetLastWriteTime(PathUtil.ToIo(rFile), T0);

        string leftRoot = tmp.Combine("L");
        string rightRoot = tmp.Combine("R");

        // 표시 경로(260자 초과, \\?\ 없음)를 그대로 넘겨도 비교가 동작해야 한다.
        Assert.True(CompareService.CompareContent(lFile, rFile, CancellationToken.None).Equal);
        Assert.Equal(CompareStatus.Same, CompareService.CompareFolderTrees(leftRoot, rightRoot, CompareMethod.SizeAndDate, CancellationToken.None));
        Assert.Equal(CompareStatus.Same, CompareService.CompareFolderTrees(leftRoot, rightRoot, CompareMethod.Content, CancellationToken.None));

        File.WriteAllText(PathUtil.ToIo(rFile), "HELLO");
        File.SetLastWriteTime(PathUtil.ToIo(rFile), T0);
        var cc = CompareService.CompareContent(lFile, rFile, CancellationToken.None);
        Assert.False(cc.Equal);
        Assert.Equal(0, cc.FirstDifferenceOffset);
        Assert.Equal(CompareStatus.Different, CompareService.CompareFolderTrees(leftRoot, rightRoot, CompareMethod.Content, CancellationToken.None));

        // 하위 깊은 폴더에 다른 항목이 추가되면 다름으로 판정
        string extra = Path.Combine(rDir, "extra.txt");
        File.WriteAllText(PathUtil.ToIo(extra), "x");
        Assert.Equal(CompareStatus.Different, CompareService.CompareFolderTrees(leftRoot, rightRoot, CompareMethod.SizeAndDate, CancellationToken.None));
    }

    // ---------------- 2a. 링크(재분석 지점) 폴더 비교 ----------------

    [Fact]
    public void FolderTrees_OneSideLinkFolder_IsNotReportedAsSame()
    {
        using var tmp = new TempDir();
        string target = tmp.Dir("target");
        tmp.File("target/a.txt", "x");
        tmp.File("L/sub/a.txt", "x");
        Directory.CreateDirectory(tmp.Combine("R"));
        if (!TryCreateDirLink(tmp.Combine("R", "sub"), target)) return;

        Assert.Equal(CompareStatus.Unknown,
            CompareService.CompareFolderTrees(tmp.Combine("L"), tmp.Combine("R"), CompareMethod.SizeAndDate, CancellationToken.None));
        // 반대 방향(왼쪽이 링크)도 같음으로 오판하지 않는다.
        Assert.Equal(CompareStatus.Unknown,
            CompareService.CompareFolderTrees(tmp.Combine("R"), tmp.Combine("L"), CompareMethod.SizeAndDate, CancellationToken.None));
    }

    [Fact]
    public void FolderTrees_BothLinkFolders_CompareLinkTargets()
    {
        using var tmp = new TempDir();
        string ta = tmp.Dir("targetA");
        string tb = tmp.Dir("targetB");
        tmp.File("targetA/a.txt", "x");
        tmp.File("targetB/a.txt", "y");
        Directory.CreateDirectory(tmp.Combine("L"));
        Directory.CreateDirectory(tmp.Combine("R"));
        if (!TryCreateDirLink(tmp.Combine("L", "sub"), ta)) return;
        if (!TryCreateDirLink(tmp.Combine("R", "sub"), ta)) return;

        // 양쪽 모두 링크이고 대상이 같으면 같음
        Assert.Equal(CompareStatus.Same,
            CompareService.CompareFolderTrees(tmp.Combine("L"), tmp.Combine("R"), CompareMethod.SizeAndDate, CancellationToken.None));

        // 대상이 다르면 다름(링크 안 내용은 따라 읽지 않는다)
        Directory.Delete(tmp.Combine("R", "sub"), false);
        if (!TryCreateDirLink(tmp.Combine("R", "sub"), tb)) return;
        Assert.Equal(CompareStatus.Different,
            CompareService.CompareFolderTrees(tmp.Combine("L"), tmp.Combine("R"), CompareMethod.SizeAndDate, CancellationToken.None));
    }

    // ---------------- 2b. 끊어진 심볼릭 링크 삭제 ----------------

    [Fact]
    public void DeletePermanent_DanglingFileLink_RemovesLinkOnly()
    {
        using var tmp = new TempDir();
        string keep = tmp.File("holder/keep.txt", "KEEP");
        string link = tmp.Combine("broken_file_link");
        if (!TryCreateFileLink(link, tmp.Combine("holder", "missing.txt"))) return;

        var svc = new OperationService(new FakeRecycleBin());
        var r = svc.Run(new OperationRequest(OperationKind.DeletePermanent, new[] { link }), Always(ConflictAction.Skip), null, CancellationToken.None);

        Assert.Empty(r.Errors);
        Assert.Equal(1, r.CompletedItems);
        Assert.False(PathEntryExists(link), "끊어진 파일 링크가 남아 있음");
        Assert.True(File.Exists(keep), "링크가 가리키던 위치의 다른 파일이 지워짐");
    }

    [Fact]
    public void DeletePermanent_DanglingDirectoryLink_RemovesLinkOnly()
    {
        using var tmp = new TempDir();
        string keep = tmp.File("holder/keep.txt", "KEEP");
        string link = tmp.Combine("broken_dir_link");
        if (!TryCreateDirLink(link, tmp.Combine("holder", "missing_dir"))) return;

        var svc = new OperationService(new FakeRecycleBin());
        var r = svc.Run(new OperationRequest(OperationKind.DeletePermanent, new[] { link }), Always(ConflictAction.Skip), null, CancellationToken.None);

        Assert.Empty(r.Errors);
        Assert.Equal(1, r.CompletedItems);
        Assert.False(PathEntryExists(link), "끊어진 폴더 링크가 남아 있음");
        Assert.True(File.Exists(keep), "링크 대상 폴더 안 파일이 지워짐");
    }

    [Fact]
    public void DeletePermanent_FolderWithLinks_RemovesLinksOnlyAndKeepsTargets()
    {
        using var tmp = new TempDir();
        string outside = tmp.Dir("outside");
        string keep = tmp.File("outside/keep.txt", "KEEP");
        string victim = tmp.Dir("victim");
        File.WriteAllText(Path.Combine(victim, "plain.txt"), "x");
        if (!TryCreateDirLink(Path.Combine(victim, "dirlink"), outside)) return;
        if (!TryCreateFileLink(Path.Combine(victim, "brokenfile"), Path.Combine(victim, "nope.txt"))) return;
        try { Directory.CreateSymbolicLink(Path.Combine(victim, "brokendir"), Path.Combine(victim, "nopedir")); }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or PlatformNotSupportedException) { return; }

        var svc = new OperationService(new FakeRecycleBin());
        var r = svc.Run(new OperationRequest(OperationKind.DeletePermanent, new[] { victim }), Always(ConflictAction.Skip), null, CancellationToken.None);

        Assert.Empty(r.Errors);
        Assert.False(PathEntryExists(victim), "삭제 대상 폴더(와 링크 루트)가 남아 있음");
        Assert.True(Directory.Exists(outside), "링크 대상 폴더가 지워짐");
        Assert.True(File.Exists(keep), "링크 대상 안 파일이 지워짐");
    }

    // ---------------- 3. 대소문자 구별 폴더 키 충돌 ----------------

    [Fact]
    public void Align_CaseOnlyDistinctNames_AreAllKept()
    {
        var rows = CompareService.Align(
            new[] { F("a.txt", 1, T0), F("A.txt", 2, T0) },
            new[] { F("a.txt", 1, T0) });

        Assert.Equal(2, rows.Count);
        var paired = rows.Single(r => r.IsPair);
        Assert.Equal("a.txt", paired.Left!.Name);
        Assert.Equal("a.txt", paired.Right!.Name);
        var only = rows.Single(r => !r.IsPair);
        Assert.Equal("A.txt", only.Left!.Name);
        Assert.Null(only.Right);
    }

    [Fact]
    public void Align_CaseOnlyDistinctNames_BothSides_ExactPairsFirst()
    {
        var rows = CompareService.Align(
            new[] { F("a.txt", 1, T0), F("A.txt", 2, T0) },
            new[] { F("A.txt", 2, T0), F("a.txt", 1, T0) });

        Assert.Equal(2, rows.Count);
        Assert.All(rows, r => Assert.True(r.IsPair));
        Assert.All(rows, r => Assert.Equal(r.Left!.Name, r.Right!.Name));
    }

    [Fact]
    public void Align_CaseOnlyAmbiguous_DoesNotMisPair()
    {
        var rows = CompareService.Align(
            new[] { F("a.txt", 1, T0), F("A.txt", 2, T0) },
            new[] { F("a.TXT", 1, T0) });

        Assert.Equal(3, rows.Count);
        Assert.All(rows, r => Assert.False(r.IsPair));
        Assert.Equal(2, rows.Count(r => r.Left != null));
        Assert.Equal(1, rows.Count(r => r.Right != null));
    }

    [Fact]
    public void Align_CaseOnlyFolderNames_AreAllKept()
    {
        var rows = CompareService.Align(new[] { D("Docs"), D("docs") }, new[] { D("docs") });

        Assert.Equal(2, rows.Count);
        Assert.Contains(rows, r => r.IsPair && r.Left!.Name == "docs");
        Assert.Contains(rows, r => !r.IsPair && r.Left!.Name == "Docs");
    }

    [Fact]
    public void FolderTrees_CaseOnlyDistinctEntries_AreNotCollapsed()
    {
        using var tmp = new TempDir();
        string l = tmp.Dir("L");
        string r = tmp.Dir("R");
        tmp.File("L/a.txt", "1");
        tmp.File("L/A.txt", "2");
        tmp.File("R/a.txt", "1");
        // 대소문자 구별 파일시스템이 아니면(Windows 기본 NTFS) 두 이름을 동시에 만들 수 없어 검증을 건너뛴다.
        if (Directory.GetFiles(l).Length != 2) return;

        // 왼쪽에만 있는 A.txt가 사라져 같음으로 오판하면 안 된다.
        Assert.Equal(CompareStatus.Different,
            CompareService.CompareFolderTrees(l, r, CompareMethod.SizeAndDate, CancellationToken.None));

        tmp.File("R/A.txt", "2");
        Assert.Equal(CompareStatus.Same,
            CompareService.CompareFolderTrees(l, r, CompareMethod.Content, CancellationToken.None));

        // 대소문자만 다른 짝(A.txt ↔ A.TXT)도 유일하면 짝지어 내용을 비교한다.
        File.Delete(Path.Combine(r, "A.txt"));
        tmp.File("R/A.TXT", "2");
        Assert.Equal(CompareStatus.Same,
            CompareService.CompareFolderTrees(l, r, CompareMethod.Content, CancellationToken.None));
        tmp.File("R/A.TXT", "9");
        Assert.Equal(CompareStatus.Different,
            CompareService.CompareFolderTrees(l, r, CompareMethod.Content, CancellationToken.None));
    }
}
