using System;
using System.IO;
using System.Linq;
using System.Threading;
using QuadExplorer.Models;
using QuadExplorer.Services;
using Xunit;

namespace QuadExplorer.Tests;

public class CompareTests
{
    private static readonly DateTime T0 = new(2024, 1, 1, 12, 0, 0);

    private static FileItem F(string name, long size, DateTime time) => new(name, "/l/" + name, false, size, time);
    private static FileItem D(string name) => new(name, "/l/" + name, true, null, T0);

    [Fact]
    public void Align_MatchesByNameCaseInsensitive_FoldersFirst()
    {
        var left = new[] { F("b.txt", 1, T0), F("A.txt", 1, T0), D("zdir") };
        var right = new[] { F("a.TXT", 1, T0), F("c.txt", 1, T0), D("ZDIR") };
        var rows = CompareService.Align(left, right);
        Assert.Equal(4, rows.Count);
        Assert.True(rows[0].IsDirectory && rows[0].IsPair);
        Assert.Equal("A.txt", rows[1].Left!.Name);
        Assert.Equal("a.TXT", rows[1].Right!.Name);
        Assert.Null(rows[2].Right); // b.txt 왼쪽만
        Assert.Null(rows[3].Left);  // c.txt 오른쪽만
    }

    [Fact]
    public void Align_FileAndFolderWithSameName_AreSeparateRows()
    {
        var rows = CompareService.Align(new[] { D("x") }, new[] { F("x", 1, T0) });
        Assert.Equal(2, rows.Count);
        Assert.All(rows, r => Assert.False(r.IsPair));
    }

    [Fact]
    public void Classify_SizeAndDate()
    {
        var tol = TimeSpan.FromSeconds(2);
        Assert.Equal((CompareStatus.Same, CompareStatus.Same),
            CompareService.ClassifyFiles(10, T0, 10, T0.AddSeconds(1), CompareMethod.SizeAndDate, tol));
        Assert.Equal((CompareStatus.DifferentNewer, CompareStatus.DifferentOlder),
            CompareService.ClassifyFiles(10, T0.AddHours(1), 10, T0, CompareMethod.SizeAndDate, tol));
        Assert.Equal((CompareStatus.DifferentOlder, CompareStatus.DifferentNewer),
            CompareService.ClassifyFiles(10, T0, 11, T0.AddDays(1), CompareMethod.SizeAndDate, tol));
        Assert.Equal((CompareStatus.Different, CompareStatus.Different),
            CompareService.ClassifyFiles(10, T0, 11, T0, CompareMethod.SizeAndDate, tol));
        // 내용 모드: 크기 같으면 내용 비교 필요
        Assert.Equal((CompareStatus.Pending, CompareStatus.Pending),
            CompareService.ClassifyFiles(10, T0, 10, T0.AddDays(3), CompareMethod.Content, tol));
    }

    [Fact]
    public void Classify_Rows_OneSidedAndFolders()
    {
        var rows = CompareService.Align(new[] { F("only_left", 1, T0), D("d") }, new[] { F("only_right", 1, T0), D("d") });
        foreach (var r in rows) CompareService.Classify(r, CompareMethod.SizeAndDate);
        Assert.Equal(CompareStatus.Pending, rows.Single(r => r.IsDirectory).LeftStatus);
        Assert.Equal(CompareStatus.LeftOnly, rows.Single(r => r.Name == "only_left").LeftStatus);
        Assert.Equal(CompareStatus.RightOnly, rows.Single(r => r.Name == "only_right").RightStatus);
    }

    [Fact]
    public void ContentCompare_FindsFirstDifference()
    {
        using var tmp = new TempDir();
        string a = tmp.File("a.txt", "hello world");
        string b = tmp.File("b.txt", "hello World");
        string c = tmp.File("c.txt", "hello world");
        var r = CompareService.CompareContent(a, b, CancellationToken.None);
        Assert.False(r.Equal);
        Assert.Equal(6, r.FirstDifferenceOffset);
        Assert.True(CompareService.CompareContent(a, c, CancellationToken.None).Equal);
    }

    [Fact]
    public void FolderTrees_DetectDescendantDifference()
    {
        using var tmp = new TempDir();
        tmp.File("L/sub/deep/x.txt", "same");
        tmp.File("R/sub/deep/x.txt", "same");
        var t = DateTime.Now.AddMinutes(-10);
        foreach (string p in new[] { "L/sub/deep/x.txt", "R/sub/deep/x.txt" }) File.SetLastWriteTime(tmp.Combine(p), t);
        Assert.Equal(CompareStatus.Same, CompareService.CompareFolderTrees(tmp.Combine("L"), tmp.Combine("R"), CompareMethod.SizeAndDate, CancellationToken.None));

        File.WriteAllText(tmp.Combine("R/sub/deep/x.txt"), "SAME");
        File.SetLastWriteTime(tmp.Combine("R/sub/deep/x.txt"), t);
        // 크기+날짜로는 같음, 내용으로는 다름
        Assert.Equal(CompareStatus.Same, CompareService.CompareFolderTrees(tmp.Combine("L"), tmp.Combine("R"), CompareMethod.SizeAndDate, CancellationToken.None));
        Assert.Equal(CompareStatus.Different, CompareService.CompareFolderTrees(tmp.Combine("L"), tmp.Combine("R"), CompareMethod.Content, CancellationToken.None));

        tmp.File("R/sub/extra.txt");
        Assert.Equal(CompareStatus.Different, CompareService.CompareFolderTrees(tmp.Combine("L"), tmp.Combine("R"), CompareMethod.SizeAndDate, CancellationToken.None));
    }

    [Fact]
    public void FolderTrees_RespectsLimit()
    {
        using var tmp = new TempDir();
        for (int i = 0; i < 10; i++)
        {
            tmp.File($"L/f{i}.txt");
            tmp.File($"R/f{i}.txt");
            File.SetLastWriteTime(tmp.Combine($"L/f{i}.txt"), T0);
            File.SetLastWriteTime(tmp.Combine($"R/f{i}.txt"), T0);
        }
        var limits = new CompareLimits { MaxEntriesPerFolder = 5 };
        Assert.Equal(CompareStatus.Unknown, CompareService.CompareFolderTrees(tmp.Combine("L"), tmp.Combine("R"), CompareMethod.SizeAndDate, CancellationToken.None, limits));
    }
}
