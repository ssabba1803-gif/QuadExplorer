using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using QuadExplorer.Services;
using Xunit;

namespace QuadExplorer.Tests;

/// <summary>공통 안정성 수정(C-1·C-2·C-5 + 대소문자 폴더 rename 롤백 + 완료 요약 토스트) 회귀 테스트.</summary>
[Collection("FileDiffServiceHooks")]
public class Round2RegressionTests
{
    private sealed class FakeRecycleBin : IRecycleBin
    {
        public void Recycle(string path)
        {
            if (Directory.Exists(path)) Directory.Delete(path, true);
            else File.Delete(path);
        }
    }

    private static Func<ConflictInfo, Task<ConflictDecision>> Always(ConflictAction a) =>
        _ => Task.FromResult(new ConflictDecision(a, true));

    // ---------------- C-1: 20MB 바이트 TOCTOU 제거 ----------------

    [Fact]
    public void ReadAllShared_StopsAtMaxBytesPlusOne()
    {
        using var tmp = new TempDir();
        string big = tmp.Combine("big.txt");
        byte[] data = new byte[2 * 1024 * 1024];
        new Random(7).NextBytes(data);
        File.WriteAllBytes(big, data);

        const long limit = 1024 * 1024;
        byte[]? result = FileDiffService.ReadAllShared(big, limit, out long totalRead);
        Assert.Null(result);
        Assert.Equal(limit + 1, totalRead);

        // 한도 이하 파일은 그대로 전부 읽는다.
        string small = tmp.Combine("small.txt");
        byte[] smallBytes = Encoding.UTF8.GetBytes("hello");
        File.WriteAllBytes(small, smallBytes);
        Assert.Equal(smallBytes, FileDiffService.ReadAllShared(small, 5, out long readSmall));
        Assert.Equal(5, readSmall);

        // 한도를 정확히 채우는 파일은 초과가 아니므로 성공한다.
        Assert.Equal(smallBytes, FileDiffService.ReadAllShared(small, 5, out long readExact));
        Assert.Equal(5, readExact);
        Assert.Null(FileDiffService.ReadAllShared(small, 4, out long readOver));
        Assert.Equal(5, readOver);
    }

