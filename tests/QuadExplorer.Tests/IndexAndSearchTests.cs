using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using QuadExplorer.Models;
using QuadExplorer.Services;
using Xunit;

namespace QuadExplorer.Tests;

public class IndexAndSearchTests
{
    private static (DatabaseService db, IndexingService idx, SearchService search) Create(TempDir tmp, string root)
    {
        var db = new DatabaseService(Path.Combine(tmp.Path, "db", "index.db"));
        db.Initialize();
        var idx = new IndexingService(db, new IndexingOptions { Root = root, UseUsnJournal = false, UseFileWatcher = false, ThrottleMs = 0 });
        return (db, idx, new SearchService(db));
    }

    private static List<string> Names(SearchService s, string q, SortField sort = SortField.Name, bool desc = false) =>
        s.SearchPage(q, sort, desc, 0, 1000, CancellationToken.None).Items.Select(r => r.Name).ToList();

    [Fact]
    public void Fts5Trigram_IsAvailable_InBundledSqlite()
    {
        using var tmp = new TempDir();
        using var db = new DatabaseService(Path.Combine(tmp.Path, "a.db"));
        db.Initialize();
        Assert.True(db.FtsAvailable);
    }

    [Fact]
    public void InitialScan_IndexesFilesAndFolders_AndSearchFinds()
    {
        using var tmp = new TempDir();
        string root = tmp.Dir("root");
        tmp.File("root/Report_2024.docx");
        tmp.File("root/sub/annual_report.pdf");
        tmp.File("root/sub/deep/notes.txt");
        tmp.File("root/한글문서.hwp");
        var (db, idx, search) = Create(tmp, root);
        using (db)
        {
            idx.RunScan(false, CancellationToken.None);
            Assert.Equal("complete", db.GetMeta("index_state"));

            // 3자 이상: 중간 문자열(trigram)
            List<string> r = Names(search, "report");
            Assert.Contains("Report_2024.docx", r);
            Assert.Contains("annual_report.pdf", r);

            // 1~2자: 앞부분 일치만
            List<string> p = Names(search, "no");
            Assert.Contains("notes.txt", p);
            Assert.DoesNotContain("annual_report.pdf", p);

            // 폴더도 검색
            Assert.Contains("deep", Names(search, "dee"));

            // 한글
            Assert.Contains("한글문서.hwp", Names(search, "글문서"));
            Assert.Contains("한글문서.hwp", Names(search, "한글"));

            // 루트 자신은 결과에 없음
            Assert.DoesNotContain("root", Names(search, "roo"));

            Assert.Equal(2, search.Count("report", CancellationToken.None));
        }
    }

    [Fact]
    public void Search_LikeSpecialCharacters_AreLiteral()
    {
        using var tmp = new TempDir();
        string root = tmp.Dir("root");
        tmp.File("root/100%_done.txt");
        tmp.File("root/1000_done.txt");
        tmp.File(System.OperatingSystem.IsWindows() ? "root/a'quote'.txt" : "root/a\"quote\".txt");
        var (db, idx, search) = Create(tmp, root);
        using (db)
        {
            idx.RunScan(false, CancellationToken.None);
            List<string> r = Names(search, "0%_");
            Assert.Single(r);
            Assert.Equal("100%_done.txt", r[0]);
            Assert.Single(Names(search, System.OperatingSystem.IsWindows() ? "'quote'" : "\"quote\""));
        }
    }

    [Fact]
    public void Search_Sorting_And_Paging()
    {
        using var tmp = new TempDir();
        string root = tmp.Dir("root");
        for (int i = 0; i < 30; i++) tmp.File($"root/item_{i:D2}.log", new string('x', i + 1));
        var (db, idx, search) = Create(tmp, root);
        using (db)
        {
            idx.RunScan(false, CancellationToken.None);
            var first = search.SearchPage("item", SortField.Name, false, 0, 10, CancellationToken.None);
            Assert.Equal(10, first.Items.Count);
            Assert.True(first.HasMore);
            Assert.Equal("item_00.log", first.Items[0].Name);
            var last = search.SearchPage("item", SortField.Name, false, 20, 10, CancellationToken.None);
            Assert.Equal(10, last.Items.Count);
            Assert.False(last.HasMore);
            Assert.Equal("item_29.log", last.Items[9].Name);

            var bySizeDesc = search.SearchPage("item", SortField.Size, true, 0, 1, CancellationToken.None);
            Assert.Equal("item_29.log", bySizeDesc.Items[0].Name);
        }
    }

