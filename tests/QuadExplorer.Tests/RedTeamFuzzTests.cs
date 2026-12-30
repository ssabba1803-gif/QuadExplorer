using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using QuadExplorer.Models;
using QuadExplorer.Services;
using Xunit;

namespace QuadExplorer.Tests;

/// <summary>
/// 레드팀 2차: 무작위(고정 시드) 입력으로 정렬 비교자·경로 함수·검색을 두드린다.
/// 실패하면 메시지에 재현용 입력을 남긴다.
/// </summary>
public class RedTeamFuzzTests
{
    // 숫자(ASCII/전각/아랍-인도), 0, 문자, 한글, 대소문자, 무시 문자(소프트 하이픈·ZWJ), 결합 문자, 서로게이트 조각, 기호
    private static readonly string[] Alphabet =
    {
        "0", "1", "2", "9", "00", "a", "A", "b", "B", "z", "가", "나", "힣", "ㄱ", "-", "_", ".", " ", "(", ")",
        "３", "٣", "\u00AD", "\u200D", "\u0301", "é", "e\u0301", "😀", "\uD83D", "\uDE00", "ß", "ss", "İ", "ı", "~", "!",
    };

    private static string RandomName(Random r, int maxParts = 8)
    {
        var sb = new StringBuilder();
        int n = r.Next(0, maxParts + 1);
        for (int i = 0; i < n; i++) sb.Append(Alphabet[r.Next(Alphabet.Length)]);
        if (r.Next(10) == 0) sb.Append(new string('9', r.Next(20, 60))); // long digit runs (no numeric overflow)
        return sb.ToString();
    }

    private static string Show(string s) => string.Concat(s.Select(c => c < 128 && !char.IsControl(c) ? c.ToString() : $"\\u{(int)c:X4}"));

    [Theory]
    [InlineData("ko-KR")]
    [InlineData("en-US")]
    [InlineData("tr-TR")]
    public void NaturalComparer_IsConsistent_AntisymmetricAndTransitive(string culture)
    {
        CultureInfo saved = CultureInfo.CurrentCulture;
        try
        {
            try { CultureInfo.CurrentCulture = new CultureInfo(culture); } catch (CultureNotFoundException) { }
            var cmp = NaturalStringComparer.Instance;
            var r = new Random(12345);
            var names = Enumerable.Range(0, 400).Select(_ => RandomName(r)).ToList();
            foreach (string a in names)
                Assert.True(cmp.Compare(a, a) == 0, "reflexive: " + Show(a));
            for (int i = 0; i < 4000; i++)
            {
                string a = names[r.Next(names.Count)], b = names[r.Next(names.Count)];
                int ab = Math.Sign(cmp.Compare(a, b)), ba = Math.Sign(cmp.Compare(b, a));
                Assert.True(ab == -ba, $"antisymmetry: '{Show(a)}' vs '{Show(b)}' gave {ab} and {ba}");
            }
            for (int i = 0; i < 20000; i++)
            {
                string a = names[r.Next(names.Count)], b = names[r.Next(names.Count)], c = names[r.Next(names.Count)];
                int ab = Math.Sign(cmp.Compare(a, b)), bc = Math.Sign(cmp.Compare(b, c)), ac = Math.Sign(cmp.Compare(a, c));
                if (ab <= 0 && bc <= 0)
                    Assert.True(ac <= 0, $"transitivity: '{Show(a)}' <= '{Show(b)}' <= '{Show(c)}' but a > c");
            }
            // List.Sort 가 예외 없이 끝나고 결과가 정렬되어 있어야 함
            var sorted = new List<string>(names);
            sorted.Sort(cmp);
            for (int i = 1; i < sorted.Count; i++)
                Assert.True(cmp.Compare(sorted[i - 1], sorted[i]) <= 0, $"not sorted at {i}: '{Show(sorted[i - 1])}' > '{Show(sorted[i])}'");
        }
        finally
        {
            CultureInfo.CurrentCulture = saved;
        }
    }

    [Fact]
    public void NaturalComparer_NumbersCompareByValue()
    {
        var cmp = NaturalStringComparer.Instance;
        Assert.True(cmp.Compare("file2", "file10") < 0);
        Assert.True(cmp.Compare("file10", "file2") > 0);
        Assert.True(cmp.Compare("a" + new string('9', 40), "a1" + new string('0', 40)) < 0); // 긴 숫자도 오버플로 없이
        Assert.True(cmp.Compare("v1.2.10", "v1.2.9") > 0);
    }

