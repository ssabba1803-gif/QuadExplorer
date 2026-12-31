using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using QuadExplorer.Models;

namespace QuadExplorer.Services;

public enum CompareMethod
{
    /// <summary>크기 + 수정 날짜(빠름).</summary>
    SizeAndDate,
    /// <summary>내용(바이트 단위). 사용자가 명시적으로 선택했을 때만 파일 내용을 읽는다.</summary>
    Content,
}

/// <summary>정렬된 비교 행: 왼쪽/오른쪽 항목(없으면 null).</summary>
public sealed class CompareRow
{
    public CompareRow(FileItem? left, FileItem? right)
    {
        Left = left;
        Right = right;
    }

    public FileItem? Left { get; }
    public FileItem? Right { get; }
    public CompareStatus LeftStatus { get; set; }
    public CompareStatus RightStatus { get; set; }
    public string Name => Left?.Name ?? Right?.Name ?? string.Empty;
    public bool IsDirectory => (Left ?? Right)?.IsDirectory ?? false;
    public bool IsPair => Left != null && Right != null;
    public bool NeedsFolderCompare => IsPair && IsDirectory;
    public bool NeedsContentCompare { get; set; }

    public bool IsDifferent => LeftStatus != CompareStatus.Same && LeftStatus != CompareStatus.None
                               || RightStatus != CompareStatus.Same && RightStatus != CompareStatus.None;
}

public sealed record ContentCompareResult(bool Equal, long FirstDifferenceOffset);

public sealed class CompareLimits
{
    /// <summary>폴더 하나(양쪽 하위 전체)에서 살펴볼 최대 항목 수.</summary>
    public int MaxEntriesPerFolder { get; init; } = 20000;
    /// <summary>폴더 내용 비교 시 읽을 최대 바이트(양쪽 합).</summary>
    public long MaxContentBytesPerFolder { get; init; } = 512L * 1024 * 1024;
    /// <summary>수정 시각 허용 오차(FAT/네트워크 드라이브 2초 단위 대비).</summary>
    public TimeSpan TimeTolerance { get; init; } = TimeSpan.FromSeconds(2);
}

/// <summary>
/// 패널 1·2 폴더 비교. 사용자가 비교를 켰을 때만 호출된다(자동 실행 없음).
/// </summary>
public static class CompareService
{
    public static readonly CompareLimits DefaultLimits = new();

    /// <summary>이름(대소문자 무시)으로 맞춰 정렬한 행 목록. 폴더 먼저, 자연 정렬. 같은 이름이라도 파일/폴더가 다르면 별도 행.</summary>
    public static List<CompareRow> Align(IEnumerable<FileItem> left, IEnumerable<FileItem> right)
    {
        static string Key(FileItem f) => (f.IsDirectory ? "D|" : "F|") + f.Name.ToLowerInvariant();
        var l = new Dictionary<string, FileItem>(StringComparer.Ordinal);
        foreach (FileItem f in left) if (!f.IsPlaceholder) l.TryAdd(Key(f), f);
        var r = new Dictionary<string, FileItem>(StringComparer.Ordinal);
        foreach (FileItem f in right) if (!f.IsPlaceholder) r.TryAdd(Key(f), f);
        var keys = new HashSet<string>(l.Keys, StringComparer.Ordinal);
        keys.UnionWith(r.Keys);
        var rows = new List<CompareRow>(keys.Count);
        foreach (string k in keys)
        {
            l.TryGetValue(k, out FileItem? li);
            r.TryGetValue(k, out FileItem? ri);
            rows.Add(new CompareRow(li, ri));
        }
        rows.Sort((x, y) =>
        {
            if (x.IsDirectory != y.IsDirectory) return x.IsDirectory ? -1 : 1;
            int c = NaturalStringComparer.Instance.Compare(x.Name, y.Name);
            return c != 0 ? c : string.CompareOrdinal(x.Name, y.Name);
        });
        return rows;
    }

