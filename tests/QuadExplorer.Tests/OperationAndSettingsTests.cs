using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using QuadExplorer.Models;
using QuadExplorer.Services;
using Xunit;

namespace QuadExplorer.Tests;

public class OperationAndSettingsTests
{
    private sealed class FakeRecycleBin : IRecycleBin
    {
        public List<string> Recycled { get; } = new();

        public void Recycle(string path)
        {
            Recycled.Add(path);
            if (Directory.Exists(path)) Directory.Delete(path, true);
            else File.Delete(path);
        }
    }

    private static Func<ConflictInfo, Task<ConflictDecision>> Always(ConflictAction a) =>
        _ => Task.FromResult(new ConflictDecision(a, true));

    [Fact]
    public void Copy_FilesAndFolders()
    {
        using var tmp = new TempDir();
        string src = tmp.File("src/a.txt", "A");
        string dir = tmp.Dir("src/folder");
        tmp.File("src/folder/inner/b.txt", "B");
        string dest = tmp.Dir("dest");
        var svc = new OperationService(new FakeRecycleBin());
        var result = svc.Run(new OperationRequest(OperationKind.Copy, new[] { src, dir }, dest), Always(ConflictAction.Skip), null, CancellationToken.None);
        Assert.Empty(result.Errors);
        Assert.Equal("A", File.ReadAllText(Path.Combine(dest, "a.txt")));
        Assert.Equal("B", File.ReadAllText(Path.Combine(dest, "folder", "inner", "b.txt")));
        Assert.True(File.Exists(src));
    }

    [Fact]
    public void Copy_ToSameFolder_MakesCopyName()
    {
        using var tmp = new TempDir();
        string src = tmp.File("d/report.txt", "R");
        var svc = new OperationService(new FakeRecycleBin());
        svc.Run(new OperationRequest(OperationKind.Copy, new[] { src }, tmp.Combine("d")), Always(ConflictAction.Skip), null, CancellationToken.None);
        Assert.True(File.Exists(tmp.Combine("d", "report - 복사본.txt")));
    }

    [Fact]
    public void Copy_Conflict_SkipOverwriteKeepBoth()
    {
        using var tmp = new TempDir();
        string src = tmp.File("s/x.txt", "new");
        tmp.File("t/x.txt", "old");
        var svc = new OperationService(new FakeRecycleBin());
        var req = new OperationRequest(OperationKind.Copy, new[] { src }, tmp.Combine("t"));

        var r1 = svc.Run(req, Always(ConflictAction.Skip), null, CancellationToken.None);
        Assert.Equal("old", File.ReadAllText(tmp.Combine("t", "x.txt")));
        Assert.Equal(1, r1.SkippedItems);

        svc.Run(req, Always(ConflictAction.KeepBoth), null, CancellationToken.None);
        Assert.Equal("new", File.ReadAllText(tmp.Combine("t", "x (2).txt")));

        svc.Run(req, Always(ConflictAction.Overwrite), null, CancellationToken.None);
        Assert.Equal("new", File.ReadAllText(tmp.Combine("t", "x.txt")));

        var r4 = svc.Run(req, Always(ConflictAction.Cancel), null, CancellationToken.None);
        Assert.True(r4.Cancelled);
    }

    [Fact]
    public void Move_SameVolume_AndIntoSelfRejected()
    {
        using var tmp = new TempDir();
        string dir = tmp.Dir("a/folder");
        tmp.File("a/folder/f.txt");
        string dest = tmp.Dir("b");
        var svc = new OperationService(new FakeRecycleBin());
        var r = svc.Run(new OperationRequest(OperationKind.Move, new[] { dir }, dest), Always(ConflictAction.Skip), null, CancellationToken.None);
        Assert.Empty(r.Errors);
        Assert.False(Directory.Exists(dir));
        Assert.True(File.Exists(Path.Combine(dest, "folder", "f.txt")));

        string moved = Path.Combine(dest, "folder");
        var bad = svc.Run(new OperationRequest(OperationKind.Move, new[] { moved }, Path.Combine(moved)), Always(ConflictAction.Skip), null, CancellationToken.None);
        Assert.Single(bad.Errors);
    }

    [Fact]
    public void Move_MergesIntoExistingFolder()
    {
        using var tmp = new TempDir();
        tmp.File("a/folder/one.txt", "1");
        tmp.File("b/folder/two.txt", "2");
        var svc = new OperationService(new FakeRecycleBin());
        var r = svc.Run(new OperationRequest(OperationKind.Move, new[] { tmp.Combine("a", "folder") }, tmp.Combine("b")), Always(ConflictAction.Skip), null, CancellationToken.None);
        Assert.Empty(r.Errors);
        Assert.True(File.Exists(tmp.Combine("b", "folder", "one.txt")));
        Assert.True(File.Exists(tmp.Combine("b", "folder", "two.txt")));
        Assert.False(Directory.Exists(tmp.Combine("a", "folder")));
    }