    [Fact]
    public void FileItemComparer_AllFields_RandomItems_SortWithoutThrowing()
    {
        var r = new Random(777);
        var items = new List<FileItem>();
        for (int i = 0; i < 3000; i++)
        {
            string name = RandomName(r);
            if (name.Length == 0) name = "x";
            bool dir = r.Next(5) == 0;
            long? size = r.Next(6) == 0 ? null : r.NextInt64(0, long.MaxValue);
            DateTime? mod = r.Next(6) == 0 ? null : new DateTime(r.NextInt64(DateTime.MinValue.Ticks, DateTime.MaxValue.Ticks));
            items.Add(new FileItem(name, Path.Combine("C:", "p" + r.Next(5), name), dir, size, mod, r.Next(20) == 0));
        }
        foreach (SortField f in Enum.GetValues<SortField>())
        {
            foreach (bool desc in new[] { false, true })
            {
                var list = new List<FileItem>(items);
                FileItemComparer.Sort(list, f, desc);
                var cmp = new FileItemComparer(f, desc);
                for (int i = 1; i < list.Count; i++)
                    Assert.True(cmp.Compare(list[i - 1], list[i]) <= 0, $"{f} desc={desc} not sorted at {i}");
                // 폴더가 항상 먼저
                int firstFile = list.FindIndex(x => !x.IsDirectory);
                Assert.True(firstFile < 0 || list.Skip(firstFile).All(x => !x.IsDirectory), $"{f} desc={desc}: folders must come first");
            }
        }
    }

    [Fact]
    public void ListDirectory_FieldsMatchFileInfo()
    {
        // 목록 읽기를 FileSystemEnumerable로 바꾼 뒤에도 크기·날짜·폴더 여부가 FileInfo와 같아야 한다.
        using var tmp = new TempDir();
        string d = tmp.Dir("l");
        tmp.File("l/a.txt", "hello");
        tmp.File("l/b.bin", new string('x', 12345));
        tmp.Dir("l/sub");
        File.SetLastWriteTime(Path.Combine(d, "a.txt"), new DateTime(2001, 2, 3, 4, 5, 6, DateTimeKind.Local));
        var listing = new FileSystemService().ListDirectory(d, CancellationToken.None);
        Assert.Null(listing.Error);
        Assert.Equal(3, listing.Items.Count);
        foreach (FileItem it in listing.Items)
        {
            Assert.Equal(Path.Combine(d, it.Name), it.FullPath);
            if (it.IsDirectory)
            {
                Assert.Equal("sub", it.Name);
                Assert.Null(it.Size);
            }
            else
            {
                var fi = new FileInfo(it.FullPath);
                Assert.Equal(fi.Length, it.Size);
                Assert.Equal(fi.LastWriteTime, it.Modified);
            }
        }
        Assert.Equal(new DateTime(2001, 2, 3, 4, 5, 6), listing.Items.Single(i => i.Name == "a.txt").Modified);
    }

    public static IEnumerable<object[]> HostilePaths() => new[]
    {
        "", " ", "   ", "\"", "\"\"", "\\", "\\\\", "\\\\?\\", "\\\\?\\UNC\\", "\\\\.\\", "\\\\?\\C:", "C:", "c:", "C:\\", "C:/",
        "C:\\..\\..\\..", "..", ".", "...", "a\0b", "C:\\a\0b", "\\\\server", "\\\\server\\", "\\\\server\\share\\..\\..",
        "C:\\a<b>c|d", "C:\\a*?", "CON", "C:\\CON\\NUL", "::", "C::\\", "1:\\", "\t\n", "C:\\" + new string('a', 40000),
        "%TEMP%", "~", "C:\\a\\.\\b\\..\\c\\", "\\\\?\\C:\\a\\..", "\uD800", "C:\\\uD800\\x", "C:\\😀\\가", "/", "//", "///x",
    }.Select(p => new object[] { p });