    /// <summary>행의 1차 분류(파일은 크기/날짜로, 폴더 쌍은 Pending, 내용 비교가 필요한 파일은 Pending).</summary>
    public static void Classify(CompareRow row, CompareMethod method, CompareLimits? limits = null)
    {
        limits ??= DefaultLimits;
        if (row.Left != null && row.Right == null)
        {
            row.LeftStatus = CompareStatus.LeftOnly;
            row.RightStatus = CompareStatus.None;
            return;
        }
        if (row.Left == null && row.Right != null)
        {
            row.LeftStatus = CompareStatus.None;
            row.RightStatus = CompareStatus.RightOnly;
            return;
        }
        if (row.Left == null || row.Right == null) return;
        if (row.IsDirectory)
        {
            row.LeftStatus = row.RightStatus = CompareStatus.Pending;
            return;
        }
        var (ls, rs) = ClassifyFiles(row.Left.Size, row.Left.Modified, row.Right.Size, row.Right.Modified, method, limits.TimeTolerance);
        row.LeftStatus = ls;
        row.RightStatus = rs;
        row.NeedsContentCompare = ls == CompareStatus.Pending;
    }

    /// <summary>파일 두 개의 분류. 내용 모드에서 크기가 같으면 Pending(내용 비교 필요).</summary>
    public static (CompareStatus left, CompareStatus right) ClassifyFiles(long? lSize, DateTime? lTime, long? rSize, DateTime? rTime,
        CompareMethod method, TimeSpan tolerance)
    {
        bool sizeEqual = lSize == rSize;
        bool timeEqual = lTime.HasValue && rTime.HasValue
            ? (lTime.Value - rTime.Value).Duration() <= tolerance
            : lTime == rTime;
        if (method == CompareMethod.Content)
        {
            if (sizeEqual) return (CompareStatus.Pending, CompareStatus.Pending);
            return MarkNewer(lTime, rTime, timeEqual);
        }
        if (sizeEqual && timeEqual) return (CompareStatus.Same, CompareStatus.Same);
        return MarkNewer(lTime, rTime, timeEqual);
    }

    private static (CompareStatus, CompareStatus) MarkNewer(DateTime? lTime, DateTime? rTime, bool timeEqual)
    {
        if (timeEqual || lTime == null || rTime == null) return (CompareStatus.Different, CompareStatus.Different);
        return lTime > rTime
            ? (CompareStatus.DifferentNewer, CompareStatus.DifferentOlder)
            : (CompareStatus.DifferentOlder, CompareStatus.DifferentNewer);
    }

    /// <summary>내용 비교 결과(크기 같다고 판정된 뒤)에 따라 상태를 정한다.</summary>
    public static (CompareStatus left, CompareStatus right) FromContent(bool equal, DateTime? lTime, DateTime? rTime, TimeSpan tolerance)
    {
        if (equal) return (CompareStatus.Same, CompareStatus.Same);
        bool timeEqual = lTime.HasValue && rTime.HasValue ? (lTime.Value - rTime.Value).Duration() <= tolerance : lTime == rTime;
        return MarkNewer(lTime, rTime, timeEqual);
    }

