using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using QuadExplorer.Services;
using Xunit;

namespace QuadExplorer.Tests;

public class DiffTests
{
    /// <summary>편집 스크립트를 적용해 b를 재구성할 수 있어야 하고, a의 줄을 모두 소비해야 한다.</summary>
    private static void AssertValidScript(IReadOnlyList<string> a, IReadOnlyList<string> b, List<Edit> edits)
    {
        var rebuilt = new List<string>();
        int ai = 0, bi = 0;
        foreach (Edit e in edits)
        {
            switch (e.Kind)
            {
                case EditKind.Equal:
                    Assert.Equal(ai, e.AIndex);
                    Assert.Equal(bi, e.BIndex);
                    Assert.Equal(a[e.AIndex], b[e.BIndex]);
                    rebuilt.Add(a[ai]);
                    ai++;
                    bi++;
                    break;
                case EditKind.Delete:
                    Assert.Equal(ai, e.AIndex);
                    ai++;
                    break;
                case EditKind.Insert:
                    Assert.Equal(bi, e.BIndex);
                    rebuilt.Add(b[bi]);
                    bi++;
                    break;
            }
        }
        Assert.Equal(a.Count, ai);
        Assert.Equal(b.Count, bi);
        Assert.Equal(b, rebuilt);
    }

    private static int EditDistance(List<Edit> edits) => edits.Count(e => e.Kind != EditKind.Equal);

    /// <summary>LCS 동적 계획법으로 최소 편집 거리 계산(검증용).</summary>
    private static int MinDistance(string[] a, string[] b)
    {
        var dp = new int[a.Length + 1, b.Length + 1];
        for (int i = a.Length - 1; i >= 0; i--)
            for (int j = b.Length - 1; j >= 0; j--)
                dp[i, j] = a[i] == b[j] ? dp[i + 1, j + 1] + 1 : Math.Max(dp[i + 1, j], dp[i, j + 1]);
        int lcs = dp[0, 0];
        return a.Length + b.Length - 2 * lcs;
    }

    [Theory]
    [InlineData("", "")]
    [InlineData("a", "")]
    [InlineData("", "a")]
    [InlineData("abc", "abc")]
    [InlineData("abcabba", "cbabac")]
    [InlineData("xaxbxc", "abc")]
    [InlineData("abcdef", "fedcba")]
    [InlineData("aaaa", "aa")]
    public void Myers_ProducesMinimalValidScript(string sa, string sb)
    {
        string[] a = sa.Select(c => c.ToString()).ToArray();
        string[] b = sb.Select(c => c.ToString()).ToArray();
        List<Edit> edits = TextDiff.DiffLines(a, b);
        AssertValidScript(a, b, edits);
        Assert.Equal(MinDistance(a, b), EditDistance(edits));
    }

    [Fact]
    public void Myers_RandomInputs_AreMinimal()
    {
        var rnd = new Random(12345);
        for (int t = 0; t < 300; t++)
        {
            string[] a = Enumerable.Range(0, rnd.Next(0, 40)).Select(_ => ((char)('a' + rnd.Next(4))).ToString()).ToArray();
            string[] b = Enumerable.Range(0, rnd.Next(0, 40)).Select(_ => ((char)('a' + rnd.Next(4))).ToString()).ToArray();
            List<Edit> edits = TextDiff.DiffLines(a, b);
            AssertValidScript(a, b, edits);
            Assert.Equal(MinDistance(a, b), EditDistance(edits));
        }
    }

    [Fact]
    public void SideBySide_PairsChangesAndMarksOneSided()
    {
        string[] a = { "one", "two", "three", "four" };
        string[] b = { "one", "TWO", "three", "four", "five" };
        List<DiffLine> rows = TextDiff.BuildSideBySide(a, b, TextDiff.DiffLines(a, b));
        Assert.Equal(5, rows.Count);
        Assert.Equal(DiffLineKind.Same, rows[0].Kind);
        Assert.Equal(DiffLineKind.Changed, rows[1].Kind);
        Assert.Equal("two", rows[1].LeftText);
        Assert.Equal("TWO", rows[1].RightText);
        Assert.Equal(DiffLineKind.RightOnly, rows[4].Kind);
        Assert.Null(rows[4].LeftNo);
        Assert.Equal(5, rows[4].RightNo);
    }

    [Fact]
    public void Intraline_FindsMiddleChange()
    {
        var (ls, ll, rs, rl) = TextDiff.IntralineRange("int value = 10;", "int value = 2000;");
        Assert.Equal(12, ls);
        Assert.Equal(1, ll);
        Assert.Equal(12, rs);
        Assert.Equal(3, rl);
    }

    [Fact]
    public void SplitLines_HandlesAllNewlineStyles()
    {
        Assert.Equal(new[] { "a", "b", "c", "" , "d" }, TextDiff.SplitLines("a\r\nb\nc\r\rd"));
        Assert.Empty(TextDiff.SplitLines(""));
        Assert.Equal(new[] { "x" }, TextDiff.SplitLines("x\n"));
    }

    [Fact]
    public void EncodingDetector_DetectsBomUtf8AndCp949()
    {
        byte[] bom = new byte[] { 0xEF, 0xBB, 0xBF }.Concat(Encoding.UTF8.GetBytes("가나")).ToArray();
        Assert.Equal("UTF-8 BOM", EncodingDetector.Detect(bom, bom.Length).name);
        byte[] utf8 = Encoding.UTF8.GetBytes("한글 텍스트");
        Assert.Equal("UTF-8", EncodingDetector.Detect(utf8, utf8.Length).name);
        EncodingDetector.EnsureCodePages();
        byte[] cp949 = Encoding.GetEncoding(949).GetBytes("한글 텍스트");
        Assert.Equal("CP949", EncodingDetector.Detect(cp949, cp949.Length).name);
        Assert.Equal("한글 텍스트", EncodingDetector.Decode(cp949, cp949.Length, out _));
    }

    [Fact]
    public void FileDiff_TextAndBinary()
    {
        using var tmp = new TempDir();
        string l = tmp.File("l.txt", "a\nb\nc\n");
        string r = tmp.File("r.txt", "a\nB\nc\nd\n");
        FileDiffDocument doc = FileDiffService.Load(l, r, CancellationToken.None);
        Assert.False(doc.IsBinary);
        Assert.Equal(2, doc.DifferenceCount);

        string bl = tmp.Combine("l.bin");
        string br = tmp.Combine("r.bin");
        File.WriteAllBytes(bl, new byte[] { 0, 1, 2, 3, 4 });
        File.WriteAllBytes(br, new byte[] { 0, 1, 2, 9, 4 });
        FileDiffDocument bin = FileDiffService.Load(bl, br, CancellationToken.None);
        Assert.True(bin.IsBinary);
        Assert.False(bin.BinaryEqual);
        Assert.Equal(3, bin.FirstDifferenceOffset);
    }
}