    [Fact]
    public void SearchStream_DeliversBatchesInOrder_AndReportsMore()
    {
        using var tmp = new TempDir();
        string root = tmp.Dir("root");
        for (int i = 0; i < 25; i++) tmp.File($"root/stream_{i:D2}.txt");
        var (db, idx, search) = Create(tmp, root);
        using (db)
        {
            idx.RunScan(false, CancellationToken.None);
            var batches = new List<int>();
            var names = new List<string>();
            bool more = search.SearchStream("stream", SortField.Name, false, 20, 8, b => { batches.Add(b.Count); names.AddRange(b.Select(x => x.Name)); }, CancellationToken.None);
            Assert.True(more);
            Assert.Equal(new[] { 8, 8, 4 }, batches);
            Assert.Equal("stream_00.txt", names[0]);
            Assert.Equal("stream_19.txt", names[^1]);
        }
    }

    [Fact]
    public void Search_Cancellation_Throws()
    {
        using var tmp = new TempDir();
        string root = tmp.Dir("root");
        tmp.File("root/abc.txt");
        var (db, idx, search) = Create(tmp, root);
        using (db)
        {
            idx.RunScan(false, CancellationToken.None);
            using var cts = new CancellationTokenSource();
            cts.Cancel();
            Assert.ThrowsAny<System.OperationCanceledException>(() => search.SearchPage("abc", SortField.Name, false, 0, 10, cts.Token));
        }
    }

    [Fact]
    public void Changes_CreateDeleteRename_AreReflected()
    {
        using var tmp = new TempDir();
        string root = tmp.Dir("root");
        tmp.File("root/folder/inner/file_one.txt");
        tmp.File("root/folder/file_two.txt");
        var (db, idx, search) = Create(tmp, root);
        using (db)
        {
            idx.RunScan(false, CancellationToken.None);

            // 생성
            string created = tmp.File("root/newfile_xyz.txt");
            idx.ApplyChanges(new[] { new ChangeEvent(ChangeKind.CreatedOrChanged, created) }, CancellationToken.None);
            Assert.Contains("newfile_xyz.txt", Names(search, "xyz"));

            // 삭제
            File.Delete(created);
            idx.ApplyChanges(new[] { new ChangeEvent(ChangeKind.Deleted, created) }, CancellationToken.None);
            Assert.Empty(Names(search, "xyz"));

            // 폴더 이름 변경 → 하위 항목 경로 갱신
            string oldDir = tmp.Combine("root", "folder");
            string newDir = tmp.Combine("root", "renamed_dir");
            Directory.Move(oldDir, newDir);
            idx.ApplyChanges(new[] { new ChangeEvent(ChangeKind.Renamed, newDir, oldDir) }, CancellationToken.None);
            var hit = search.SearchPage("file_one", SortField.Name, false, 0, 10, CancellationToken.None).Items.Single();
            Assert.Equal(Path.Combine(newDir, "inner", "file_one.txt"), hit.Path);
            Assert.Contains("renamed_dir", Names(search, "renamed"));
            Assert.Empty(Names(search, "folder"));

            // 폴더 이동(다른 부모로)
            string target = tmp.Dir("root/target");
            idx.ApplyChanges(new[] { new ChangeEvent(ChangeKind.CreatedOrChanged, target) }, CancellationToken.None);
            string moved = Path.Combine(target, "renamed_dir");
            Directory.Move(newDir, moved);
            idx.ApplyChanges(new[] { new ChangeEvent(ChangeKind.Renamed, moved, newDir) }, CancellationToken.None);
            hit = search.SearchPage("file_two", SortField.Name, false, 0, 10, CancellationToken.None).Items.Single();
            Assert.Equal(Path.Combine(moved, "file_two.txt"), hit.Path);

            // 다른 곳에서 폴더가 통째로 들어온 경우: 하위까지 색인
            string outside = Path.Combine(tmp.Path, "outside");
            Directory.CreateDirectory(Path.Combine(outside, "nested"));
            File.WriteAllText(Path.Combine(outside, "nested", "came_from_outside.bin"), "1");
            string inRoot = Path.Combine(root, "incoming");
            Directory.Move(outside, inRoot);
            idx.ApplyChanges(new[] { new ChangeEvent(ChangeKind.CreatedOrChanged, inRoot) }, CancellationToken.None);
            Assert.Contains("came_from_outside.bin", Names(search, "came_from"));
        }
    }