    /// <summary>바이트 단위 비교(스트리밍, 취소 가능). 첫 번째 다른 위치를 돌려준다(같으면 -1).</summary>
    public static ContentCompareResult CompareContent(string leftPath, string rightPath, CancellationToken ct)
    {
        const int buf = 256 * 1024;
        using var a = new FileStream(leftPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, buf, FileOptions.SequentialScan);
        using var b = new FileStream(rightPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, buf, FileOptions.SequentialScan);
        byte[] ba = new byte[buf];
        byte[] bb = new byte[buf];
        long offset = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            int ra = ReadFull(a, ba);
            int rb = ReadFull(b, bb);
            int common = Math.Min(ra, rb);
            int mismatch = ba.AsSpan(0, common).CommonPrefixLength(bb.AsSpan(0, common));
            if (mismatch < common) return new ContentCompareResult(false, offset + mismatch);
            if (ra != rb) return new ContentCompareResult(false, offset + common);
            if (ra == 0) return new ContentCompareResult(true, -1);
            offset += ra;
        }
    }

    private static int ReadFull(Stream s, byte[] buffer)
    {
        int total = 0;
        while (total < buffer.Length)
        {
            int n = s.Read(buffer, total, buffer.Length - total);
            if (n == 0) break;
            total += n;
        }
        return total;
    }

    /// <summary>
    /// 두 폴더 트리를 재귀(반복 순회)로 비교해 하위에 차이가 있는지 판단한다.
    /// 반환: Same / Different / Unknown(한도 초과 또는 접근 불가).
    /// </summary>
    public static CompareStatus CompareFolderTrees(string left, string right, CompareMethod method, CancellationToken ct, CompareLimits? limits = null)
    {
        limits ??= DefaultLimits;
        var options = new EnumerationOptions { IgnoreInaccessible = false, AttributesToSkip = 0, RecurseSubdirectories = false };
        var stack = new Stack<(string l, string r)>();
        stack.Push((left, right));
        int seen = 0;
        long bytesRead = 0;
        bool unknown = false;
        while (stack.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var (ld, rd) = stack.Pop();
            Dictionary<string, FileSystemInfo> lm, rm;
            try
            {
                lm = List(ld, options);
                rm = List(rd, options);
            }
            catch (Exception)
            {
                unknown = true;
                continue;
            }
            if (lm.Count != rm.Count) return CompareStatus.Different;
            foreach (var (key, li) in lm)
            {
                ct.ThrowIfCancellationRequested();
                if (++seen > limits.MaxEntriesPerFolder) return CompareStatus.Unknown;
                if (!rm.TryGetValue(key, out FileSystemInfo? ri)) return CompareStatus.Different;
                bool lDir = (li.Attributes & FileAttributes.Directory) != 0;
                if (lDir)
                {
                    if ((li.Attributes & FileAttributes.ReparsePoint) == 0 && (ri.Attributes & FileAttributes.ReparsePoint) == 0)
                        stack.Push((li.FullName, ri.FullName));
                    continue;
                }
                long ls = ((FileInfo)li).Length, rs = ((FileInfo)ri).Length;
                var (st, _) = ClassifyFiles(ls, li.LastWriteTime, rs, ri.LastWriteTime, method, limits.TimeTolerance);
                if (st == CompareStatus.Pending)
                {
                    bytesRead += ls * 2;
                    if (bytesRead > limits.MaxContentBytesPerFolder) return CompareStatus.Unknown;
                    try
                    {
                        if (!CompareContent(li.FullName, ri.FullName, ct).Equal) return CompareStatus.Different;
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception)
                    {
                        unknown = true;
                    }
                }
                else if (st != CompareStatus.Same)
                {
                    return CompareStatus.Different;
                }
            }
        }
        return unknown ? CompareStatus.Unknown : CompareStatus.Same;
    }

    private static Dictionary<string, FileSystemInfo> List(string dir, EnumerationOptions options)
    {
        var map = new Dictionary<string, FileSystemInfo>(StringComparer.Ordinal);
        foreach (FileSystemInfo fsi in new DirectoryInfo(dir).EnumerateFileSystemInfos("*", options))
        {
            bool isDir = (fsi.Attributes & FileAttributes.Directory) != 0;
            map.TryAdd((isDir ? "D|" : "F|") + fsi.Name.ToLowerInvariant(), fsi);
        }
        return map;
    }
}

/// <summary>텍스트 인코딩 판별(UTF-8 BOM / UTF-16 BOM / UTF-8 / CP949).</summary>
public static class EncodingDetector
{
    private static bool s_registered;

    public static void EnsureCodePages()
    {
        if (s_registered) return;
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        s_registered = true;
    }

    public static bool LooksBinary(byte[] data, int length)
    {
        if (length >= 2 && ((data[0] == 0xFF && data[1] == 0xFE) || (data[0] == 0xFE && data[1] == 0xFF))) return false;
        int n = Math.Min(length, 8000);
        for (int i = 0; i < n; i++)
        {
            if (data[i] == 0) return true;
        }
        return false;
    }

    /// <summary>인코딩과 BOM 길이, 표시 이름.</summary>
    public static (Encoding encoding, int bomLength, string name) Detect(byte[] data, int length)
    {
        if (length >= 3 && data[0] == 0xEF && data[1] == 0xBB && data[2] == 0xBF) return (new UTF8Encoding(false), 3, "UTF-8 BOM");
        if (length >= 2 && data[0] == 0xFF && data[1] == 0xFE) return (Encoding.Unicode, 2, "UTF-16 LE");
        if (length >= 2 && data[0] == 0xFE && data[1] == 0xFF) return (Encoding.BigEndianUnicode, 2, "UTF-16 BE");
        try
        {
            new UTF8Encoding(false, true).GetCharCount(data, 0, length);
            return (new UTF8Encoding(false), 0, "UTF-8");
        }
        catch (DecoderFallbackException)
        {
            EnsureCodePages();
            return (Encoding.GetEncoding(949), 0, "CP949");
        }
    }

