using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using QuadExplorer.Services;
using Xunit;

namespace QuadExplorer.Tests;

/// <summary>FileDiffService의 정적 테스트 훅(AfterSizeCheckHookForTest·ReadAllSharedHookForTest)을 쓰는 테스트는 서로 병렬로 돌지 않게 묶는다.</summary>
[CollectionDefinition("FileDiffServiceHooks")]
public class FileDiffServiceHooksCollection
{
}

/// <summary>3차 수렴 후속 수정(임시 파일 정리 범위 축소·Diff 왼쪽 초과 조기 요약·설정 LastSaveError lock) 회귀 테스트.</summary>
[Collection("FileDiffServiceHooks")]
public class Round3RegressionTests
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

    private const string Guid32A = "0123456789abcdef0123456789abcdef";
    private const string Guid32B = "fedcba9876543210fedcba9876543210";

    // ---------------- 1. TempFileCleanup: 앱이 만든 형식만 지운다 ----------------

    [Fact]
    public void TempFileCleanup_DeletesOnlyAppOwnedStaleTemp_KeepsSimilarUserFiles()
    {
        using var tmp = new TempDir();
        DateTime now = new DateTime(2026, 12, 31, 12, 0, 0, DateTimeKind.Utc);
        DateTime old = now.AddHours(-25);
        DateTime fresh = now.AddHours(-1);

        // 앱이 실제로 만드는 현재 형식(헬퍼로 생성) + 실제로 만들었던 레거시 복사 임시 파일.
        string appCopy = tmp.File(Path.GetFileName(TempFileCleanup.NewTempPath(tmp.Path)), "x");
        string appSettings = tmp.File(Path.GetFileName(TempFileCleanup.NewTempPath(tmp.Path, TempFileCleanup.SettingsTag)), "x");
        string legacyCopy = tmp.File(".quad-0123456789abcdef.tmp", "x");
        // 아직 어리면 앱 형식이어도 남긴다.
        string freshApp = tmp.File(Path.GetFileName(TempFileCleanup.NewTempPath(tmp.Path)), "x");

        // 이름만 비슷한 사용자 파일 — 24시간이 지나도 절대 지우면 안 된다.
        string[] userFiles =
        {
            ".quad-important.tmp",
            ".quad-notes.tmp",
            ".quad-backup-2026.tmp",
            ".quad-old-1.tmp",
            ".quad-settings-1-abc.tmp",
            ".quad-tmp-0123456789abcdef.tmp",
            ".quad-0123456789abcde.tmp",   // 16진수 15자리(레거시 형식보다 짧음)
            ".quad-0123456789abcdef0.tmp", // 16진수 17자리
            ".quad-1234-0123456789abcdef.tmp", // guid 16자리(현재 형식의 32자리가 아님)
            ".quad-1234-" + Guid32A + "0.tmp", // guid 33자리
            ".quad-settings-1234-" + Guid32A.Substring(0, 16) + ".tmp",
            ".quad-abc-1234-" + Guid32A + ".tmp", // 등록되지 않은 태그
        };
        var userPaths = userFiles.Select(n => tmp.File(n, "user")).ToList();

        foreach (string p in new[] { appCopy, appSettings, legacyCopy }.Concat(userPaths)) File.SetLastWriteTimeUtc(p, old);
        File.SetLastWriteTimeUtc(freshApp, fresh);

        int removed = TempFileCleanup.CleanupStale(tmp.Path, TempFileCleanup.DefaultMaxAge, now);

        Assert.Equal(3, removed);
        Assert.False(File.Exists(appCopy));
        Assert.False(File.Exists(appSettings));
        Assert.False(File.Exists(legacyCopy));
        Assert.True(File.Exists(freshApp));
        foreach (string p in userPaths)
        {
            Assert.True(File.Exists(p), $"사용자 파일이 삭제됨: {Path.GetFileName(p)}");
            Assert.Equal("user", File.ReadAllText(p));
        }
    }

    [Fact]
    public void TempFileCleanup_AppTempInSubfolder_IsNotTouched()
    {
        using var tmp = new TempDir();
        DateTime now = new DateTime(2026, 12, 31, 12, 0, 0, DateTimeKind.Utc);
        string nested = tmp.File("sub/.quad-1234-" + Guid32A + ".tmp", "x");
        File.SetLastWriteTimeUtc(nested, now.AddHours(-25));

        Assert.Equal(0, TempFileCleanup.CleanupStale(tmp.Path, TempFileCleanup.DefaultMaxAge, now));
        Assert.True(File.Exists(nested));
        Assert.Equal(0, TempFileCleanup.CleanupStale(Path.Combine(tmp.Path, "missing"), TempFileCleanup.DefaultMaxAge, now));
    }

    [Fact]
    public void TempFileCleanup_LegacySettingsJsonTmp_OnlyRemovedWhenExplicitlyRequested()
    {
        using var tmp = new TempDir();
        DateTime now = new DateTime(2026, 12, 31, 12, 0, 0, DateTimeKind.Utc);
        DateTime old = now.AddHours(-25);
        string legacy = tmp.File("settings.json.tmp", "legacy");
        File.SetLastWriteTimeUtc(legacy, old);

        // 일반 폴더 정리(복사 대상 등)에서는 같은 이름의 사용자 파일을 지우지 않는다.
        Assert.Equal(0, TempFileCleanup.CleanupStale(tmp.Path, TempFileCleanup.DefaultMaxAge, now));
        Assert.True(File.Exists(legacy));

        // 앱 데이터 폴더 정리에서만 명시적으로 함께 지운다.
        Assert.Equal(1, TempFileCleanup.CleanupStale(tmp.Path, TempFileCleanup.DefaultMaxAge, now, includeLegacySettingsTemp: true));
        Assert.False(File.Exists(legacy));

        // 어린 레거시 파일은 명시적 정리에서도 남긴다.
        string fresh = tmp.File("settings.json.tmp", "fresh");
        File.SetLastWriteTimeUtc(fresh, now.AddHours(-1));
        Assert.Equal(0, TempFileCleanup.CleanupStale(tmp.Path, TempFileCleanup.DefaultMaxAge, now, includeLegacySettingsTemp: true));
        Assert.True(File.Exists(fresh));
    }

    [Fact]
    public void NewTempPath_FormatsMatchCleanupMatcher_AndUnknownTagRejected()
    {
        using var tmp = new TempDir();
        string copyName = Path.GetFileName(TempFileCleanup.NewTempPath(tmp.Path));
        string settingsName = Path.GetFileName(TempFileCleanup.NewTempPath(tmp.Path, TempFileCleanup.SettingsTag));

        string pid = Environment.ProcessId.ToString();
        Assert.StartsWith(".quad-" + pid + "-", copyName);
        Assert.StartsWith(".quad-settings-" + pid + "-", settingsName);
        Assert.EndsWith(".tmp", copyName);
        Assert.Equal(".quad-".Length + pid.Length + 1 + 32 + ".tmp".Length, copyName.Length);
        Assert.Equal(".quad-settings-".Length + pid.Length + 1 + 32 + ".tmp".Length, settingsName.Length);
        Assert.True(TempFileCleanup.IsQuadTempName(copyName));
        Assert.True(TempFileCleanup.IsQuadTempName(settingsName));
        Assert.NotEqual(copyName, Path.GetFileName(TempFileCleanup.NewTempPath(tmp.Path)));

        // 등록되지 않은 태그는 생성도 정리도 되지 않는다(생성 형식과 매칭 정규식을 같은 목록으로 관리).
        Assert.Throws<ArgumentException>(() => TempFileCleanup.NewTempPath(tmp.Path, "notes"));

        Assert.False(TempFileCleanup.IsQuadTempName(""));
        Assert.False(TempFileCleanup.IsQuadTempName(".quad-important.tmp"));
        Assert.False(TempFileCleanup.IsQuadTempName(".quad-notes.tmp"));
        Assert.False(TempFileCleanup.IsQuadTempName(".quad-backup-2026.tmp"));
        Assert.False(TempFileCleanup.IsQuadTempName(".quad-settings-1-abc.tmp"));
        Assert.False(TempFileCleanup.IsQuadTempName(".quad-1234-" + Guid32A + ".txt"));
        Assert.True(TempFileCleanup.IsQuadTempName(".quad-0123456789abcdef.tmp")); // 레거시 복사 임시 파일
    }

    [Fact]
    public void Copy_CleansOnlyAppOwnedStaleTempInDestination_KeepsSimilarUserFiles()
    {
        using var tmp = new TempDir();
        string src = tmp.File("s/a.txt", "A");
        string dest = tmp.Dir("dest");
        string staleApp = tmp.File("dest/.quad-1234-" + Guid32A + ".tmp", "stale");
        string staleLegacy = tmp.File("dest/.quad-0123456789abcdef.tmp", "stale");
        string freshApp = tmp.File("dest/.quad-1234-" + Guid32B + ".tmp", "fresh");
        string userImportant = tmp.File("dest/.quad-important.tmp", "user");
        string userNotes = tmp.File("dest/.quad-notes.tmp", "user");
        string userBackup = tmp.File("dest/.quad-backup-2026.tmp", "user");
        string userSettingsTmp = tmp.File("dest/settings.json.tmp", "user");
        DateTime old = DateTime.UtcNow.AddHours(-30);
        foreach (string p in new[] { staleApp, staleLegacy, userImportant, userNotes, userBackup, userSettingsTmp }) File.SetLastWriteTimeUtc(p, old);

        var svc = new OperationService(new FakeRecycleBin());
        var r = svc.Run(new OperationRequest(OperationKind.Copy, new[] { src }, dest), Always(ConflictAction.Skip), null, CancellationToken.None);

        Assert.Empty(r.Errors);
        Assert.Equal(1, r.CompletedItems);
        Assert.Equal("A", File.ReadAllText(Path.Combine(dest, "a.txt")));
        Assert.False(File.Exists(staleApp));
        Assert.False(File.Exists(staleLegacy));
        Assert.True(File.Exists(freshApp));
        Assert.Equal("user", File.ReadAllText(userImportant));
        Assert.Equal("user", File.ReadAllText(userNotes));
        Assert.Equal("user", File.ReadAllText(userBackup));
        Assert.Equal("user", File.ReadAllText(userSettingsTmp));
    }

    // ---------------- 2. Diff: 왼쪽이 한도를 넘으면 오른쪽을 버퍼링하지 않고 조기 요약 ----------------

    [Fact]
    public void FileDiff_LeftExceedsLimit_SkipsBufferingRightFile()
    {
        using var tmp = new TempDir();
        string left = tmp.File("left.txt", "line 1\nline 2\n");
        string right = tmp.File("right.txt", "line 1\nline 2\n");
        string ioLeft = PathUtil.ToIo(left);
        string ioRight = PathUtil.ToIo(right);

        var readPaths = new List<string>();
        bool grew = false;
        FileDiffService.AfterSizeCheckHookForTest = path =>
        {
            if (grew || !string.Equals(ioLeft, path, StringComparison.Ordinal)) return;
            grew = true;
            // 크기 검사 뒤 왼쪽 파일이 20MB를 넘도록 커지는 TOCTOU 상황.
            using var fs = new FileStream(left, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            byte[] chunk = Encoding.ASCII.GetBytes(new string('a', 1024 * 1024));
            long target = FileDiffService.MaxTextBytes + 4096;
            for (long written = 0; written < target; written += chunk.Length) fs.Write(chunk, 0, chunk.Length);
        };
        FileDiffService.ReadAllSharedHookForTest = p =>
        {
            // 병렬로 도는 다른 테스트도 Load를 부르므로 이 테스트의 두 파일만 기록한다.
            if (string.Equals(p, ioLeft, StringComparison.Ordinal) || string.Equals(p, ioRight, StringComparison.Ordinal))
            {
                lock (readPaths) readPaths.Add(p);
            }
        };

        FileDiffDocument doc;
        try
        {
            doc = FileDiffService.Load(left, right, CancellationToken.None);
        }
        finally
        {
            FileDiffService.AfterSizeCheckHookForTest = null;
            FileDiffService.ReadAllSharedHookForTest = null;
        }

        Assert.True(grew);
        // 왼쪽을 읽다 한도 초과로 멈췄으므로 오른쪽은 ReadAllShared로 버퍼링하지 않는다(요약 비교만 스트리밍).
        Assert.Equal(new[] { ioLeft }, readPaths);
        Assert.DoesNotContain(ioRight, readPaths);
        Assert.True(doc.IsBinary);
        Assert.False(doc.BinaryEqual);
        Assert.Contains("20MB", doc.Message);
        Assert.True(doc.FirstDifferenceOffset >= 0);
    }

    // ---------------- 3. SettingsService: LastSaveError 쓰기를 lock 안에서 ----------------

    [Fact]
    public void Settings_SaveFailure_LastSaveErrorIsAlreadySetInsideSaveFailedHandler()
    {
        using var tmp = new TempDir();
        string dir = tmp.Dir("cfg");
        string file = Path.Combine(dir, "settings.json");
        Directory.CreateDirectory(file); // settings.json 자리에 폴더를 두어 교체(Move)가 실패하게 만든다.

        var s = new SettingsService(file);
        s.Load();
        var seen = new List<(Exception? reported, Exception? lastError)>();
        int nested = 0;
        s.SaveFailed += ex =>
        {
            seen.Add((ex, s.LastSaveError));
            // 이벤트는 lock 밖에서 불리므로 핸들러 안에서 다시 저장해도 막히지 않는다(한 번만).
            if (nested++ == 0) s.Save();
        };

        Assert.False(s.Save());

        Assert.Equal(2, seen.Count);
        Assert.All(seen, pair =>
        {
            Assert.NotNull(pair.reported);
            Assert.Same(pair.reported, pair.lastError);
        });
        Assert.NotNull(s.LastSaveError);
    }

    [Fact]
    public async Task Settings_ConcurrentSaves_AllSucceedAndLeaveNoTempFiles()
    {
        using var tmp = new TempDir();
        string dir = tmp.Dir("cfg");
        string file = Path.Combine(dir, "settings.json");
        var s = new SettingsService(file);
        s.Load();

        var errors = new List<Exception>();
        Task[] tasks = Enumerable.Range(0, 8).Select(t => Task.Run(() =>
        {
            for (int i = 0; i < 25; i++)
            {
                s.Current.TreeWidth = 200 + ((t * 25 + i) % 200);
                if (!s.Save())
                {
                    lock (errors) errors.Add(s.LastSaveError ?? new InvalidOperationException("원인 없음"));
                }
            }
        })).ToArray();
        await Task.WhenAll(tasks);

        Assert.Empty(errors);
        Assert.Null(s.LastSaveError);
        Assert.Equal(new[] { "settings.json" }, Directory.GetFiles(dir).Select(Path.GetFileName).OrderBy(n => n));
        var loaded = new SettingsService(file).Load();
        Assert.True(loaded.TreeWidth >= 200 && loaded.TreeWidth < 400);
    }
}
