using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using QuadExplorer.Services;
using Xunit;

namespace QuadExplorer.Tests;

/// <summary>
/// 2027-01-02 자체 재점검 H1 회귀 테스트: 대상(목적지) 폴더 안의 링크(재분석 지점) 폴더·파일 보호.
/// 대상에 원본과 같은 이름의 심볼릭 링크·정션이 있으면 그 링크 대상을 따라 덮어쓰거나 원본을 지우지 않아야 한다.
/// </summary>
public class Round5RegressionTests
{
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

    // ---------------- (a) 대상에 동일 이름 디렉터리 심볼릭 링크가 있을 때 복사 ----------------

    [Fact]
    public void Copy_SameNameDestinationDirLink_IsRejectedAndKeepsLinkTargetAndSource()
    {
        using var tmp = new TempDir();
        string target = tmp.Dir("target");
        tmp.File("target/keep.txt", "KEEP");
        tmp.File("target/shared.txt", "ORIGINAL");
        string src = tmp.Dir("src");
        tmp.File("src/shared.txt", "NEW");
        tmp.File("src/added.txt", "ADDED");
        string dest = tmp.Dir("dest");
        if (!TryCreateDirLink(tmp.Combine("dest", "src"), target)) return;

        var svc = new OperationService(new FakeRecycleBin());
        var r = svc.Run(new OperationRequest(OperationKind.Copy, new[] { src }, dest), Always(ConflictAction.Overwrite), null, CancellationToken.None);

        Assert.Contains(r.Errors, e => e.Message.Contains("재분석 지점"));
        Assert.Equal("ORIGINAL", File.ReadAllText(tmp.Combine("target", "shared.txt")));
        Assert.False(File.Exists(tmp.Combine("target", "added.txt")), "링크 대상 폴더에 파일이 새로 복사됨!");
        Assert.Equal("KEEP", File.ReadAllText(tmp.Combine("target", "keep.txt")));
        Assert.True(File.ReadAllText(tmp.Combine("src", "shared.txt")) == "NEW", "원본 파일이 바뀜!");
        Assert.Equal("ADDED", File.ReadAllText(tmp.Combine("src", "added.txt")));
        Assert.True(PathEntryExists(tmp.Combine("dest", "src")), "대상 링크 자체가 사라짐");
        Assert.Equal(0, r.CompletedItems);
    }

    // ---------------- (b) 대상에 동일 이름 디렉터리 심볼릭 링크가 있을 때 이동 ----------------