    [Fact]
    public void FileDiff_FileGrowsAfterSizeCheck_UsesSizeSummaryInsteadOfReadingAll()
    {
        using var tmp = new TempDir();
        string left = tmp.File("left.txt", "line 1\nline 2\n");
        string right = tmp.File("right.txt", "line 1\nline 2\n");

        bool grew = false;
        FileDiffService.AfterSizeCheckHookForTest = path =>
        {
            if (grew || !string.Equals(PathUtil.ToIo(left), path, StringComparison.Ordinal)) return;
            grew = true;
            // 크기 검사 뒤 다른 프로그램이 파일에 계속 쓰는 상황(TOCTOU)을 재현한다.
            using var fs = new FileStream(left, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            byte[] chunk = Encoding.ASCII.GetBytes(new string('a', 1024 * 1024));
            long target = FileDiffService.MaxTextBytes + 4096;
            for (long written = 0; written < target; written += chunk.Length) fs.Write(chunk, 0, chunk.Length);
        };

        var sw = Stopwatch.StartNew();
        FileDiffDocument doc;
        try
        {
            doc = FileDiffService.Load(left, right, CancellationToken.None);
        }
        finally
        {
            FileDiffService.AfterSizeCheckHookForTest = null;
        }
        sw.Stop();

        Assert.True(grew);
        Assert.True(new FileInfo(left).Length > FileDiffService.MaxTextBytes);
        Assert.True(doc.IsBinary);
        Assert.False(doc.BinaryEqual);
        Assert.Contains("20MB", doc.Message);
        Assert.True(sw.ElapsedMilliseconds < 20000, $"20MB+ 성장 파일 요약이 너무 오래 걸림: {sw.ElapsedMilliseconds}ms");
    }

    // ---------------- 대소문자 폴더 rename 롤백 ----------------

    [Fact]
    public void Rename_CaseOnlyFolder_SecondMoveFails_RollsBackToOriginalName()
    {
        using var tmp = new TempDir();
        string dir = tmp.Dir("Folder");
        tmp.File("Folder/inner.txt", "keep");

        FileSystemService.BeforeCaseOnlySecondMoveHookForTest = (_, _) => throw new IOException("두 번째 이동 실패(테스트).");
        try
        {
            IOException ex = Assert.Throws<IOException>(() => FileSystemService.Rename(dir, "folder"));
            Assert.Contains("두 번째 이동 실패", ex.Message);
        }
        finally
        {
            FileSystemService.BeforeCaseOnlySecondMoveHookForTest = null;
        }

        Assert.True(Directory.Exists(dir), "원래 이름 폴더가 복원되지 않음");
        Assert.Equal("keep", File.ReadAllText(Path.Combine(dir, "inner.txt")));
        Assert.DoesNotContain(Directory.EnumerateFileSystemEntries(tmp.Path), p => Path.GetFileName(p).StartsWith("~qe_", StringComparison.Ordinal));
    }

    [Fact]
    public void Rename_CaseOnlyFolder_SucceedsWithoutTempLeftover()
    {
        using var tmp = new TempDir();
        string dir = tmp.Dir("MixedCase");
        tmp.File("MixedCase/a.txt", "A");

        string result = FileSystemService.Rename(dir, "mixedcase");

        Assert.EndsWith("mixedcase", result);
        Assert.Equal("A", File.ReadAllText(Path.Combine(result, "a.txt")));
        Assert.DoesNotContain(Directory.EnumerateFileSystemEntries(tmp.Path), p => Path.GetFileName(p).StartsWith("~qe_", StringComparison.Ordinal));
        Assert.Single(Directory.EnumerateFileSystemEntries(tmp.Path));
    }

    // ---------------- C-2: 설정 고유 tmp + 실패 전파 / 잔존 .quad-*.tmp 정리 ----------------

    [Fact]
    public void Settings_Save_UsesUniqueTempAndLeavesOnlySettingsFile()
    {
        using var tmp = new TempDir();
        string dir = tmp.Dir("cfg");
        string file = Path.Combine(dir, "settings.json");
        var s = new SettingsService(file);
        s.Load();
        s.Current.TreeWidth = 300;

        Assert.True(s.Save());
        Assert.Null(s.LastSaveError);
        Assert.True(s.Save()); // 반복 저장도 같은 임시 이름을 쓰지 않고 정상 동작해야 한다.

        Assert.Equal(new[] { "settings.json" }, Directory.GetFiles(dir).Select(Path.GetFileName).OrderBy(n => n));
        Assert.False(File.Exists(file + ".tmp"));
        Assert.Equal(300, new SettingsService(file).Load().TreeWidth);
    }

    [Fact]
    public void Settings_SaveFailure_IsReportedAndCleansTemp()
    {
        using var tmp = new TempDir();
        string dir = tmp.Dir("cfg");
        string file = Path.Combine(dir, "settings.json");
        Directory.CreateDirectory(file); // settings.json 자리에 폴더를 두어 원자적 교체(Move)가 실패하게 만든다.

        var s = new SettingsService(file);
        s.Load();
        Exception? reported = null;
        s.SaveFailed += ex => reported = ex;

        bool ok = s.Save();

        Assert.False(ok);
        Assert.NotNull(s.LastSaveError);
        Assert.NotNull(reported);
        Assert.Same(s.LastSaveError, reported);
        Assert.DoesNotContain(Directory.GetFiles(dir), f => TempFileCleanup.IsQuadTempName(Path.GetFileName(f)));
    }

    [Fact]
    public void TempFileCleanup_RemovesOnlyStaleQuadTempFiles_TopLevelOnly()
    {
        using var tmp = new TempDir();
        DateTime now = new DateTime(2026, 12, 31, 12, 0, 0, DateTimeKind.Utc);
        DateTime old = now.AddHours(-25);
        DateTime fresh = now.AddHours(-1);

        string oldQuad = tmp.File(".quad-1234-0123456789abcdef0123456789abcdef.tmp", "x");
        string oldSettings = tmp.File(".quad-settings-1234-0123456789abcdef0123456789abcdef.tmp", "x");
        string freshQuad = tmp.File(".quad-5678-fedcba9876543210fedcba9876543210.tmp", "x");
        string oldOther = tmp.File("other.tmp", "x");
        string oldWrongExt = tmp.File(".quad-1234-0123456789abcdef0123456789abcdef.txt", "x");
        string sub = tmp.Dir("sub");
        string oldNested = tmp.File("sub/.quad-1234-0123456789abcdef0123456789abcdef.tmp", "x");
        File.SetLastWriteTimeUtc(oldQuad, old);
        File.SetLastWriteTimeUtc(oldSettings, old);
        File.SetLastWriteTimeUtc(freshQuad, fresh);
        File.SetLastWriteTimeUtc(oldOther, old);
        File.SetLastWriteTimeUtc(oldWrongExt, old);
        File.SetLastWriteTimeUtc(oldNested, old);

        int removed = TempFileCleanup.CleanupStale(tmp.Path, TimeSpan.FromHours(24), now);

        Assert.Equal(2, removed);
        Assert.False(File.Exists(oldQuad));
        Assert.False(File.Exists(oldSettings));
        Assert.True(File.Exists(freshQuad));
        Assert.True(File.Exists(oldOther));
        Assert.True(File.Exists(oldWrongExt));
        Assert.True(File.Exists(oldNested));
        Assert.True(Directory.Exists(sub));
        Assert.Equal(0, TempFileCleanup.CleanupStale(Path.Combine(tmp.Path, "missing"), TimeSpan.FromHours(24), now));
    }

    [Fact]
    public void Copy_CleansStaleQuadTempInDestination_ButKeepsFresh()
    {
        using var tmp = new TempDir();
        string src = tmp.File("s/a.txt", "A");
        string dest = tmp.Dir("dest");
        string stale = tmp.File("dest/.quad-1234-0123456789abcdef0123456789abcdef.tmp", "stale");
        string fresh = tmp.File("dest/.quad-5678-fedcba9876543210fedcba9876543210.tmp", "fresh");
        File.SetLastWriteTimeUtc(stale, DateTime.UtcNow.AddHours(-30));

        var svc = new OperationService(new FakeRecycleBin());
        var r = svc.Run(new OperationRequest(OperationKind.Copy, new[] { src }, dest), Always(ConflictAction.Skip), null, CancellationToken.None);

        Assert.Empty(r.Errors);
        Assert.Equal(1, r.CompletedItems);
        Assert.Equal("A", File.ReadAllText(Path.Combine(dest, "a.txt")));
        Assert.False(File.Exists(stale));
        Assert.True(File.Exists(fresh));
    }

    // ---------------- C-5: 충돌 대화상자 대기 전/후 취소 확인 ----------------

    [Fact]
    public void Conflict_CancelledWhileWaitingForDialog_DoesNotOverwriteAndReportsCancelled()
    {
        using var tmp = new TempDir();
        string src = tmp.File("s/x.txt", "new");
        string target = tmp.File("t/x.txt", "old");
        using var cts = new CancellationTokenSource();

        var svc = new OperationService(new FakeRecycleBin());
        var r = svc.Run(new OperationRequest(OperationKind.Copy, new[] { src }, tmp.Combine("t")),
            _ =>
            {
                // 대화상자를 기다리는 동안 사용자가 취소를 누른 상황.
                cts.Cancel();
                return Task.FromResult(new ConflictDecision(ConflictAction.Overwrite, false));
            },
            null, cts.Token);

        Assert.True(r.Cancelled);
        Assert.Equal(0, r.CompletedItems);
        Assert.Equal("old", File.ReadAllText(target));
        Assert.Equal(new[] { "x.txt" }, Directory.GetFiles(tmp.Combine("t")).Select(Path.GetFileName));
    }

    // ---------------- 완료 요약 토스트 문구 ----------------

    [Fact]
    public void CompletionSummary_Format()
    {
        var copy = new OperationRequest(OperationKind.Copy, new[] { "a" }, "dest");
        var result = new OperationResult { CompletedItems = 12 };
        Assert.Equal("복사 12개 · 실패 0 · 3.2초", CompletionSummary.Format(copy, result, TimeSpan.FromSeconds(3.24)));

        var move = new OperationRequest(OperationKind.Move, new[] { "a" }, "dest");
        result.Errors.Add(new OperationError("a", "err"));
        result.SkippedItems = 2;
        Assert.Equal("이동 12개 · 실패 1 · 건너뜀 2 · 1분 5초", CompletionSummary.Format(move, result, TimeSpan.FromSeconds(65)));

        var recycle = new OperationRequest(OperationKind.Recycle, new[] { "a" });
        var cancelled = new OperationResult { CompletedItems = 0, Cancelled = true };
        Assert.Equal("휴지통으로 이동 0개 · 실패 0 · 취소됨 · 0.0초", CompletionSummary.Format(recycle, cancelled, TimeSpan.Zero));
    }
}
