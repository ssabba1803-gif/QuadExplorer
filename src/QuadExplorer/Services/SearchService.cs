using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using QuadExplorer.Models;

namespace QuadExplorer.Services;

public sealed record SearchResult(long Id, string Name, string Path, bool IsDirectory, long? Size, DateTime? Modified);

public enum SearchStrategy
{
    /// <summary>1~2자: 이름 앞부분 일치(인덱스 범위 검색).</summary>
    Prefix,
    /// <summary>3자 이상: FTS5 trigram 중간 문자열 일치.</summary>
    Trigram,
    /// <summary>FTS5 trigram이 없을 때: LIKE 검색(후보 수 제한).</summary>
    LikeFallback,
}

public sealed class SearchPage
{
    public SearchPage(IReadOnlyList<SearchResult> items, bool hasMore)
    {
        Items = items;
        HasMore = hasMore;
    }

    public IReadOnlyList<SearchResult> Items { get; }
    public bool HasMore { get; }
}

/// <summary>
/// D드라이브 색인 검색. 각 검색은 자체 읽기 연결을 사용하며 취소 시 sqlite3_interrupt로 쿼리를 중단한다.
/// </summary>
public sealed class SearchService
{
    /// <summary>정렬 대상 후보 상한. 이 이상이면 처음 찾은 후보 안에서만 정렬된다.</summary>
    public const int MaxCandidates = 50000;
    public const int CountCap = 50000;

    private readonly DatabaseService _db;

    public SearchService(DatabaseService db)
    {
        _db = db;
    }

    /// <summary>
    /// 검색어 정규화: 제어 문자(U+0000~U+001F, U+007F)는 파일 이름에 올 수 없으므로 지운다.
    /// 특히 NUL이 들어가면 SQLite가 FTS 구문을 중간에서 잘라 "unterminated string" 오류가 났다(퍼즈 테스트로 발견).
    /// </summary>
    public static string NormalizeQuery(string? query)
    {
        string q = query ?? string.Empty;
        bool hasControl = false;
        foreach (char c in q)
        {
            if (c < 32 || c == 127) { hasControl = true; break; }
        }
        if (hasControl) q = new string(q.Where(c => c >= 32 && c != 127).ToArray());
        return q.Trim().ToLowerInvariant();
    }

    public static int TextLength(string s) => new StringInfo(s).LengthInTextElements;

    public SearchStrategy ChooseStrategy(string normalized)
    {
        if (TextLength(normalized) <= 2) return SearchStrategy.Prefix;
        return _db.FtsAvailable ? SearchStrategy.Trigram : SearchStrategy.LikeFallback;
    }

    /// <summary>접두사 범위 검색의 상한값: 마지막 문자에 +1.</summary>
    public static string PrefixUpperBound(string prefix)
    {
        char last = prefix[^1];
        if (last == char.MaxValue) return prefix + "\uffff";
        return prefix.Substring(0, prefix.Length - 1) + (char)(last + 1);
    }

    private static string EscapeLike(string s)
    {
        var sb = new StringBuilder(s.Length + 4);
        foreach (char c in s)
        {
            if (c == '%' || c == '_' || c == '\\') sb.Append('\\');
            sb.Append(c);
        }
        return sb.ToString();
    }

    private static string FtsPhrase(string s) => "\"" + s.Replace("\"", "\"\"") + "\"";

    private static string OrderBy(SortField field, bool desc)
    {
        string dir = desc ? "DESC" : "ASC";
        return field switch
        {
            SortField.Path => $"path_lower {dir}",
            SortField.Size => $"is_dir DESC, size {dir}, name_lower ASC",
            SortField.Modified => $"mtime {dir}, name_lower ASC",
            SortField.Type => $"is_dir DESC, ext {dir}, name_lower ASC",
            _ => $"is_dir DESC, name_lower {dir}, path_lower ASC",
        };
    }

    /// <summary>후보 집합 SQL(WHERE 조건 + 후보 상한).</summary>
    private string CandidateSql(SearchStrategy strategy)
    {
        const string cols = "e.id, e.name, e.name_lower, e.path, e.path_lower, e.is_dir, e.ext, e.size, e.mtime";
        return strategy switch
        {
            SearchStrategy.Prefix =>
                $"SELECT {cols} FROM entries e WHERE e.name_lower >= $lo AND e.name_lower < $hi AND e.parent_id IS NOT NULL ORDER BY e.name_lower LIMIT {MaxCandidates}",
            SearchStrategy.Trigram =>
                $"SELECT {cols} FROM entries_fts f JOIN entries e ON e.id = f.rowid WHERE entries_fts MATCH $match AND e.parent_id IS NOT NULL LIMIT {MaxCandidates}",
            _ =>
                $"SELECT {cols} FROM entries e WHERE e.name_lower LIKE $like ESCAPE '\\' AND e.parent_id IS NOT NULL LIMIT {MaxCandidates}",
        };
    }

    private static void Bind(SqliteCommand cmd, SearchStrategy strategy, string q)
    {
        switch (strategy)
        {
            case SearchStrategy.Prefix:
                cmd.Parameters.AddWithValue("$lo", q);
                cmd.Parameters.AddWithValue("$hi", PrefixUpperBound(q));
                break;
            case SearchStrategy.Trigram:
                cmd.Parameters.AddWithValue("$match", FtsPhrase(q));
                break;
            default:
                cmd.Parameters.AddWithValue("$like", "%" + EscapeLike(q) + "%");
                break;
        }
    }