    public static string Decode(byte[] data, int length, out string encodingName)
    {
        var (enc, bom, name) = Detect(data, length);
        encodingName = name;
        return enc.GetString(data, bom, length - bom);
    }
}

public sealed class FileDiffDocument
{
    public string LeftPath { get; init; } = string.Empty;
    public string RightPath { get; init; } = string.Empty;
    public bool IsBinary { get; init; }
    public bool BinaryEqual { get; init; }
    public long FirstDifferenceOffset { get; init; } = -1;
    /// <summary>줄 수가 <see cref="FileDiffService.MaxTextLines"/>를 넘어 전체 diff를 계산하지 않았을 때 true.</summary>
    public bool TooManyLines { get; init; }
    public string? Message { get; init; }
    public string LeftEncoding { get; init; } = string.Empty;
    public string RightEncoding { get; init; } = string.Empty;
    public List<DiffLine> Lines { get; init; } = new();
    public int DifferenceCount { get; init; }
}

/// <summary>두 파일을 읽어 나란히 보기 문서를 만든다(읽기 전용).</summary>
public static class FileDiffService
{
    public const long MaxTextBytes = 20L * 1024 * 1024;
    /// <summary>텍스트 비교를 시도하는 최대 줄 수(양쪽 각각). 짧은 줄이 수백만 개인 파일(20MB 이하)에서 메모리·CPU가 폭증하지 않도록 전체 diff 전에 막는다.</summary>
    public const int MaxTextLines = 100_000;