    [Theory]
    [MemberData(nameof(HostilePaths))]
    public void PathUtil_HostilePaths_NeverThrow(string p)
    {
        // 사용자가 경로 입력 상자에 아무거나 넣어도 이 함수들은 예외를 내면 안 된다(UI 스레드에서 호출됨).
        _ = PathUtil.Normalize(p);
        _ = PathUtil.ToIo(p);
        _ = PathUtil.FromIo(p);
        _ = PathUtil.SafeGetRoot(p);
        _ = PathUtil.IsRoot(p);
        _ = PathUtil.GetParent(p);
        _ = PathUtil.PathEquals(p, p);
        _ = PathUtil.PathEquals(p, @"C:\");
        _ = PathUtil.IsSameOrDescendant(p, @"C:\");
        _ = PathUtil.IsSameOrDescendant(@"C:\x", p);
        _ = PathUtil.IsSameVolume(p, @"C:\");
        _ = PathUtil.GetDisplayName(p);
        _ = PathUtil.ValidateName(p);
        _ = PathUtil.DirExists(p);
        _ = PathUtil.FileExists(p);
    }

    [Theory]
    [InlineData("pla\0in")]
    [InlineData("pl\u0001a\u001Fin")]
    [InlineData("\0plain\0")]
    [InlineData("plain\u007F")]
    public void Search_ControlCharsInQuery_AreIgnored_NotSqlError(string q)
    {
        // 회귀: 검색어 중간의 NUL 때문에 SQLite가 "unterminated string" 예외를 냈다.
        using var tmp = new TempDir();
        string root = tmp.Dir("root");
        tmp.File("root/plain.txt");
        using var db = new DatabaseService(Path.Combine(tmp.Path, "db", "index.db"));
        db.Initialize();
        new IndexingService(db, new IndexingOptions { Root = root, UseUsnJournal = false, UseFileWatcher = false, ThrottleMs = 0 }).RunScan(false, CancellationToken.None);
        var search = new SearchService(db);
        var names = search.SearchPage(q, SortField.Name, false, 0, 100, CancellationToken.None).Items.Select(x => x.Name).ToList();
        Assert.Contains("plain.txt", names);
        Assert.True(search.Count(q, CancellationToken.None) >= 1);
    }

    [Fact]
    public void Search_RandomUnicodeFuzz_NeverThrows()
    {
        using var tmp = new TempDir();
        string root = tmp.Dir("root");
        var r = new Random(4242);
        var created = new List<string>();
        for (int i = 0; i < 60; i++)
        {
            string name = RandomName(r, 6).Replace("\uD83D", "").Replace("\uDE00", "");
            name = new string(name.Where(c => c >= 32 && "\\/:*?\"<>|".IndexOf(c) < 0).ToArray()).Trim().TrimEnd('.');
            if (name.Length == 0 || PathUtil.ValidateName(name) != null) continue;
            try { File.WriteAllText(Path.Combine(root, name + "_" + i + ".txt"), "x"); created.Add(name + "_" + i + ".txt"); } catch (IOException) { }
        }
        using var db = new DatabaseService(Path.Combine(tmp.Path, "db", "index.db"));
        db.Initialize();
        var idx = new IndexingService(db, new IndexingOptions { Root = root, UseUsnJournal = false, UseFileWatcher = false, ThrottleMs = 0 });
        idx.RunScan(false, CancellationToken.None);
        var search = new SearchService(db);
        for (int i = 0; i < 300; i++)
        {
            var sb = new StringBuilder();
            int len = r.Next(0, 12);
            for (int k = 0; k < len; k++)
            {
                int kind = r.Next(4);
                sb.Append(kind switch
                {
                    0 => Alphabet[r.Next(Alphabet.Length)],
                    1 => ((char)r.Next(0, 0x80)).ToString(),
                    2 => ((char)r.Next(0xAC00, 0xD7A4)).ToString(),
                    _ => ((char)r.Next(0, 0x10000)).ToString(),
                });
            }
            string q = sb.ToString();
            try
            {
                var page = search.SearchPage(q, (SortField)(i % 5), i % 2 == 0, 0, 50, CancellationToken.None);
                int count = search.Count(q, CancellationToken.None);
                Assert.True(count >= page.Items.Count || count == SearchService.CountCap, $"count {count} < page {page.Items.Count} for '{Show(q)}'");
            }
            catch (Exception ex) when (ex is not Xunit.Sdk.XunitException)
            {
                Assert.Fail($"query '{Show(q)}' threw {ex.GetType().Name}: {ex.Message}");
            }
        }
        // 만든 파일 이름의 일부(3자 이상)로 찾으면 그 파일이 나와야 함
        foreach (string name in created.Take(20))
        {
            // 1~2자 검색은 설계상 앞부분 일치만 하므로, 앞뒤 공백을 빼고 3자 이상인 부분 문자열로 확인한다.
            string part = name.Length >= 5 ? name.Substring(1, 3) : name;
            if (part.Trim().Length < 3) continue;
            var found = search.SearchPage(part, SortField.Name, false, 0, 5000, CancellationToken.None).Items.Select(x => x.Name).ToList();
            Assert.True(found.Contains(name), $"'{Show(part)}' should find '{Show(name)}'");
        }
    }
}