    [Fact]
    public void VerifyScan_FixesMissedChanges()
    {
        using var tmp = new TempDir();
        string root = tmp.Dir("root");
        string a = tmp.File("root/aaa_keep.txt");
        string b = tmp.File("root/bbb_gone.txt");
        var (db, idx, search) = Create(tmp, root);
        using (db)
        {
            idx.RunScan(false, CancellationToken.None);
            File.Delete(b);
            tmp.File("root/sub/ccc_new.txt");
            File.WriteAllText(a, "changed content longer");
            idx.RunScan(true, CancellationToken.None);
            Assert.Empty(Names(search, "bbb"));
            Assert.Contains("ccc_new.txt", Names(search, "ccc"));
            var keep = search.SearchPage("aaa_keep", SortField.Name, false, 0, 1, CancellationToken.None).Items.Single();
            Assert.Equal(new FileInfo(a).Length, keep.Size);
        }
    }

    [Fact]
    public void InterruptedScan_ResumesFromQueue()
    {
        using var tmp = new TempDir();
        string root = tmp.Dir("root");
        for (int d = 0; d < 20; d++)
            for (int f = 0; f < 5; f++)
                tmp.File($"root/dir{d:D2}/file_{d:D2}_{f}.dat");
        string dbPath = Path.Combine(tmp.Path, "db", "index.db");

        // 1차: 배치 하나만 처리하고 취소(중간 종료 흉내)
        using (var db = new DatabaseService(dbPath))
        {
            db.Initialize();
            var idx = new IndexingService(db, new IndexingOptions { Root = root, UseUsnJournal = false, UseFileWatcher = false, BatchEntries = 10, ThrottleMs = 0 });
            using var cts = new CancellationTokenSource();
            idx.AfterBatchForTests = () => cts.Cancel();
            Assert.ThrowsAny<System.OperationCanceledException>(() => idx.RunScan(false, cts.Token));
            Assert.Equal("scanning", db.GetMeta("index_state"));
            Assert.True(db.QueueCount(null) > 0);
        }

        // 2차: 새 인스턴스가 이어서 완료
        using (var db = new DatabaseService(dbPath))
        {
            db.Initialize();
            var idx = new IndexingService(db, new IndexingOptions { Root = root, UseUsnJournal = false, UseFileWatcher = false, ThrottleMs = 0 });
            idx.RunScan(false, CancellationToken.None);
            Assert.Equal("complete", db.GetMeta("index_state"));
            Assert.Equal(0, db.QueueCount(null));
            var search = new SearchService(db);
            Assert.Equal(100, search.Count("file_", CancellationToken.None));
            // 루트 + 폴더 20 + 파일 100
            Assert.Equal(121, db.CountEntries());
        }
    }

    [Fact]
    public void Upsert_PreventsDuplicates()
    {
        using var tmp = new TempDir();
        using var db = new DatabaseService(Path.Combine(tmp.Path, "a.db"));
        db.Initialize();
        using var tx = db.BeginWrite();
        long id1 = db.Upsert(null, "x.txt", Path.Combine(tmp.Path, "x.txt"), false, 1, 1, tx);
        long id2 = db.Upsert(null, "X.txt", Path.Combine(tmp.Path, "X.txt"), false, 2, 2, tx);
        tx.Commit();
        Assert.Equal(id1, id2);
        Assert.Equal(1, db.CountEntries());
    }

    [Fact]
    public void CorruptDatabase_IsQuarantinedAndRecreated()
    {
        using var tmp = new TempDir();
        string path = Path.Combine(tmp.Path, "bad.db");
        File.WriteAllText(path, "this is definitely not a sqlite database file .........................................");
        using var db = new DatabaseService(path);
        bool recreated = db.Initialize();
        Assert.True(recreated);
        Assert.Equal(0, db.CountEntries());
        Assert.NotEmpty(Directory.GetFiles(tmp.Path, "bad.db.corrupt-*"));
    }

    [Fact]
    public void PrefixUpperBound_IncrementsLastChar()
    {
        Assert.Equal("ab", SearchService.PrefixUpperBound("aa"));
        Assert.Equal("\uAC01", SearchService.PrefixUpperBound("\uAC00"));
    }
}