    public static FileDiffDocument Load(string leftPath, string rightPath, CancellationToken ct)
    {
        leftPath = PathUtil.ToIo(leftPath);
        rightPath = PathUtil.ToIo(rightPath);
        var lf = new FileInfo(leftPath);
        var rf = new FileInfo(rightPath);
        if (!lf.Exists || !rf.Exists)
            return new FileDiffDocument { LeftPath = PathUtil.FromIo(leftPath), RightPath = PathUtil.FromIo(rightPath), Message = "파일을 찾을 수 없습니다." };

        byte[] lHead = ReadHead(leftPath, 8192, out int lHeadLen);
        byte[] rHead = ReadHead(rightPath, 8192, out int rHeadLen);
        bool binary = EncodingDetector.LooksBinary(lHead, lHeadLen) || EncodingDetector.LooksBinary(rHead, rHeadLen);
        bool tooLarge = lf.Length > MaxTextBytes || rf.Length > MaxTextBytes;
        if (binary || tooLarge)
            return BinaryOrSizeSummary(leftPath, rightPath, binary, lf.Length, rf.Length, ct);

        // 1차 검사: 전체 파일을 읽어 byte[]·문자열·줄 배열을 만들기 전에 스트림으로 줄 수를 세고, 한도를 넘는 즉시 읽기를 멈춘다.
        // 줄은 최소 1바이트(줄바꿈)를 쓰므로 파일 크기가 한도 이하이면 줄 수가 한도를 넘을 수 없어 세지 않는다( null ).
        int? lFileLines = lf.Length > MaxTextLines ? CountFileLinesUpTo(leftPath, MaxTextLines, ct) : null;
        int? rFileLines = rf.Length > MaxTextLines ? CountFileLinesUpTo(rightPath, MaxTextLines, ct) : null;
        if (lFileLines > MaxTextLines || rFileLines > MaxTextLines)
            return TooManyLines(leftPath, rightPath, lFileLines, rFileLines, string.Empty, string.Empty);

        AfterSizeCheckHookForTest?.Invoke(leftPath);
        // 크기 검사 뒤 파일이 커졌을 수 있다(TOCTOU). 스트림에서 한도+1바이트까지만 읽고 넘으면 즉시 멈춰
        // 메모리를 더 쓰지 않고 바이너리/크기 요약으로 전환한다.
        // 왼쪽이 한도를 넘으면 오른쪽을 한도+1바이트까지 버퍼링하지 않고 바로 요약으로 간다(요약 비교는 스트리밍).
        byte[]? lb = ReadAllShared(leftPath, MaxTextBytes, out long lRead, ct);
        if (lb == null)
            return BinaryOrSizeSummary(leftPath, rightPath, binary: false, Math.Max(lf.Length, lRead), rf.Length, ct);
        ct.ThrowIfCancellationRequested();
        byte[]? rb = ReadAllShared(rightPath, MaxTextBytes, out long rRead, ct);
        ct.ThrowIfCancellationRequested();
        if (rb == null)
            return BinaryOrSizeSummary(leftPath, rightPath, binary: false, Math.Max(lf.Length, lRead), Math.Max(rf.Length, rRead), ct);
        string lt = EncodingDetector.Decode(lb, lb.Length, out string lEnc);
        string rt = EncodingDetector.Decode(rb, rb.Length, out string rEnc);
        // 2차 방어: 줄을 나누는 도중에 한도를 넘는 즉시 그만두고 줄 배열을 끝까지 만들지 않는다.
        string[]? la = TextDiff.SplitLinesUpTo(lt, MaxTextLines, out int lLineCount);
        string[]? ra = TextDiff.SplitLinesUpTo(rt, MaxTextLines, out int rLineCount);
        if (la == null || ra == null)
            return TooManyLines(leftPath, rightPath, lLineCount, rLineCount, lEnc, rEnc);
        List<Edit> edits = TextDiff.DiffLines(la, ra, ct);
        List<DiffLine> lines = TextDiff.BuildSideBySide(la, ra, edits);
        int diffBlocks = 0;
        bool inDiff = false;
        foreach (DiffLine l in lines)
        {
            bool d = l.Kind != DiffLineKind.Same;
            if (d && !inDiff) diffBlocks++;
            inDiff = d;
        }
        return new FileDiffDocument
        {
            LeftPath = PathUtil.FromIo(leftPath),
            RightPath = PathUtil.FromIo(rightPath),
            LeftEncoding = lEnc,
            RightEncoding = rEnc,
            Lines = lines,
            DifferenceCount = diffBlocks,
            Message = diffBlocks == 0 ? (lb.AsSpan().SequenceEqual(rb) ? "두 파일이 같습니다." : "텍스트 내용은 같습니다(인코딩 또는 줄바꿈 차이).") : null,
        };
    }

    /// <summary>테스트용 훅: 크기·줄 수 검사를 마치고 실제로 파일을 읽기 직전에 호출된다(검사 뒤 파일이 커지는 TOCTOU 재현용).</summary>
    internal static Action<string>? AfterSizeCheckHookForTest;

    private static FileDiffDocument BinaryOrSizeSummary(string leftPath, string rightPath, bool binary, long lSize, long rSize, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ContentCompareResult r = CompareService.CompareContent(leftPath, rightPath, ct);
        string kind = binary ? "바이너리 파일" : $"파일이 너무 큽니다({FileItem.FormatSizeHuman(Math.Max(lSize, rSize))}, 텍스트 비교 한도 20MB)";
        string msg = r.Equal ? $"{kind}: 같음" : $"{kind}: 다름 — 처음 다른 위치 0x{r.FirstDifferenceOffset:X} ({r.FirstDifferenceOffset:N0}바이트)";
        return new FileDiffDocument
        {
            LeftPath = PathUtil.FromIo(leftPath),
            RightPath = PathUtil.FromIo(rightPath),
            IsBinary = true,
            BinaryEqual = r.Equal,
            FirstDifferenceOffset = r.FirstDifferenceOffset,
            Message = msg,
        };
    }

    private static FileDiffDocument TooManyLines(string leftPath, string rightPath, int? lLines, int? rLines, string lEnc, string rEnc)
    {
        static string Count(int? n) => n == null ? "한도 이하" : n > MaxTextLines ? $"{MaxTextLines + 1:N0}줄 이상" : $"{n.Value:N0}줄";
        return new FileDiffDocument
        {
            LeftPath = PathUtil.FromIo(leftPath),
            RightPath = PathUtil.FromIo(rightPath),
            LeftEncoding = lEnc,
            RightEncoding = rEnc,
            TooManyLines = true,
            Message = $"줄이 너무 많아 텍스트 비교를 하지 않았습니다(왼쪽 {Count(lLines)}, 오른쪽 {Count(rLines)}, 텍스트 비교 한도 {MaxTextLines:N0}줄): 전체 diff를 계산하지 않았습니다.",
        };
    }