    [Fact]
    public void Move_SameVolume_SameNameDestinationDirLink_IsRejectedAndKeepsSource()
    {
        using var tmp = new TempDir();
        string target = tmp.Dir("target");
        tmp.File("target/keep.txt", "KEEP");
        tmp.File("target/shared.txt", "ORIGINAL");
        string src = tmp.Dir("src");
        tmp.File("src/shared.txt", "NEW");
        tmp.File("src/added.txt", "ADDED");
        string dest = tmp.Dir("dest");
        if (!TryCreateDirLink(tmp.Combine("dest", "src"), target)) return;

        var svc = new OperationService(new FakeRecycleBin());
        var r = svc.Run(new OperationRequest(OperationKind.Move, new[] { src }, dest), Always(ConflictAction.Overwrite), null, CancellationToken.None);

        Assert.Contains(r.Errors, e => e.Message.Contains("재분석 지점"));
        Assert.Equal("ORIGINAL", File.ReadAllText(tmp.Combine("target", "shared.txt")));
        Assert.False(File.Exists(tmp.Combine("target", "added.txt")), "링크 대상으로 파일이 옮겨짐!");
        Assert.True(Directory.Exists(src), "원본 폴더가 삭제됨!");
        Assert.Equal("NEW", File.ReadAllText(tmp.Combine("src", "shared.txt")));
        Assert.Equal("ADDED", File.ReadAllText(tmp.Combine("src", "added.txt")));
        Assert.Equal(0, r.CompletedItems);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void DirectoryTree_DestinationDirLink_IsRejectedAndKeepsLinkTargetAndSource(bool isMove)
    {
        using var tmp = new TempDir();
        string target = tmp.Dir("target");
        tmp.File("target/keep.txt", "KEEP");
        tmp.File("target/shared.txt", "ORIGINAL");
        string src = tmp.Dir("src");
        tmp.File("src/shared.txt", "NEW");
        tmp.File("src/added.txt", "ADDED");
        string dest = tmp.Dir("dest");
        string dst = tmp.Combine("dest", "src");
        if (!TryCreateDirLink(dst, target)) return;

        var svc = new OperationService(new FakeRecycleBin());
        // 다른 볼륨 이동과 같은 폴더 트리 경로를 직접 실행한다.
        var r = svc.RunDirectoryTreeForTest(src, dst, isMove, Always(ConflictAction.Overwrite));

        Assert.Contains(r.Errors, e => e.Message.Contains("재분석 지점"));
        Assert.Equal("ORIGINAL", File.ReadAllText(tmp.Combine("target", "shared.txt")));
        Assert.False(File.Exists(tmp.Combine("target", "added.txt")), "링크 대상 폴더가 바뀜!");
        Assert.True(Directory.Exists(src), "원본 폴더가 삭제됨!");
        Assert.Equal("NEW", File.ReadAllText(tmp.Combine("src", "shared.txt")));
        Assert.Equal(0, r.CompletedItems);
    }

    // ---------------- (c) 대상 하위 디렉터리의 링크 ----------------

    [Fact]
    public void Copy_DestinationSubdirectoryLink_IsRejectedAndKeepsLinkTarget()
    {
        using var tmp = new TempDir();
        string target = tmp.Dir("target");
        tmp.File("target/shared.txt", "ORIGINAL");
        string src = tmp.Dir("src");
        tmp.File("src/other.txt", "OTHER");
        tmp.File("src/sub/shared.txt", "NEW");
        tmp.File("src/sub/added.txt", "ADDED");
        // 대상에 같은 이름 폴더가 이미 있고, 그 안의 하위 폴더가 링크다.
        Directory.CreateDirectory(tmp.Combine("dest", "src"));
        if (!TryCreateDirLink(tmp.Combine("dest", "src", "sub"), target)) return;

        var svc = new OperationService(new FakeRecycleBin());
        var r = svc.Run(new OperationRequest(OperationKind.Copy, new[] { src }, tmp.Dir("dest")), Always(ConflictAction.Overwrite), null, CancellationToken.None);

        Assert.Contains(r.Errors, e => e.Message.Contains("재분석 지점"));
        Assert.Equal("ORIGINAL", File.ReadAllText(tmp.Combine("target", "shared.txt")));
        Assert.False(File.Exists(tmp.Combine("target", "added.txt")), "하위 링크 대상 폴더로 파일이 복사됨!");
        Assert.True(File.ReadAllText(tmp.Combine("dest", "src", "other.txt")) == "OTHER", "링크와 무관한 형제 파일은 복사되어야 함");
        Assert.True(File.ReadAllText(tmp.Combine("src", "sub", "shared.txt")) == "NEW", "원본 파일이 바뀜!");
    }

    [Fact]
    public void Move_SameVolume_DestinationSubdirectoryLink_IsRejectedAndKeepsSource()
    {
        using var tmp = new TempDir();
        string target = tmp.Dir("target");
        tmp.File("target/shared.txt", "ORIGINAL");
        string src = tmp.Dir("src");
        tmp.File("src/sub/shared.txt", "NEW");
        tmp.File("src/sub/added.txt", "ADDED");
        string dest = tmp.Dir("dest");
        Directory.CreateDirectory(tmp.Combine("dest", "src"));
        if (!TryCreateDirLink(tmp.Combine("dest", "src", "sub"), target)) return;

        var svc = new OperationService(new FakeRecycleBin());
        var r = svc.Run(new OperationRequest(OperationKind.Move, new[] { src }, dest), Always(ConflictAction.Overwrite), null, CancellationToken.None);

        Assert.Contains(r.Errors, e => e.Message.Contains("재분석 지점"));
        Assert.Equal("ORIGINAL", File.ReadAllText(tmp.Combine("target", "shared.txt")));
        Assert.False(File.Exists(tmp.Combine("target", "added.txt")), "하위 링크 대상으로 파일이 옮겨짐!");
        Assert.True(File.ReadAllText(tmp.Combine("src", "sub", "shared.txt")) == "NEW", "원본 파일이 사라짐!");
        Assert.Equal("ADDED", File.ReadAllText(tmp.Combine("src", "sub", "added.txt")));
    }

    // ---------------- 2. 폴더 안 파일 심볼릭 링크 복사 ----------------

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void DirectoryTree_SourceFileLink_IsNotCopiedAsRegularFile(bool isMove)
    {
        using var tmp = new TempDir();
        string secret = tmp.File("outside/secret.txt", "SECRET");
        string src = tmp.Dir("src");
        tmp.File("src/normal.txt", "NORMAL");
        if (!TryCreateFileLink(tmp.Combine("src", "link.txt"), secret)) return;
        string dst = tmp.Combine("out", "src");

        var svc = new OperationService(new FakeRecycleBin());
        var r = svc.RunDirectoryTreeForTest(src, dst, isMove, Always(ConflictAction.Overwrite));

        Assert.Contains(r.Errors, e => e.Message.Contains("파일") && e.Message.Contains("재분석 지점"));
        Assert.False(PathEntryExists(tmp.Combine("out", "src", "link.txt")), "파일 링크가 일반 파일로 복제됨!");
        Assert.Equal("NORMAL", File.ReadAllText(tmp.Combine("out", "src", "normal.txt")));
        Assert.True(PathEntryExists(tmp.Combine("src", "link.txt")), "원본 파일 링크가 사라짐!");
        Assert.Equal("SECRET", File.ReadAllText(secret));
    }
}
