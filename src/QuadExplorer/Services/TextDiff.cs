using System;
using System.Collections.Generic;
using System.Threading;

namespace QuadExplorer.Services;

public enum EditKind
{
    Equal,
    Delete,
    Insert,
}

/// <summary>편집 스크립트 한 줄. Delete는 AIndex만, Insert는 BIndex만 의미가 있다.</summary>
public readonly record struct Edit(EditKind Kind, int AIndex, int BIndex);

public enum DiffLineKind
{
    Same,
    Changed,
    LeftOnly,
    RightOnly,
}

/// <summary>나란히 보기 한 행.</summary>
public sealed class DiffLine
{
    public DiffLine(DiffLineKind kind, int? leftNo, string? leftText, int? rightNo, string? rightText)
    {
        Kind = kind;
        LeftNo = leftNo;
        LeftText = leftText;
        RightNo = rightNo;
        RightText = rightText;
    }

    public DiffLineKind Kind { get; }
    public int? LeftNo { get; }
    public string? LeftText { get; }
    public int? RightNo { get; }
    public string? RightText { get; }

    /// <summary>줄 안 변경 구간(Changed일 때): 공통 앞/뒤 부분을 뺀 가운데 영역.</summary>
    public int LeftChangeStart { get; init; }
    public int LeftChangeLength { get; init; }
    public int RightChangeStart { get; init; }
    public int RightChangeLength { get; init; }
}

/// <summary>
/// Myers O(ND) 차이 알고리즘(선형 공간, 가운데 스네이크 분할). 줄을 정수 ID로 바꿔 비교한다.
/// </summary>
public static class TextDiff
{
    public static List<Edit> DiffLines(IReadOnlyList<string> a, IReadOnlyList<string> b, CancellationToken ct = default)
    {
        var ids = new Dictionary<string, int>(StringComparer.Ordinal);
        int[] ai = Intern(a, ids);
        int[] bi = Intern(b, ids);
        return Diff(ai, bi, ct);
    }

    private static int[] Intern(IReadOnlyList<string> lines, Dictionary<string, int> ids)
    {
        var result = new int[lines.Count];
        for (int i = 0; i < lines.Count; i++)
        {
            if (!ids.TryGetValue(lines[i], out int id))
            {
                id = ids.Count;
                ids.Add(lines[i], id);
            }
            result[i] = id;
        }
        return result;
    }

    public static List<Edit> Diff(int[] a, int[] b, CancellationToken ct = default)
    {
        var edits = new List<Edit>(Math.Max(a.Length, b.Length));
        var worker = new Worker(a, b, edits, ct);
        worker.Run(0, a.Length, 0, b.Length);
        return edits;
    }

    private sealed class Worker
    {
        private readonly int[] _a;
        private readonly int[] _b;
        private readonly List<Edit> _out;
        private readonly CancellationToken _ct;
        private int[] _vf = Array.Empty<int>();
        private int[] _vb = Array.Empty<int>();

        public Worker(int[] a, int[] b, List<Edit> output, CancellationToken ct)
        {
            _a = a;
            _b = b;
            _out = output;
            _ct = ct;
        }

        public void Run(int aLo, int aHi, int bLo, int bHi)
        {
            _ct.ThrowIfCancellationRequested();
            // 공통 앞부분
            while (aLo < aHi && bLo < bHi && _a[aLo] == _b[bLo])
            {
                _out.Add(new Edit(EditKind.Equal, aLo, bLo));
                aLo++;
                bLo++;
            }
            // 공통 뒷부분(나중에 출력)
            int suffix = 0;
            while (aLo < aHi - suffix && bLo < bHi - suffix && _a[aHi - 1 - suffix] == _b[bHi - 1 - suffix]) suffix++;
            int aEnd = aHi - suffix, bEnd = bHi - suffix;

            if (aLo == aEnd)
            {
                for (int j = bLo; j < bEnd; j++) _out.Add(new Edit(EditKind.Insert, aLo, j));
            }
            else if (bLo == bEnd)
            {
                for (int i = aLo; i < aEnd; i++) _out.Add(new Edit(EditKind.Delete, i, bLo));
            }
            else
            {
                var (x0, y0, x1, y1) = MiddleSnake(aLo, aEnd, bLo, bEnd);
                Run(aLo, x0, bLo, y0);
                for (int i = x0, j = y0; i < x1; i++, j++) _out.Add(new Edit(EditKind.Equal, i, j));
                Run(x1, aEnd, y1, bEnd);
            }

            for (int k = 0; k < suffix; k++) _out.Add(new Edit(EditKind.Equal, aEnd + k, bEnd + k));
        }