    /// <summary>
    /// 파일을 64KB 버퍼로 조금씩 읽으며 <see cref="TextDiff.SplitLines"/>와 같은 줄바꿈 규칙으로 줄 수를 센다.
    /// <paramref name="limit"/>을 넘는 순간 읽기를 멈추고 limit + 1을 돌려준다. 전체 byte[]·문자열·줄 배열을 만들지 않는다.
    /// BOM이 있으면 StreamReader가 UTF-16 등으로 자동 전환하고, BOM이 없으면 UTF-8/CP949 모두 ASCII 줄바꿈 바이트가 그대로 개행 문자로 온다.
    /// </summary>
    public static int CountFileLinesUpTo(string path, int limit, CancellationToken ct = default)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 65536, FileOptions.SequentialScan);
        using var reader = new StreamReader(fs, new UTF8Encoding(false), detectEncodingFromByteOrderMarks: true, bufferSize: 65536);
        char[] buf = new char[65536];
        int lines = 0;
        bool prevCr = false;
        bool any = false;
        bool lastWasNewline = false;
        int n;
        while ((n = reader.Read(buf, 0, buf.Length)) > 0)
        {
            ct.ThrowIfCancellationRequested();
            any = true;
            for (int i = 0; i < n; i++)
            {
                char c = buf[i];
                if (c == '\n')
                {
                    if (!prevCr)
                    {
                        lines++;
                        if (lines > limit) return limit + 1;
                    }
                    prevCr = false;
                    lastWasNewline = true;
                }
                else if (c == '\r')
                {
                    lines++;
                    if (lines > limit) return limit + 1;
                    prevCr = true;
                    lastWasNewline = true;
                }
                else
                {
                    prevCr = false;
                    lastWasNewline = false;
                }
            }
        }
        if (any && !lastWasNewline)
        {
            lines++;
            if (lines > limit) return limit + 1;
        }
        return lines;
    }

    /// <summary>테스트용 훅: <see cref="ReadAllShared"/>가 파일을 열기 전에 호출된다(어느 파일을 버퍼링했는지 확인용).</summary>
    internal static Action<string>? ReadAllSharedHookForTest;

    /// <summary>
    /// 다른 프로그램이 쓰는 중인 파일(로그 등)도 읽을 수 있게 공유 모드로 읽는다.
    /// 단일 스트림에서 <paramref name="maxBytes"/> + 1바이트까지만 읽고, 넘으면 즉시 멈추고 null을 돌려준다(더 읽지 않음).
    /// </summary>
    internal static byte[]? ReadAllShared(string path, long maxBytes, out long totalRead, CancellationToken ct = default)
    {
        if (maxBytes < 0) throw new ArgumentOutOfRangeException(nameof(maxBytes));
        ReadAllSharedHookForTest?.Invoke(path);
        totalRead = 0;
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 65536, FileOptions.SequentialScan);
        long initial = 0;
        try { if (fs.CanSeek) initial = fs.Length; } catch (Exception) { }
        int capacity = (int)Math.Min(initial, Math.Min(maxBytes, int.MaxValue));
        using var ms = new MemoryStream(capacity);
        byte[] buf = new byte[65536];
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            long remaining = maxBytes - totalRead + 1;
            int want = (int)Math.Min(buf.Length, remaining);
            if (want <= 0) return null;
            int n = fs.Read(buf, 0, want);
            if (n == 0) break;
            totalRead += n;
            if (totalRead > maxBytes) return null;
            ms.Write(buf, 0, n);
        }
        return ms.ToArray();
    }

    private static byte[] ReadHead(string path, int size, out int length)
    {
        byte[] buf = new byte[size];
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        length = 0;
        int n;
        while (length < size && (n = fs.Read(buf, length, size - length)) > 0) length += n;
        return buf;
    }
}