    [Fact]
    public void Delete_RecycleAndPermanent_ErrorsIsolated()
    {
        using var tmp = new TempDir();
        string f1 = tmp.File("x/1.txt");
        string d1 = tmp.Dir("x/dir");
        tmp.File("x/dir/sub/2.txt");
        string missing = tmp.Combine("x", "missing.txt");
        var bin = new FakeRecycleBin();
        var svc = new OperationService(bin);
        var r = svc.Run(new OperationRequest(OperationKind.Recycle, new[] { f1, missing }), Always(ConflictAction.Skip), null, CancellationToken.None);
        Assert.Single(bin.Recycled);
        Assert.Single(r.Errors);
        Assert.Equal(missing, r.Errors[0].Path);

        var p = svc.Run(new OperationRequest(OperationKind.DeletePermanent, new[] { d1 }), Always(ConflictAction.Skip), null, CancellationToken.None);
        Assert.Empty(p.Errors);
        Assert.False(Directory.Exists(d1));
    }

    [Fact]
    public void Copy_Cancellation_StopsAndReports()
    {
        using var tmp = new TempDir();
        for (int i = 0; i < 20; i++) tmp.File($"s/f{i}.txt");
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var svc = new OperationService(new FakeRecycleBin());
        var r = svc.Run(new OperationRequest(OperationKind.Copy, new[] { tmp.Combine("s") }, tmp.Dir("t")), Always(ConflictAction.Skip), null, cts.Token);
        Assert.True(r.Cancelled);
    }

    [Fact]
    public void Settings_SaveLoadReset_AndCorruptFile()
    {
        using var tmp = new TempDir();
        string file = tmp.Combine("settings.json");
        var s = new SettingsService(file);
        s.Load();
        s.Current.TreeWidth = 333;
        s.Current.Panels[2].Path = "/some/path";
        s.Current.Panels[2].SortField = SortField.Size;
        s.Current.Favorites.Add(new FavoriteItem { Path = "/fav", Name = "fav" });
        s.Save();

        var s2 = new SettingsService(file);
        AppSettings loaded = s2.Load();
        Assert.Equal(333, loaded.TreeWidth);
        Assert.Equal("/some/path", loaded.Panels[2].Path);
        Assert.Equal(SortField.Size, loaded.Panels[2].SortField);
        Assert.Single(loaded.Favorites);

        s2.Reset();
        Assert.Equal(AppSettings.DefaultTreeWidth, new SettingsService(file).Load().TreeWidth);

        File.WriteAllText(file, "{ not json");
        AppSettings fallback = new SettingsService(file).Load();
        Assert.Equal(4, fallback.Panels.Count);
        Assert.True(File.Exists(file + ".bad"));
    }

    [Fact]
    public void Favorites_AddRemoveNoDuplicates()
    {
        using var tmp = new TempDir();
        var s = new SettingsService(tmp.Combine("settings.json"));
        s.Load();
        var fav = new FavoritesService(s, () => Array.Empty<QuickFolder>()); // 기본 즐겨찾기 없이 추가·삭제만 확인
        string dir = tmp.Dir("Projects");
        Assert.True(fav.Add(dir));
        Assert.False(fav.Add(dir + Path.DirectorySeparatorChar));
        Assert.Equal("Projects", fav.Items[0].Name);
        var reloaded = new SettingsService(tmp.Combine("settings.json"));
        reloaded.Load();
        Assert.Single(reloaded.Current.Favorites);
        Assert.True(fav.Remove(dir));
        Assert.Empty(fav.Items);
    }

    [Fact]
    public void PathUtil_Helpers()
    {
        Assert.NotNull(PathUtil.ValidateName("a:b"));
        Assert.NotNull(PathUtil.ValidateName("CON"));
        Assert.NotNull(PathUtil.ValidateName("name."));
        Assert.Null(PathUtil.ValidateName("정상 이름.txt"));
        string sep = Path.DirectorySeparatorChar.ToString();
        var (lo, hi) = PathUtil.DescendantRange("x" + sep + "a");
        Assert.Equal("x" + sep + "a" + sep, lo);
        Assert.True(string.CompareOrdinal("x" + sep + "a" + sep + "zzz", hi) < 0);
        Assert.True(string.CompareOrdinal("x" + sep + "ab", lo) < 0 || string.CompareOrdinal("x" + sep + "ab", hi) >= 0);
        using var tmp = new TempDir();
        tmp.File("f.txt");
        Assert.EndsWith("f (2).txt", PathUtil.MakeUniquePath(tmp.Path, "f.txt", false));
    }

    [Fact]
    public void FileItemComparer_FoldersFirst_NaturalOrder()
    {
        var items = new List<FileItem>
        {
            new("file10.txt", "/f10", false, 1, null),
            new("file2.txt", "/f2", false, 5, null),
            new("Zdir", "/z", true, null, null),
            new("adir", "/a", true, null, null),
        };
        FileItemComparer.Sort(items, SortField.Name, false);
        Assert.Equal(new[] { "adir", "Zdir", "file2.txt", "file10.txt" }, items.ConvertAll(i => i.Name));
        FileItemComparer.Sort(items, SortField.Size, true);
        Assert.Equal("file2.txt", items[2].Name);
    }
}