        /// <summary>가운데 스네이크(절대 좌표 시작/끝)를 찾는다. 두 구간 모두 비어 있지 않고 앞/뒤 공통부분이 제거된 상태여야 한다.</summary>
        private (int x0, int y0, int x1, int y1) MiddleSnake(int aLo, int aHi, int bLo, int bHi)
        {
            int n = aHi - aLo, m = bHi - bLo;
            int delta = n - m;
            bool odd = (delta & 1) != 0;
            int max = (n + m + 1) / 2;
            int size = 2 * max + 3;
            int off = max + 1;
            if (_vf.Length < size)
            {
                _vf = new int[size];
                _vb = new int[size];
            }
            Array.Clear(_vf, 0, size);
            Array.Clear(_vb, 0, size);
            _vf[off + 1] = 0;
            _vb[off + 1] = 0;

            for (int d = 0; d <= max; d++)
            {
                if ((d & 63) == 0) _ct.ThrowIfCancellationRequested();
                // 정방향
                for (int k = -d; k <= d; k += 2)
                {
                    int x = (k == -d || (k != d && _vf[off + k - 1] < _vf[off + k + 1])) ? _vf[off + k + 1] : _vf[off + k - 1] + 1;
                    int y = x - k;
                    int sx = x, sy = y;
                    while (x < n && y < m && _a[aLo + x] == _b[bLo + y])
                    {
                        x++;
                        y++;
                    }
                    _vf[off + k] = x;
                    if (odd)
                    {
                        int kr = delta - k;
                        if (kr >= -(d - 1) && kr <= d - 1 && x + _vb[off + kr] >= n)
                            return (aLo + sx, bLo + sy, aLo + x, bLo + y);
                    }
                }
                // 역방향(뒤집은 수열에서의 좌표)
                for (int k = -d; k <= d; k += 2)
                {
                    int x = (k == -d || (k != d && _vb[off + k - 1] < _vb[off + k + 1])) ? _vb[off + k + 1] : _vb[off + k - 1] + 1;
                    int y = x - k;
                    int sx = x, sy = y;
                    while (x < n && y < m && _a[aHi - 1 - x] == _b[bHi - 1 - y])
                    {
                        x++;
                        y++;
                    }
                    _vb[off + k] = x;
                    if (!odd)
                    {
                        int kf = delta - k;
                        if (kf >= -d && kf <= d && x + _vf[off + kf] >= n)
                            return (aLo + n - x, bLo + m - y, aLo + n - sx, bLo + m - sy);
                    }
                }
            }
            // 도달하지 않음(이론상). 안전하게 전체 삭제+삽입으로 처리.
            return (aLo, bLo, aLo, bLo);
        }
    }

    /// <summary>편집 스크립트를 나란히 보기 행으로 만든다(연속 삭제/삽입은 짝지어 '변경' 행).</summary>
    public static List<DiffLine> BuildSideBySide(IReadOnlyList<string> a, IReadOnlyList<string> b, List<Edit> edits)
    {
        var rows = new List<DiffLine>(edits.Count);
        var dels = new List<int>();
        var ins = new List<int>();

        void Flush()
        {
            int pairs = Math.Min(dels.Count, ins.Count);
            for (int i = 0; i < pairs; i++)
            {
                string l = a[dels[i]], r = b[ins[i]];
                var (ls, ll, rs, rl) = IntralineRange(l, r);
                rows.Add(new DiffLine(DiffLineKind.Changed, dels[i] + 1, l, ins[i] + 1, r)
                {
                    LeftChangeStart = ls,
                    LeftChangeLength = ll,
                    RightChangeStart = rs,
                    RightChangeLength = rl,
                });
            }
            for (int i = pairs; i < dels.Count; i++) rows.Add(new DiffLine(DiffLineKind.LeftOnly, dels[i] + 1, a[dels[i]], null, null));
            for (int i = pairs; i < ins.Count; i++) rows.Add(new DiffLine(DiffLineKind.RightOnly, null, null, ins[i] + 1, b[ins[i]]));
            dels.Clear();
            ins.Clear();
        }

        foreach (Edit e in edits)
        {
            switch (e.Kind)
            {
                case EditKind.Delete:
                    dels.Add(e.AIndex);
                    break;
                case EditKind.Insert:
                    ins.Add(e.BIndex);
                    break;
                default:
                    Flush();
                    rows.Add(new DiffLine(DiffLineKind.Same, e.AIndex + 1, a[e.AIndex], e.BIndex + 1, b[e.BIndex]));
                    break;
            }
        }
        Flush();
        return rows;
    }

    /// <summary>두 줄의 공통 앞/뒤를 제외한 변경 구간.</summary>
    public static (int leftStart, int leftLength, int rightStart, int rightLength) IntralineRange(string l, string r)
    {
        int p = 0;
        int max = Math.Min(l.Length, r.Length);
        while (p < max && l[p] == r[p]) p++;
        int s = 0;
        while (s < max - p && l[l.Length - 1 - s] == r[r.Length - 1 - s]) s++;
        return (p, l.Length - p - s, p, r.Length - p - s);
    }

    /// <summary>
    /// <see cref="SplitLines"/>와 같은 줄바꿈 규칙으로 나누되, 줄 수가 <paramref name="maxLines"/>를 넘는 순간 즉시 중단하고 null을 돌려준다.
    /// 한도를 넘는 파일에서는 줄 배열을 끝까지 채우지 않으므로 줄 문자열의 대량 할당이 일어나지 않는다.
    /// 한도 이하이면 줄 배열과 실제 줄 수를 돌려준다.
    /// </summary>
    public static string[]? SplitLinesUpTo(string text, int maxLines, out int lineCount)
    {
        var lines = new List<string>(Math.Min(Math.Max(maxLines, 0), 4096));
        int start = 0;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c == '\r' || c == '\n')
            {
                if (lines.Count >= maxLines)
                {
                    lineCount = maxLines + 1;
                    return null;
                }
                lines.Add(text.Substring(start, i - start));
                if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
                start = i + 1;
            }
        }
        if (start < text.Length)
        {
            if (lines.Count >= maxLines)
            {
                lineCount = maxLines + 1;
                return null;
            }
            lines.Add(text.Substring(start));
        }
        lineCount = lines.Count;
        return lines.ToArray();
    }

    public static string[] SplitLines(string text)
    {
        var lines = new List<string>();
        int start = 0;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c == '\r' || c == '\n')
            {
                lines.Add(text.Substring(start, i - start));
                if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
                start = i + 1;
            }
        }
        if (start < text.Length) lines.Add(text.Substring(start));
        return lines.ToArray();
    }
}