    /// <summary>한 페이지를 가져온다(offset부터 pageSize개). 취소되면 OperationCanceledException.</summary>
    public Task<SearchPage> SearchPageAsync(string query, SortField sort, bool descending, int offset, int pageSize, CancellationToken ct)
    {
        return Task.Run(() => SearchPage(query, sort, descending, offset, pageSize, ct), ct);
    }

    public SearchPage SearchPage(string query, SortField sort, bool descending, int offset, int pageSize, CancellationToken ct)
    {
        string q = NormalizeQuery(query);
        if (q.Length == 0) return new SearchPage(Array.Empty<SearchResult>(), false);
        SearchStrategy strategy = ChooseStrategy(q);
        var list = new List<SearchResult>(Math.Min(pageSize, 1024));
        bool hasMore = false;
        RunQuery(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = $"SELECT id, name, path, is_dir, size, mtime FROM ({CandidateSql(strategy)}) ORDER BY {OrderBy(sort, descending)} LIMIT $limit OFFSET $offset";
            Bind(cmd, strategy, q);
            cmd.Parameters.AddWithValue("$limit", pageSize + 1);
            cmd.Parameters.AddWithValue("$offset", offset);
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                ct.ThrowIfCancellationRequested();
                if (list.Count == pageSize)
                {
                    hasMore = true;
                    break;
                }
                list.Add(ReadResult(r));
            }
        }, ct);
        return new SearchPage(list, hasMore);
    }

    /// <summary>
    /// 한 번의 쿼리로 최대 maxResults개를 읽으며 batchSize개마다 onBatch로 넘긴다(점진 표시용).
    /// onBatch는 백그라운드 스레드에서 호출된다. 반환값: 더 많은 결과가 남아 있는지.
    /// </summary>
    public Task<bool> SearchStreamAsync(string query, SortField sort, bool descending, int maxResults, int batchSize,
        Action<IReadOnlyList<SearchResult>> onBatch, CancellationToken ct)
    {
        return Task.Run(() => SearchStream(query, sort, descending, maxResults, batchSize, onBatch, ct), ct);
    }

    public bool SearchStream(string query, SortField sort, bool descending, int maxResults, int batchSize,
        Action<IReadOnlyList<SearchResult>> onBatch, CancellationToken ct)
    {
        string q = NormalizeQuery(query);
        if (q.Length == 0) return false;
        SearchStrategy strategy = ChooseStrategy(q);
        bool hasMore = false;
        RunQuery(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = $"SELECT id, name, path, is_dir, size, mtime FROM ({CandidateSql(strategy)}) ORDER BY {OrderBy(sort, descending)} LIMIT $limit";
            Bind(cmd, strategy, q);
            cmd.Parameters.AddWithValue("$limit", maxResults + 1);
            using var r = cmd.ExecuteReader();
            var batch = new List<SearchResult>(batchSize);
            int n = 0;
            while (r.Read())
            {
                ct.ThrowIfCancellationRequested();
                if (n == maxResults)
                {
                    hasMore = true;
                    break;
                }
                batch.Add(ReadResult(r));
                n++;
                if (batch.Count >= batchSize)
                {
                    onBatch(batch);
                    batch = new List<SearchResult>(batchSize);
                }
            }
            if (batch.Count > 0) onBatch(batch);
        }, ct);
        return hasMore;
    }

    private static SearchResult ReadResult(SqliteDataReader r) => new(
        r.GetInt64(0),
        r.GetString(1),
        r.GetString(2),
        r.GetInt64(3) != 0,
        r.IsDBNull(4) ? null : r.GetInt64(4),
        r.IsDBNull(5) ? null : DateTime.FromFileTimeUtc(r.GetInt64(5)).ToLocalTime());

    /// <summary>일치 개수(CountCap에서 멈춤). 반환값이 CountCap이면 "이상"으로 표시한다.</summary>
    public Task<int> CountAsync(string query, CancellationToken ct) => Task.Run(() => Count(query, ct), ct);

    public int Count(string query, CancellationToken ct)
    {
        string q = NormalizeQuery(query);
        if (q.Length == 0) return 0;
        SearchStrategy strategy = ChooseStrategy(q);
        int count = 0;
        RunQuery(conn =>
        {
            using var cmd = conn.CreateCommand();
            string candidates = CandidateSql(strategy).Replace($"LIMIT {MaxCandidates}", $"LIMIT {CountCap}");
            cmd.CommandText = $"SELECT count(*) FROM ({candidates})";
            Bind(cmd, strategy, q);
            count = Convert.ToInt32(cmd.ExecuteScalar());
        }, ct);
        return count;
    }

    private void RunQuery(Action<SqliteConnection> body, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using SqliteConnection conn = _db.OpenConnection();
        using CancellationTokenRegistration reg = ct.Register(() =>
        {
            try
            {
                SQLitePCL.raw.sqlite3_interrupt(conn.Handle);
            }
            catch (Exception)
            {
            }
        });
        try
        {
            body(conn);
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode == 9 /* SQLITE_INTERRUPT */ || ct.IsCancellationRequested)
        {
            throw new OperationCanceledException(ct);
        }
    }
}
