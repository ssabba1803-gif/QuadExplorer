using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using QuadExplorer.Models;
using QuadExplorer.Services;
using Xunit;

namespace QuadExplorer.Tests;

/// <summary>
/// 레드팀(공격적 입력·고장 상황) 테스트. Windows 전용 동작은 다른 OS에서 건너뛴다.
/// </summary>
public class RedTeamTests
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

    private static (DatabaseService db, IndexingService idx, SearchService search) Create(TempDir tmp, string root)
    {
        var db = new DatabaseService(Path.Combine(tmp.Path, "db", "index.db"));
        db.Initialize();
        var idx = new IndexingService(db, new IndexingOptions { Root = root, UseUsnJournal = false, UseFileWatcher = false, ThrottleMs = 0 });
        return (db, idx, new SearchService(db));
    }

    private static List<string> Names(SearchService s, string q) =>
        s.SearchPage(q, SortField.Name, false, 0, 5000, CancellationToken.None).Items.Select(r => r.Name).ToList();

    // ---------------- 검색 입력 ----------------

    public static IEnumerable<object[]> NastyQueries() => new[]
    {
        "'", "\"", "*", "%", "_", "NEAR", "OR", "AND", "NOT", "-", "(", ")", "^", ":", "{", "}", "[", "]", "\\", "/",
        "a\"b", "\"\"\"", "x' OR '1'='1", "\"unterminated", "foo*", "*foo", "col:val", "name_lower:abc", "NEAR(a b)",
        "a NEAR b", "a OR b", "a AND b", "-abc", "^abc", "%_%", "--", ";DROP TABLE entries;--", "\0", "\u0001\u0002",
        "😀", "😀😀😀", "👨‍👩‍👧", "\uFFFF", "\uD800", "가", "가나", "가나다", new string('a', 2000), "   ", "\t\n",
    }.Select(q => new object[] { q });

    [Theory]
    [MemberData(nameof(NastyQueries))]
    public void Search_NastyInput_NeverThrows(string q)
    {
        using var tmp = new TempDir();
        string root = tmp.Dir("root");
        tmp.File("root/plain.txt");
        tmp.File("root/100%_done.txt");
        tmp.File("root/it's (final) [v2].txt");
        tmp.File("root/NEAR OR AND.txt");
        tmp.File("root/a-b^c.txt");
        var (db, idx, search) = Create(tmp, root);
        using (db)
        {
            idx.RunScan(false, CancellationToken.None);
            var page = search.SearchPage(q, SortField.Name, false, 0, 100, CancellationToken.None);
            int count = search.Count(q, CancellationToken.None);
            Assert.True(count >= page.Items.Count || count == SearchService.CountCap);
            var streamed = new List<SearchResult>();
            search.SearchStream(q, SortField.Modified, true, 100, 10, b => streamed.AddRange(b), CancellationToken.None);
            Assert.Equal(page.Items.Count, streamed.Count);
        }
    }

    [Fact]
    public void Search_OperatorsAndSpecialChars_AreLiteral()
    {
        using var tmp = new TempDir();
        string root = tmp.Dir("root");
        tmp.File("root/plain.txt");
        tmp.File("root/100%_done.txt");
        tmp.File("root/it's (final) [v2].txt");
        tmp.File("root/NEAR OR AND.txt");
        tmp.File("root/a-b^c.txt");
        tmp.File("root/emoji 😀 file.txt");
        var (db, idx, search) = Create(tmp, root);
        using (db)
        {
            idx.RunScan(false, CancellationToken.None);
            Assert.Equal(new[] { "NEAR OR AND.txt" }, Names(search, "near or"));
            Assert.Equal(new[] { "NEAR OR AND.txt" }, Names(search, "or and"));
            Assert.Equal(new[] { "it's (final) [v2].txt" }, Names(search, "(final)"));
            Assert.Equal(new[] { "it's (final) [v2].txt" }, Names(search, "it's"));
            Assert.Equal(new[] { "a-b^c.txt" }, Names(search, "b^c"));
            Assert.Equal(new[] { "a-b^c.txt" }, Names(search, "-b^"));
            Assert.Equal(new[] { "a-b^c.txt" }, Names(search, "a-")); // 1~2자는 앞부분 일치
            Assert.Equal(new[] { "100%_done.txt" }, Names(search, "%_d"));
            Assert.Equal(new[] { "emoji 😀 file.txt" }, Names(search, "😀 f"));
            Assert.Empty(Names(search, "x' OR '1'='1"));
            Assert.Empty(Names(search, ";DROP TABLE entries;--"));
            Assert.True(db.CountEntries() >= 6, "테이블이 그대로 있어야 함");
        }
    }

    [Fact]
    public void Search_HugeResultSet_IsCappedAndFast()
    {
        using var tmp = new TempDir();
        string root = tmp.Dir("root");
        using var db = new DatabaseService(Path.Combine(tmp.Path, "db", "index.db"));
        db.Initialize();
        using (var tx = db.BeginWrite())
        {
            long rootId = db.Upsert(null, "root", root, true, null, 0, tx);
            for (int i = 0; i < 60000; i++)
                db.Upsert(rootId, $"common_name_{i:D6}.log", Path.Combine(root, $"common_name_{i:D6}.log"), false, i, i, tx);
            tx.Commit();
        }
        var search = new SearchService(db);
        var sw = Stopwatch.StartNew();
        var got = new List<SearchResult>();
        bool more = search.SearchStream("common", SortField.Name, false, ExplorerLimits.MaxStreamed, 200, b => got.AddRange(b), CancellationToken.None);
        long streamMs = sw.ElapsedMilliseconds;
        Assert.True(more);
        Assert.Equal(ExplorerLimits.MaxStreamed, got.Count);
        Assert.Equal("common_name_000000.log", got[0].Name);
        Assert.Equal(SearchService.CountCap, search.Count("common", CancellationToken.None));
        // 1~2자 접두사 검색도 상한 안에서
        Assert.Equal(SearchService.CountCap, search.Count("co", CancellationToken.None));
        Assert.True(streamMs < 20000, $"스트리밍 {streamMs} ms");
    }

    [Fact]
    public async Task Search_RapidTypingWithCancellation_LastQueryWins()
    {
        using var tmp = new TempDir();
        string root = tmp.Dir("root");
        for (int i = 0; i < 300; i++) tmp.File($"root/f{i:D3}_alpha.txt");
        tmp.File("root/zzz_target.txt");
        var (db, idx, search) = Create(tmp, root);
        using (db)
        {
            idx.RunScan(false, CancellationToken.None);
            var tasks = new List<Task>();
            CancellationTokenSource? prev = null;
            string typed = "zzz_target";
            for (int i = 1; i <= typed.Length; i++)
            {
                prev?.Cancel();
                var cts = new CancellationTokenSource();
                prev = cts;
                string q = typed.Substring(0, i);
                tasks.Add(search.SearchStreamAsync(q, SortField.Name, false, 10000, 50, _ => { }, cts.Token));
                tasks.Add(search.CountAsync(q, cts.Token));
            }
            foreach (Task t in tasks)
            {
                try { await t; }
                catch (OperationCanceledException) { }
            }
            Assert.Equal(new[] { "zzz_target.txt" }, Names(search, typed));
        }
    }

    // ---------------- 색인 ----------------

    [Fact]
    public void Indexer_SymlinkLoop_DoesNotLoop()
    {
        using var tmp = new TempDir();
        string root = tmp.Dir("root");
        tmp.File("root/a/b/file.txt");
        try
        {
            Directory.CreateSymbolicLink(tmp.Combine("root", "a", "b", "loop"), root);
            Directory.CreateSymbolicLink(tmp.Combine("root", "a", "self"), tmp.Combine("root", "a"));
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or PlatformNotSupportedException)
        {
            return; // 링크를 만들 권한이 없는 환경
        }
        var (db, idx, search) = Create(tmp, root);
        using (db)
        {
            var done = Task.Run(() => idx.RunScan(false, CancellationToken.None));
            Assert.True(done.Wait(TimeSpan.FromSeconds(30)), "링크 순환에서 색인이 끝나지 않음");
            Assert.Contains("file.txt", Names(search, "file"));
            Assert.InRange(db.CountEntries(), 4, 20);
        }
    }

    [Fact]
    public void Indexer_JunctionLoop_DoesNotLoop_Windows()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var tmp = new TempDir();
        string root = tmp.Dir("root");
        tmp.File("root/x/y/z.txt");
        string junction = tmp.Combine("root", "x", "y", "back-to-root");
        var p = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{junction}\" \"{root}\"") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true });
        p!.WaitForExit(10000);
        Assert.True(Directory.Exists(junction), "정션을 만들지 못함");
        var (db, idx, search) = Create(tmp, root);
        using (db)
        {
            var done = Task.Run(() => idx.RunScan(false, CancellationToken.None));
            Assert.True(done.Wait(TimeSpan.FromSeconds(30)), "정션 순환에서 색인이 끝나지 않음");
            Assert.InRange(db.CountEntries(), 4, 10);
            Assert.Contains("back-to-root", Names(search, "back-to"));
        }
        // 삭제도 정션 안으로 들어가지 않아야 함(원본 보존)
        var svc = new OperationService(new FakeRecycleBin());
        var r = svc.Run(new OperationRequest(OperationKind.DeletePermanent, new[] { tmp.Combine("root", "x") }), Always(ConflictAction.Skip), null, CancellationToken.None);
        Assert.Empty(r.Errors);
        Assert.True(Directory.Exists(root), "정션 대상(root)이 지워짐!");
    }

    // ---------------- 재분석 지점 루트(심볼릭 링크·정션) 복사·이동 ----------------

    private static bool TryCreateDirLink(string linkPath, string targetPath)
    {
        try
        {
            Directory.CreateSymbolicLink(linkPath, targetPath);
            return true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or PlatformNotSupportedException)
        {
            return false; // 링크를 만들 권한이 없는 환경
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ReparseRoot_DirectoryTreePath_IsRejectedAndKeepsTargetFiles(bool isMove)
    {
        using var tmp = new TempDir();
        string target = tmp.Dir("target");
        tmp.File("target/keep.txt", "KEEP");
        tmp.File("target/inner/more.txt", "MORE");
        string link = tmp.Combine("link");
        if (!TryCreateDirLink(link, target)) return;

        string dst = tmp.Combine("out", "link");
        var svc = new OperationService(new FakeRecycleBin());
        // 다른 볼륨 이동(복사)과 같은 폴더 트리 경로를 직접 실행한다.
        var r = svc.RunDirectoryTreeForTest(link, dst, isMove, Always(ConflictAction.Skip));

        Assert.Contains(r.Errors, e => e.Message.Contains("재분석 지점"));
        Assert.True(File.Exists(Path.Combine(target, "keep.txt")), "링크 대상 파일이 삭제됨!");
        Assert.True(File.Exists(Path.Combine(target, "inner", "more.txt")), "링크 대상 파일이 삭제됨!");
        Assert.False(Directory.Exists(dst), "링크 안 내용이 대상으로 복사되면 안 됨");
        Assert.True(Directory.Exists(link), "링크 자체가 사라지면 안 됨");
        Assert.Equal(0, r.CompletedItems);
    }

    [Fact]
    public void Move_ReparseRoot_MergeIntoExistingFolder_IsRejectedAndKeepsTargetFiles()
    {
        using var tmp = new TempDir();
        string target = tmp.Dir("target");
        tmp.File("target/keep.txt", "KEEP");
        string link = tmp.Combine("link");
        if (!TryCreateDirLink(link, target)) return;
        tmp.File("dest/link/existing.txt", "EXIST");

        var svc = new OperationService(new FakeRecycleBin());
        var r = svc.Run(new OperationRequest(OperationKind.Move, new[] { link }, tmp.Combine("dest")), Always(ConflictAction.Skip), null, CancellationToken.None);

        Assert.Contains(r.Errors, e => e.Message.Contains("재분석 지점"));
        Assert.True(File.Exists(Path.Combine(target, "keep.txt")), "링크 대상 파일이 삭제됨!");
        Assert.True(Directory.Exists(link), "링크 자체가 사라지면 안 됨");
        Assert.False(File.Exists(tmp.Combine("dest", "link", "keep.txt")), "링크 안 파일이 옮겨지면 안 됨");
        Assert.True(File.Exists(tmp.Combine("dest", "link", "existing.txt")));
    }

    [Fact]
    public void Move_ReparseRoot_SameVolumeRename_MovesLinkAndKeepsTargetFiles()
    {
        using var tmp = new TempDir();
        string target = tmp.Dir("target");
        tmp.File("target/keep.txt", "KEEP");
        string link = tmp.Combine("link");
        if (!TryCreateDirLink(link, target)) return;

        var svc = new OperationService(new FakeRecycleBin());
        var r = svc.Run(new OperationRequest(OperationKind.Move, new[] { link }, tmp.Dir("dest")), Always(ConflictAction.Skip), null, CancellationToken.None);

        Assert.Empty(r.Errors);
        Assert.True(File.Exists(Path.Combine(target, "keep.txt")), "링크 대상 파일이 삭제됨!");
        Assert.False(Directory.Exists(link), "링크가 원래 자리에 남아 있음");
        Assert.True(Directory.Exists(tmp.Combine("dest", "link")), "이동한 링크가 대상 폴더에 있어야 함");
    }

    [Fact]
    public void Indexer_AccessDeniedFolder_IsSkippedAndRecorded_Windows()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var tmp = new TempDir();
        string root = tmp.Dir("root");
        tmp.File("root/open/ok.txt");
        string denied = tmp.Dir("root/denied");
        tmp.File("root/denied/secret.txt");
        RunIcacls($"\"{denied}\" /deny *S-1-1-0:(OI)(CI)(RD)");
        try
        {
            bool canList;
            try { Directory.GetFileSystemEntries(denied); canList = true; } catch (UnauthorizedAccessException) { canList = false; }
            if (canList) return; // 관리자 권한 등으로 거부가 적용되지 않는 환경
            var (db, idx, search) = Create(tmp, root);
            using (db)
            {
                idx.RunScan(false, CancellationToken.None);
                Assert.Contains("ok.txt", Names(search, "ok.t"));
                Assert.DoesNotContain("secret.txt", Names(search, "secret"));
                Assert.Equal("complete", db.GetMeta("index_state"));
            }
            var fs = new FileSystemService();
            var listing = fs.ListDirectory(denied, CancellationToken.None);
            Assert.NotNull(listing.Error);
        }
        finally
        {
            RunIcacls($"\"{denied}\" /remove:d *S-1-1-0");
        }
    }

    private static void RunIcacls(string args)
    {
        var p = Process.Start(new ProcessStartInfo("icacls.exe", args) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true });
        p!.WaitForExit(10000);
    }

    [Fact]
    public void Indexer_CancelledMidRun_ResumesToSameResult()
    {
        using var tmp = new TempDir();
        string root = tmp.Dir("root");
        for (int d = 0; d < 40; d++)
            for (int f = 0; f < 25; f++) tmp.File($"root/d{d:D2}/f{f:D2}.txt");
        var (db, idx, search) = Create(tmp, root);
        using (db)
        {
            using var cts = new CancellationTokenSource();
            int batches = 0;
            var t = Task.Run(() =>
            {
                try { idx.RunScan(false, cts.Token); } catch (OperationCanceledException) { }
            });
            while (!t.IsCompleted && db.CountEntries() < 100 && batches++ < 500) Thread.Sleep(5);
            cts.Cancel();
            t.Wait();
            idx.RunScan(false, CancellationToken.None);
            Assert.Equal("complete", db.GetMeta("index_state"));
            Assert.Equal(40 * 25 + 40 + 1, db.CountEntries());
        }
    }

    // ---------------- DB / 설정 손상 ----------------

    [Fact]
    public void Database_TruncatedFile_IsRecovered()
    {
        using var tmp = new TempDir();
        string path = Path.Combine(tmp.Path, "t.db");
        using (var db = new DatabaseService(path))
        {
            db.Initialize();
            using var tx = db.BeginWrite();
            long r = db.Upsert(null, "root", tmp.Path, true, null, 0, tx);
            for (int i = 0; i < 2000; i++) db.Upsert(r, $"n{i}.txt", Path.Combine(tmp.Path, $"n{i}.txt"), false, 1, 1, tx);
            tx.Commit();
        }
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        foreach (string s in new[] { "-wal", "-shm" }) { try { File.Delete(path + s); } catch (Exception) { } }
        byte[] bytes = File.ReadAllBytes(path);
        // 헤더는 남기고 중간을 쓰레기로 덮는다
        var rnd = new Random(42);
        for (int i = 4096; i < bytes.Length; i++) bytes[i] = (byte)rnd.Next(256);
        File.WriteAllBytes(path, bytes.Take(Math.Max(8192, bytes.Length / 2)).ToArray());
        using var db2 = new DatabaseService(path);
        db2.Initialize();
        // 손상이 늦게 발견되면 실제 사용 중 오류 → 다시 초기화해서 복구할 수 있어야 함
        try
        {
            db2.CountEntries();
            using var tx2 = db2.BeginWrite();
            db2.Upsert(null, "root", tmp.Path, true, null, 0, tx2);
            tx2.Commit();
        }
        catch (Microsoft.Data.Sqlite.SqliteException ex) when (DatabaseService.IsCorruption(ex))
        {
            db2.QuarantineDatabase();
            db2.Initialize();
            Assert.Equal(0, db2.CountEntries());
        }
    }

    [Fact]
    public void Database_EmptyAndZeroByteFiles_AreUsable()
    {
        using var tmp = new TempDir();
        string path = Path.Combine(tmp.Path, "zero.db");
        File.WriteAllBytes(path, Array.Empty<byte>());
        using var db = new DatabaseService(path);
        db.Initialize();
        Assert.Equal(0, db.CountEntries());
    }

    [Theory]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("{\"Panels\": 5}")]
    [InlineData("{\"Panels\": [null, null, null, null, null, null]}")]
    [InlineData("{\"ColumnRatio\": \"abc\"}")]
    [InlineData("{\"ColumnRatio\": 1e308, \"RowRatio\": -5, \"TreeWidth\": 99999999, \"ActivePanel\": 77}")]
    [InlineData("{\"Favorites\": [{\"Path\": null}, null, {\"Path\": \"   \"}]}")]
    [InlineData("{\"Panels\": [{\"SortField\": \"Bogus\"}]}")]
    [InlineData("{\"Panels\": [{\"SortField\": 999}]}")]
    [InlineData("\u0000\u0001garbage")]
    public void Settings_CorruptOrHostileJson_FallsBackSafely(string json)
    {
        using var tmp = new TempDir();
        string file = Path.Combine(tmp.Path, "settings.json");
        File.WriteAllText(file, json);
        var svc = new SettingsService(file);
        AppSettings s = svc.Load();
        Assert.Equal(4, s.Panels.Count);
        Assert.All(s.Panels, p => Assert.NotNull(p));
        Assert.InRange(s.ColumnRatio, 0.1, 0.9);
        Assert.InRange(s.RowRatio, 0.1, 0.9);
        Assert.InRange(s.TreeWidth, 120, 800);
        Assert.InRange(s.ActivePanel, 0, 3);
        Assert.All(s.Panels, p => Assert.True(Enum.IsDefined(typeof(SortField), p.SortField)));
        Assert.DoesNotContain(s.Favorites, f => f == null || string.IsNullOrWhiteSpace(f.Path));
        svc.Save();
        Assert.Equal(4, new SettingsService(file).Load().Panels.Count);
    }

    // ---------------- 파일 작업 ----------------

    [Fact]
    public void Move_FolderIntoItsOwnChild_IsRefused()
    {
        using var tmp = new TempDir();
        string a = tmp.Dir("a");
        string child = tmp.Dir("a/child");
        tmp.File("a/child/x.txt");
        var svc = new OperationService(new FakeRecycleBin());
        foreach (OperationKind kind in new[] { OperationKind.Move, OperationKind.Copy })
        {
            var r = svc.Run(new OperationRequest(kind, new[] { a }, child), Always(ConflictAction.Overwrite), null, CancellationToken.None);
            Assert.Single(r.Errors);
            Assert.False(Directory.Exists(Path.Combine(child, "a")));
            Assert.True(File.Exists(Path.Combine(child, "x.txt")));
        }
        // 자기 자신으로
        var self = svc.Run(new OperationRequest(OperationKind.Move, new[] { a }, a), Always(ConflictAction.Overwrite), null, CancellationToken.None);
        Assert.Single(self.Errors);
        Assert.True(Directory.Exists(child));
    }

    [Fact]
    public void Copy_FolderToSameFolder_MakesCopyName_Twice()
    {
        using var tmp = new TempDir();
        string d = tmp.Dir("p/folder");
        tmp.File("p/folder/in.txt", "in");
        var svc = new OperationService(new FakeRecycleBin());
        svc.Run(new OperationRequest(OperationKind.Copy, new[] { d }, tmp.Combine("p")), Always(ConflictAction.Skip), null, CancellationToken.None);
        svc.Run(new OperationRequest(OperationKind.Copy, new[] { d }, tmp.Combine("p")), Always(ConflictAction.Skip), null, CancellationToken.None);
        Assert.Equal("in", File.ReadAllText(tmp.Combine("p", "folder - 복사본", "in.txt")));
        Assert.True(Directory.Exists(tmp.Combine("p", "folder - 복사본 (2)")));
    }

    [Fact]
    public void Cancel_MidLargeFileCopy_LeavesNoPartialFile()
    {
        using var tmp = new TempDir();
        string big = tmp.Combine("src", "big.bin");
        Directory.CreateDirectory(Path.GetDirectoryName(big)!);
        using (var fs = new FileStream(big, FileMode.Create)) fs.SetLength(40L * 1024 * 1024);
        string dest = tmp.Dir("dest");
        var svc = new OperationService(new FakeRecycleBin());
        using var cts = new CancellationTokenSource();
        var progress = new SyncProgress(p =>
        {
            if (p.ProcessedBytes > 2 * 1024 * 1024) cts.Cancel();
        });
        OperationService.ReportIntervalMs = 0;
        OperationResult r;
        try
        {
            r = svc.Run(new OperationRequest(OperationKind.Copy, new[] { big }, dest), Always(ConflictAction.Skip), progress, cts.Token);
        }
        finally
        {
            OperationService.ReportIntervalMs = 100;
        }
        Assert.True(r.Cancelled);
        Assert.False(File.Exists(Path.Combine(dest, "big.bin")), "취소 후 반쯤 복사된 파일이 남음");
        Assert.True(File.Exists(big));
    }

    private sealed class SyncProgress : IProgress<OperationProgress>
    {
        private readonly Action<OperationProgress> _a;
        public SyncProgress(Action<OperationProgress> a) => _a = a;
        public void Report(OperationProgress value) => _a(value);
    }

    // ---------------- QUAD-001: 덮어쓰기는 같은 폴더 임시 파일에 쓴 뒤 원자적으로 교체 ----------------

    private static byte[] PatternBytes(int length)
    {
        var b = new byte[length];
        for (int i = 0; i < length; i++) b[i] = (byte)((i * 31 + 7) & 0xFF);
        return b;
    }

    private static string[] NamesIn(string dir) =>
        Directory.GetFileSystemEntries(dir).Select(p => Path.GetFileName(p)!).OrderBy(x => x, StringComparer.Ordinal).ToArray();

    [Fact]
    public void Overwrite_CancelMidCopy_PreservesExistingTargetBytes()
    {
        using var tmp = new TempDir();
        string big = tmp.Combine("src", "big.bin");
        Directory.CreateDirectory(Path.GetDirectoryName(big)!);
        using (var fs = new FileStream(big, FileMode.Create)) fs.SetLength(40L * 1024 * 1024);
        string dest = tmp.Dir("dest");
        string target = Path.Combine(dest, "big.bin");
        byte[] original = PatternBytes(3 * 1024 * 1024 + 17);
        File.WriteAllBytes(target, original);

        var svc = new OperationService(new FakeRecycleBin());
        using var cts = new CancellationTokenSource();
        var progress = new SyncProgress(p =>
        {
            if (p.ProcessedBytes > 2 * 1024 * 1024) cts.Cancel();
        });
        OperationService.ReportIntervalMs = 0;
        OperationResult r;
        try
        {
            r = svc.Run(new OperationRequest(OperationKind.Copy, new[] { big }, dest), Always(ConflictAction.Overwrite), progress, cts.Token);
        }
        finally
        {
            OperationService.ReportIntervalMs = 100;
        }
        Assert.True(r.Cancelled);
        Assert.Equal(original, File.ReadAllBytes(target));
        Assert.Equal(new[] { "big.bin" }, NamesIn(dest));
        Assert.True(File.Exists(big));
    }

    [Fact]
    public void OverwriteMove_CancelMidCopy_KeepsSourceAndTarget()
    {
        using var tmp = new TempDir();
        string srcDir = tmp.Dir("src");
        string big = Path.Combine(srcDir, "big.bin");
        using (var fs = new FileStream(big, FileMode.Create)) fs.SetLength(40L * 1024 * 1024);
        string dstDir = tmp.Dir("dst");
        string target = Path.Combine(dstDir, "big.bin");
        byte[] original = PatternBytes(1024 * 1024 + 9);
        File.WriteAllBytes(target, original);

        var svc = new OperationService(new FakeRecycleBin());
        using var cts = new CancellationTokenSource();
        OperationService.CopyWriteHookForTest = written =>
        {
            if (written > 2 * 1024 * 1024) cts.Cancel();
        };
        OperationResult r;
        try
        {
            r = svc.RunDirectoryTreeForTest(srcDir, dstDir, isMove: true, Always(ConflictAction.Overwrite), cts.Token);
        }
        finally
        {
            OperationService.CopyWriteHookForTest = null;
        }
        Assert.True(r.Cancelled);
        Assert.Equal(original, File.ReadAllBytes(target));
        Assert.Equal(new[] { "big.bin" }, NamesIn(dstDir));
        Assert.True(File.Exists(big), "교체 성공 전에 원본이 삭제됨");
    }

    [Fact]
    public void Overwrite_WriteFailure_PreservesExistingTargetBytes()
    {
        using var tmp = new TempDir();
        string big = tmp.Combine("src", "big.bin");
        Directory.CreateDirectory(Path.GetDirectoryName(big)!);
        using (var fs = new FileStream(big, FileMode.Create)) fs.SetLength(20L * 1024 * 1024);
        string dest = tmp.Dir("dest");
        string target = Path.Combine(dest, "big.bin");
        byte[] original = PatternBytes(64 * 1024 + 3);
        File.WriteAllBytes(target, original);

        var svc = new OperationService(new FakeRecycleBin());
        OperationService.CopyWriteHookForTest = written =>
        {
            if (written > 2 * 1024 * 1024) throw new IOException("디스크 공간이 부족합니다(테스트).");
        };
        OperationResult r;
        try
        {
            r = svc.Run(new OperationRequest(OperationKind.Copy, new[] { big }, dest), Always(ConflictAction.Overwrite), null, CancellationToken.None);
        }
        finally
        {
            OperationService.CopyWriteHookForTest = null;
        }
        Assert.Single(r.Errors);
        Assert.Equal(0, r.CompletedItems);
        Assert.Equal(original, File.ReadAllBytes(target));
        Assert.Equal(new[] { "big.bin" }, NamesIn(dest));
        Assert.True(File.Exists(big));
    }

    [Fact]
    public void Overwrite_SmallFile_WriteFailure_ThenSuccess_LeavesNoTemp()
    {
        using var tmp = new TempDir();
        string src = tmp.File("s/small.txt", "new-content");
        string dest = tmp.Dir("dest");
        string target = Path.Combine(dest, "small.txt");
        byte[] original = Encoding.UTF8.GetBytes("old-content");
        File.WriteAllBytes(target, original);

        var svc = new OperationService(new FakeRecycleBin());
        OperationService.CopyWriteHookForTest = written => throw new IOException("쓰기 실패(테스트).");
        try
        {
            var failed = svc.Run(new OperationRequest(OperationKind.Copy, new[] { src }, dest), Always(ConflictAction.Overwrite), null, CancellationToken.None);
            Assert.Single(failed.Errors);
            Assert.Equal(original, File.ReadAllBytes(target));
            Assert.Equal(new[] { "small.txt" }, NamesIn(dest));
        }
        finally
        {
            OperationService.CopyWriteHookForTest = null;
        }

        var ok = svc.Run(new OperationRequest(OperationKind.Copy, new[] { src }, dest), Always(ConflictAction.Overwrite), null, CancellationToken.None);
        Assert.Empty(ok.Errors);
        Assert.Equal(1, ok.CompletedItems);
        Assert.Equal("new-content", File.ReadAllText(target));
        Assert.Equal(new[] { "small.txt" }, NamesIn(dest));
    }

    [Fact]
    public void Overwrite_LargeExistingFile_ReplacesContentAndLeavesNoTemp()
    {
        using var tmp = new TempDir();
        string src = tmp.Combine("s", "big.bin");
        Directory.CreateDirectory(Path.GetDirectoryName(src)!);
        byte[] content = PatternBytes(12 * 1024 * 1024 + 5);
        File.WriteAllBytes(src, content);
        string dest = tmp.Dir("dest");
        string target = Path.Combine(dest, "big.bin");
        File.WriteAllBytes(target, PatternBytes(1024));

        var svc = new OperationService(new FakeRecycleBin());
        var r = svc.Run(new OperationRequest(OperationKind.Copy, new[] { src }, dest), Always(ConflictAction.Overwrite), null, CancellationToken.None);
        Assert.Empty(r.Errors);
        Assert.Equal(1, r.CompletedItems);
        Assert.Equal(content, File.ReadAllBytes(target));
        Assert.Equal(new[] { "big.bin" }, NamesIn(dest));
    }

    [Fact]
    public void OverwriteMove_Success_ReplacesTargetThenDeletesSource()
    {
        using var tmp = new TempDir();
        string srcDir = tmp.Dir("src");
        string src = Path.Combine(srcDir, "f.txt");
        File.WriteAllText(src, "moved-new");
        string dstDir = tmp.Dir("dst");
        string target = Path.Combine(dstDir, "f.txt");
        File.WriteAllText(target, "old");

        var svc = new OperationService(new FakeRecycleBin());
        var r = svc.RunDirectoryTreeForTest(srcDir, dstDir, isMove: true, Always(ConflictAction.Overwrite));
        Assert.Empty(r.Errors);
        Assert.False(r.Cancelled);
        Assert.Equal("moved-new", File.ReadAllText(target));
        Assert.False(File.Exists(src));
        Assert.Equal(new[] { "f.txt" }, NamesIn(dstDir));
    }

    [Fact]
    public void Overwrite_ReadOnlyTarget_Succeeds()
    {
        using var tmp = new TempDir();
        string src = tmp.File("s/r.txt", "new");
        string dst = tmp.File("d/r.txt", "old");
        File.SetAttributes(dst, FileAttributes.ReadOnly);
        var svc = new OperationService(new FakeRecycleBin());
        var r = svc.Run(new OperationRequest(OperationKind.Copy, new[] { src }, tmp.Combine("d")), Always(ConflictAction.Overwrite), null, CancellationToken.None);
        Assert.Empty(r.Errors);
        Assert.Equal("new", File.ReadAllText(dst));
    }

    [Fact]
    public void Source_DeletedBeforeOperation_ReportsErrorAndContinues()
    {
        using var tmp = new TempDir();
        string gone = tmp.Combine("s", "gone.txt");
        string ok = tmp.File("s/ok.txt", "ok");
        var svc = new OperationService(new FakeRecycleBin());
        var r = svc.Run(new OperationRequest(OperationKind.Copy, new[] { gone, ok }, tmp.Dir("d")), Always(ConflictAction.Skip), null, CancellationToken.None);
        Assert.Single(r.Errors);
        Assert.True(File.Exists(tmp.Combine("d", "ok.txt")));
    }

    [Fact]
    public void LockedFile_CopyAndDelete_ReportPerFileError_Windows()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var tmp = new TempDir();
        string locked = tmp.File("s/locked.txt", "L");
        string free = tmp.File("s/free.txt", "F");
        var svc = new OperationService(new FakeRecycleBin());
        using (new FileStream(locked, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var copy = svc.Run(new OperationRequest(OperationKind.Copy, new[] { locked, free }, tmp.Dir("d")), Always(ConflictAction.Skip), null, CancellationToken.None);
            Assert.Single(copy.Errors);
            Assert.Contains("사용 중", copy.Errors[0].Message);
            Assert.True(File.Exists(tmp.Combine("d", "free.txt")));
            Assert.False(File.Exists(tmp.Combine("d", "locked.txt")), "실패한 복사의 빈 파일이 남음");

            var del = svc.Run(new OperationRequest(OperationKind.DeletePermanent, new[] { locked, free }), Always(ConflictAction.Skip), null, CancellationToken.None);
            Assert.Single(del.Errors);
            Assert.False(File.Exists(free));
            Assert.True(File.Exists(locked));

            var move = svc.Run(new OperationRequest(OperationKind.Move, new[] { locked }, tmp.Dir("m")), Always(ConflictAction.Skip), null, CancellationToken.None);
            Assert.Single(move.Errors);
            Assert.True(File.Exists(locked));
        }
    }

    [Fact]
    public void LongPath_Over260_CopyMoveDelete()
    {
        using var tmp = new TempDir();
        string deep = tmp.Path;
        while (deep.Length < 320) deep = Path.Combine(deep, "segment_0123456789_abcdefghij");
        Directory.CreateDirectory(deep);
        string file = Path.Combine(deep, "깊은파일.txt");
        File.WriteAllText(file, "deep");
        var svc = new OperationService(new FakeRecycleBin());
        string dest = tmp.Dir("short");
        var c = svc.Run(new OperationRequest(OperationKind.Copy, new[] { file }, dest), Always(ConflictAction.Skip), null, CancellationToken.None);
        Assert.Empty(c.Errors);
        Assert.Equal("deep", File.ReadAllText(Path.Combine(dest, "깊은파일.txt")));
        string top = Path.Combine(tmp.Path, "segment_0123456789_abcdefghij");
        var m = svc.Run(new OperationRequest(OperationKind.Copy, new[] { top }, tmp.Dir("copyroot")), Always(ConflictAction.Skip), null, CancellationToken.None);
        Assert.Empty(m.Errors);
        var d = svc.Run(new OperationRequest(OperationKind.DeletePermanent, new[] { top }), Always(ConflictAction.Skip), null, CancellationToken.None);
        Assert.Empty(d.Errors);
        Assert.False(Directory.Exists(top));
        string copiedDeep = Path.Combine(tmp.Path, "copyroot", deep.Substring(tmp.Path.Length + 1));
        var listing = new FileSystemService().ListDirectory(copiedDeep, CancellationToken.None);
        Assert.Null(listing.Error);
        Assert.Contains(listing.Items, i => i.Name == "깊은파일.txt");
    }

    [Fact]
    public void UnicodeEmojiKoreanNames_CopyRenameList()
    {
        using var tmp = new TempDir();
        string[] names = { "한글 파일.txt", "emoji 😀🎉.txt", "Ünïcödé ñ.txt", "日本語ファイル.txt", "dots.in...name.txt", "  leading spaces.txt", "‮rtl-override.txt" };
        foreach (string n in names) tmp.File("s/" + n, n);
        var svc = new OperationService(new FakeRecycleBin());
        var r = svc.Run(new OperationRequest(OperationKind.Copy, names.Select(n => tmp.Combine("s", n)), tmp.Dir("d")), Always(ConflictAction.Skip), null, CancellationToken.None);
        Assert.Empty(r.Errors);
        var listed = new FileSystemService().ListDirectory(tmp.Combine("d"), CancellationToken.None).Items.Select(i => i.Name).OrderBy(x => x).ToList();
        Assert.Equal(names.OrderBy(x => x).ToList(), listed);
        string renamed = FileSystemService.Rename(tmp.Combine("d", "emoji 😀🎉.txt"), "새 이름 🚀.txt");
        Assert.True(File.Exists(renamed));
        Assert.Equal("emoji 😀🎉.txt", File.ReadAllText(renamed));
        // 대소문자만 바꾸기
        string folder = tmp.Dir("d/CaseFolder");
        string caseRenamed = FileSystemService.Rename(folder, "casefolder");
        Assert.Equal("casefolder", new DirectoryInfo(caseRenamed).Name);
    }

    [Theory]
    [InlineData("CON")]
    [InlineData("con.txt")]
    [InlineData("NUL")]
    [InlineData("com1.log")]
    [InlineData("LPT9")]
    [InlineData("trailing.")]
    [InlineData("trailing ")]
    [InlineData("a<b")]
    [InlineData("a|b")]
    [InlineData("a:b")]
    [InlineData("tab\tname")]
    [InlineData("")]
    [InlineData("   ")]
    public void ValidateName_RejectsDangerousNames(string name) => Assert.NotNull(PathUtil.ValidateName(name));

    [Theory]
    [InlineData("CONSOLE.txt")]
    [InlineData("com10.txt")]
    [InlineData(".gitignore")]
    [InlineData("한글.txt")]
    [InlineData("😀")]
    public void ValidateName_AllowsNormalNames(string name) => Assert.Null(PathUtil.ValidateName(name));

    [Fact]
    public void TrailingDotAndSpaceNames_FullLifecycle_Windows()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var tmp = new TempDir();
        string dir = tmp.Dir("s");
        string dotFile = Path.Combine(dir, "trailing dot.");
        string spaceDir = Path.Combine(dir, "space dir ");
        File.WriteAllText(@"\\?\" + dotFile, "dot");
        Directory.CreateDirectory(@"\\?\" + spaceDir);
        File.WriteAllText(@"\\?\" + Path.Combine(spaceDir, "inner.txt"), "inner");

        Assert.Equal(dotFile, PathUtil.Normalize(dotFile));
        Assert.True(PathUtil.FileExists(dotFile));
        Assert.True(PathUtil.DirExists(spaceDir));

        var fs = new FileSystemService();
        var listing = fs.ListDirectory(dir, CancellationToken.None);
        Assert.Contains(listing.Items, i => i.Name == "trailing dot." && i.FullPath == dotFile);
        var inner = fs.ListDirectory(spaceDir, CancellationToken.None);
        Assert.Null(inner.Error);
        Assert.Single(inner.Items);

        var svc = new OperationService(new FakeRecycleBin());
        string dest = tmp.Dir("d");
        var c = svc.Run(new OperationRequest(OperationKind.Copy, new[] { dotFile, spaceDir }, dest), Always(ConflictAction.Skip), null, CancellationToken.None);
        Assert.Empty(c.Errors);
        Assert.True(File.Exists(@"\\?\" + Path.Combine(dest, "trailing dot.")));
        Assert.True(File.Exists(@"\\?\" + Path.Combine(dest, "space dir ", "inner.txt")));

        string renamed = FileSystemService.Rename(Path.Combine(dest, "trailing dot."), "fixed.txt");
        Assert.True(File.Exists(renamed));

        var del = svc.Run(new OperationRequest(OperationKind.DeletePermanent, new[] { dotFile, spaceDir }), Always(ConflictAction.Skip), null, CancellationToken.None);
        Assert.Empty(del.Errors);
        Assert.False(File.Exists(@"\\?\" + dotFile));
        Assert.False(Directory.Exists(@"\\?\" + spaceDir));
    }

    [Fact]
    public void ListDirectory_FolderDeletedMidway_ReturnsErrorNotThrow()
    {
        using var tmp = new TempDir();
        string d = tmp.Dir("vanish");
        for (int i = 0; i < 200; i++) tmp.File($"vanish/f{i}.txt");
        var fs = new FileSystemService();
        Directory.Delete(d, true);
        var listing = fs.ListDirectory(d, CancellationToken.None);
        Assert.NotNull(listing.Error);
        Assert.Empty(listing.Items);
    }

    [Fact]
    public void PathUtil_IoRoundTrip()
    {
        Assert.Equal(@"C:\a\b", PathUtil.FromIo(@"\\?\C:\a\b"));
        Assert.Equal(@"\\server\share\x", PathUtil.FromIo(@"\\?\UNC\server\share\x"));
        Assert.Equal("plain", PathUtil.FromIo("plain"));
        if (OperatingSystem.IsWindows())
        {
            Assert.Equal(@"\\?\C:\a\b.", PathUtil.ToIo(@"C:\a\b."));
            Assert.Equal(@"\\?\UNC\srv\sh\x ", PathUtil.ToIo(@"\\srv\sh\x "));
            Assert.Equal(@"C:\a\b", PathUtil.ToIo(@"C:\a\b"));
            Assert.Equal(@"C:\a\..\b", PathUtil.ToIo(@"C:\a\..\b"));
            Assert.True(PathUtil.PathEquals(@"\\?\C:\a\b", @"C:\A\B\"));
        }
    }

    // ---------------- 비교 / diff ----------------

    [Fact]
    public void Diff_Over20MB_UsesBinarySummary()
    {
        using var tmp = new TempDir();
        string a = tmp.Combine("a.txt"), b = tmp.Combine("b.txt");
        var line = Encoding.UTF8.GetBytes("line of text 0123456789\n");
        using (var fa = new FileStream(a, FileMode.Create))
        using (var fb = new FileStream(b, FileMode.Create))
        {
            long target = FileDiffService.MaxTextBytes + 1024;
            for (long w = 0; w < target; w += line.Length)
            {
                fa.Write(line);
                fb.Write(line);
            }
            fb.WriteByte((byte)'X');
        }
        var sw = Stopwatch.StartNew();
        FileDiffDocument doc = FileDiffService.Load(a, b, CancellationToken.None);
        Assert.True(doc.IsBinary);
        Assert.False(doc.BinaryEqual);
        Assert.Contains("20MB", doc.Message);
        Assert.True(sw.ElapsedMilliseconds < 20000);
    }

    [Fact]
    public void Diff_BinaryFiles_ReportFirstDifference()
    {
        using var tmp = new TempDir();
        byte[] data = new byte[100000];
        new Random(1).NextBytes(data);
        data[10] = 0;
        string a = tmp.Combine("a.bin"), b = tmp.Combine("b.bin");
        File.WriteAllBytes(a, data);
        data[54321] ^= 0xFF;
        File.WriteAllBytes(b, data);
        FileDiffDocument doc = FileDiffService.Load(a, b, CancellationToken.None);
        Assert.True(doc.IsBinary);
        Assert.Equal(54321, doc.FirstDifferenceOffset);
    }

    [Fact]
    public void Diff_Cp949VsUtf8_SameTextDetected()
    {
        EncodingDetector.EnsureCodePages();
        using var tmp = new TempDir();
        string text = "안녕하세요\r\n한글 비교 테스트\r\n마지막 줄\r\n";
        string a = tmp.Combine("cp949.txt"), b = tmp.Combine("utf8.txt");
        File.WriteAllBytes(a, Encoding.GetEncoding(949).GetBytes(text));
        File.WriteAllBytes(b, new UTF8Encoding(false).GetBytes(text));
        FileDiffDocument doc = FileDiffService.Load(a, b, CancellationToken.None);
        Assert.False(doc.IsBinary);
        Assert.Equal("CP949", doc.LeftEncoding);
        Assert.Equal(0, doc.DifferenceCount);
        Assert.Contains("인코딩", doc.Message);
    }

    [Fact]
    public void Diff_FileLockedForWriting_StillReadable_Windows()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var tmp = new TempDir();
        string a = tmp.File("a.log", "one\ntwo\n");
        string b = tmp.File("b.log", "one\nthree\n");
        using var writer = new FileStream(b, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
        FileDiffDocument doc = FileDiffService.Load(a, b, CancellationToken.None);
        Assert.Equal(1, doc.DifferenceCount);
    }

    [Fact]
    public void Diff_EmptyAndMissingFiles()
    {
        using var tmp = new TempDir();
        string a = tmp.File("a.txt", "");
        string b = tmp.File("b.txt", "x\n");
        FileDiffDocument doc = FileDiffService.Load(a, b, CancellationToken.None);
        Assert.Equal(1, doc.DifferenceCount);
        FileDiffDocument missing = FileDiffService.Load(a, tmp.Combine("nope.txt"), CancellationToken.None);
        Assert.NotNull(missing.Message);
    }
}

/// <summary>테스트에서 쓰는 UI 상수 사본(ExplorerPanel.MaxStreamedResults와 같아야 함).</summary>
internal static class ExplorerLimits
{
    public const int MaxStreamed = 10000;
}
