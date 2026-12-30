using System;
using System.Collections.Generic;
using System.IO;
using Microsoft.Data.Sqlite;

namespace QuadExplorer.Services;

/// <summary>색인 DB의 한 행(디렉터리 비교용 축약형).</summary>
public readonly record struct DbChild(long Id, string Name, bool IsDir, long? Size, long? Mtime);

/// <summary>
/// SQLite 색인 데이터베이스. WAL 모드로 색인(쓰기 연결 1개)과 검색(읽기 연결)을 분리해 서로 오래 기다리지 않는다.
/// 쓰기 연결은 색인 스레드 하나에서만 사용한다.
/// </summary>
public sealed class DatabaseService : IDisposable
{
    public const int SchemaVersion = 1;

    private SqliteConnection? _writer;
    private bool _initialized;
    private static bool s_providerInitialized;
    private static readonly object s_initLock = new();

    public DatabaseService(string? dbPath = null)
    {
        DbPath = dbPath ?? Path.Combine(SettingsService.AppDataDirectory, "index.db");
    }

    public string DbPath { get; }

    /// <summary>FTS5 trigram 토크나이저 사용 가능 여부(Initialize 후 결정).</summary>
    public bool FtsAvailable { get; private set; }

    public string ConnectionString => new SqliteConnectionStringBuilder
    {
        DataSource = DbPath,
        Mode = SqliteOpenMode.ReadWriteCreate,
        Cache = SqliteCacheMode.Private,
        Pooling = true,
        DefaultTimeout = 30,
    }.ToString();

    private static void EnsureProvider()
    {
        lock (s_initLock)
        {
            if (s_providerInitialized) return;
            SQLitePCL.Batteries_V2.Init();
            s_providerInitialized = true;
        }
    }

    /// <summary>
    /// DB를 열고 스키마를 만든다. 손상되었거나 스키마 버전이 다르면 파일을 보관하고 새로 만든다.
    /// 반환값: 새로 만들었으면 true.
    /// </summary>
    public bool Initialize()
    {
        EnsureProvider();
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(DbPath))!);
        bool recreated = false;
        for (int attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                _writer?.Dispose();
                _writer = OpenConnection();
                int version = ReadSchemaVersion(_writer);
                if (version != 0 && version != SchemaVersion)
                {
                    throw new SqliteException("schema version mismatch", 11);
                }
                CreateSchema(_writer);
                _initialized = true;
                return recreated;
            }
            catch (SqliteException ex) when (attempt == 0 && IsCorruption(ex))
            {
                QuarantineDatabase();
                recreated = true;
            }
        }
        throw new InvalidOperationException("색인 데이터베이스를 초기화할 수 없습니다.");
    }

    public static bool IsCorruption(SqliteException ex) =>
        ex.SqliteErrorCode == 11 /* SQLITE_CORRUPT */ || ex.SqliteErrorCode == 26 /* SQLITE_NOTADB */;

    /// <summary>손상된 DB 파일을 옆으로 옮기고 새 DB를 쓸 수 있게 한다.</summary>
    public void QuarantineDatabase()
    {
        _writer?.Dispose();
        _writer = null;
        _initialized = false;
        SqliteConnection.ClearAllPools();
        string stamp = DateTime.Now.ToString("yyyyMMddHHmmss");
        foreach (string suffix in new[] { "", "-wal", "-shm" })
        {
            string f = DbPath + suffix;
            try
            {
                if (File.Exists(f))
                {
                    if (suffix.Length == 0) File.Move(f, DbPath + ".corrupt-" + stamp, true);
                    else File.Delete(f);
                }
            }
            catch (Exception)
            {
                try { File.Delete(f); } catch (Exception) { }
            }
        }
    }

    /// <summary>새 연결을 연다(검색 등 읽기용으로도 사용). 호출자가 Dispose 한다.</summary>
    public SqliteConnection OpenConnection()
    {
        EnsureProvider();
        var conn = new SqliteConnection(ConnectionString);
        try
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL; PRAGMA temp_store=MEMORY; PRAGMA busy_timeout=5000; PRAGMA cache_size=-8000; PRAGMA foreign_keys=OFF;";
            cmd.ExecuteNonQuery();
            return conn;
        }
        catch
        {
            // 실패한 연결을 닫지 않으면 Windows에서 파일이 잠겨 손상 DB를 격리(이동)할 수 없다.
            conn.Dispose();
            throw;
        }
    }

    public SqliteConnection Writer
    {
        get
        {
            if (!_initialized || _writer == null) throw new InvalidOperationException("데이터베이스가 초기화되지 않았습니다.");
            return _writer;
        }
    }

    private static int ReadSchemaVersion(SqliteConnection conn)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT count(*) FROM sqlite_master WHERE type='table' AND name='meta'";
        if (Convert.ToInt64(cmd.ExecuteScalar()) == 0) return 0;
        cmd.CommandText = "SELECT value FROM meta WHERE key='schema_version'";
        object? v = cmd.ExecuteScalar();
        return v is string s && int.TryParse(s, out int n) ? n : 0;
    }

    private void CreateSchema(SqliteConnection conn)
    {
        using (var tx = conn.BeginTransaction())
        {
            Exec(conn, tx, @"
CREATE TABLE IF NOT EXISTS meta(
    key   TEXT PRIMARY KEY,
    value TEXT
);
CREATE TABLE IF NOT EXISTS entries(
    id         INTEGER PRIMARY KEY,
    parent_id  INTEGER,
    name       TEXT    NOT NULL,
    name_lower TEXT    NOT NULL,
    path       TEXT    NOT NULL,
    path_lower TEXT    NOT NULL,
    is_dir     INTEGER NOT NULL,
    ext        TEXT,
    size       INTEGER,
    mtime      INTEGER
);
CREATE UNIQUE INDEX IF NOT EXISTS ix_entries_path_lower ON entries(path_lower);
CREATE INDEX IF NOT EXISTS ix_entries_parent ON entries(parent_id);
CREATE INDEX IF NOT EXISTS ix_entries_name_lower ON entries(name_lower);
CREATE INDEX IF NOT EXISTS ix_entries_ext ON entries(ext);
CREATE TABLE IF NOT EXISTS scan_queue(
    dir_id INTEGER PRIMARY KEY
);
CREATE TABLE IF NOT EXISTS skipped(
    path   TEXT PRIMARY KEY,
    reason TEXT,
    at     INTEGER
);");
            Exec(conn, tx, "INSERT OR REPLACE INTO meta(key, value) VALUES('schema_version', '" + SchemaVersion + "')");
            tx.Commit();
        }

        FtsAvailable = DetectTrigram(conn);
        if (FtsAvailable)
        {
            bool existed = TableExists(conn, "entries_fts");
            using var tx = conn.BeginTransaction();
            Exec(conn, tx, @"
CREATE VIRTUAL TABLE IF NOT EXISTS entries_fts USING fts5(name_lower, content='entries', content_rowid='id', tokenize='trigram');
CREATE TRIGGER IF NOT EXISTS entries_ai AFTER INSERT ON entries BEGIN
    INSERT INTO entries_fts(rowid, name_lower) VALUES (new.id, new.name_lower);
END;
CREATE TRIGGER IF NOT EXISTS entries_ad AFTER DELETE ON entries BEGIN
    INSERT INTO entries_fts(entries_fts, rowid, name_lower) VALUES ('delete', old.id, old.name_lower);
END;
CREATE TRIGGER IF NOT EXISTS entries_au AFTER UPDATE OF name_lower ON entries BEGIN
    INSERT INTO entries_fts(entries_fts, rowid, name_lower) VALUES ('delete', old.id, old.name_lower);
    INSERT INTO entries_fts(rowid, name_lower) VALUES (new.id, new.name_lower);
END;");
            if (!existed)
            {
                // 기존 데이터가 있으면 FTS 색인을 다시 만든다.
                Exec(conn, tx, "INSERT INTO entries_fts(entries_fts) VALUES('rebuild')");
            }
            tx.Commit();
        }
    }

    private static bool TableExists(SqliteConnection conn, string name)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT count(*) FROM sqlite_master WHERE name=$n";
        cmd.Parameters.AddWithValue("$n", name);
        return Convert.ToInt64(cmd.ExecuteScalar()) > 0;
    }

    /// <summary>현재 SQLite 빌드가 FTS5 trigram을 지원하는지 임시 테이블로 확인한다.</summary>
    public static bool DetectTrigram(SqliteConnection conn)
    {
        try
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "CREATE VIRTUAL TABLE temp.qe_trigram_probe USING fts5(x, tokenize='trigram'); DROP TABLE temp.qe_trigram_probe;";
            cmd.ExecuteNonQuery();
            return true;
        }
        catch (SqliteException)
        {
            return false;
        }
    }

    private static void Exec(SqliteConnection conn, SqliteTransaction? tx, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    // ---------------- meta ----------------

    public string? GetMeta(string key, SqliteTransaction? tx = null)
    {
        using var cmd = Writer.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT value FROM meta WHERE key=$k";
        cmd.Parameters.AddWithValue("$k", key);
        return cmd.ExecuteScalar() as string;
    }

    public void SetMeta(string key, string? value, SqliteTransaction? tx = null)
    {
        using var cmd = Writer.CreateCommand();
        cmd.Transaction = tx;
        if (value == null)
        {
            cmd.CommandText = "DELETE FROM meta WHERE key=$k";
            cmd.Parameters.AddWithValue("$k", key);
        }
        else
        {
            cmd.CommandText = "INSERT INTO meta(key, value) VALUES($k, $v) ON CONFLICT(key) DO UPDATE SET value=excluded.value";
            cmd.Parameters.AddWithValue("$k", key);
            cmd.Parameters.AddWithValue("$v", value);
        }
        cmd.ExecuteNonQuery();
    }

    // ---------------- entries (쓰기 연결, 호출자 트랜잭션 안에서) ----------------

    public SqliteTransaction BeginWrite() => Writer.BeginTransaction(deferred: false);

    private SqliteCommand Cmd(SqliteTransaction? tx, string sql)
    {
        var cmd = Writer.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        return cmd;
    }

    public long? GetIdByPath(string path, SqliteTransaction? tx)
    {
        using var cmd = Cmd(tx, "SELECT id FROM entries WHERE path_lower=$p");
        cmd.Parameters.AddWithValue("$p", PathUtil.ToLowerKey(path));
        object? r = cmd.ExecuteScalar();
        return r == null || r is DBNull ? null : Convert.ToInt64(r);
    }

    public (long id, bool isDir, string path)? GetEntryByPath(string path, SqliteTransaction? tx)
    {
        using var cmd = Cmd(tx, "SELECT id, is_dir, path FROM entries WHERE path_lower=$p");
        cmd.Parameters.AddWithValue("$p", PathUtil.ToLowerKey(path));
        using var r = cmd.ExecuteReader();
        if (!r.Read()) return null;
        return (r.GetInt64(0), r.GetInt64(1) != 0, r.GetString(2));
    }

    public string? GetPathById(long id, SqliteTransaction? tx)
    {
        using var cmd = Cmd(tx, "SELECT path FROM entries WHERE id=$id");
        cmd.Parameters.AddWithValue("$id", id);
        return cmd.ExecuteScalar() as string;
    }

    /// <summary>삽입 또는 갱신(경로 기준 중복 방지). 행 id를 돌려준다.</summary>
    public long Upsert(long? parentId, string name, string path, bool isDir, long? size, long? mtime, SqliteTransaction? tx)
    {
        using var cmd = Cmd(tx, @"INSERT INTO entries(parent_id, name, name_lower, path, path_lower, is_dir, ext, size, mtime)
VALUES($parent, $name, $nameLower, $path, $pathLower, $isDir, $ext, $size, $mtime)
ON CONFLICT(path_lower) DO UPDATE SET parent_id=excluded.parent_id, name=excluded.name, name_lower=excluded.name_lower,
    path=excluded.path, is_dir=excluded.is_dir, ext=excluded.ext, size=excluded.size, mtime=excluded.mtime
RETURNING id");
        BindEntry(cmd, parentId, name, path, isDir, size, mtime);
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    private static void BindEntry(SqliteCommand cmd, long? parentId, string name, string path, bool isDir, long? size, long? mtime)
    {
        cmd.Parameters.AddWithValue("$parent", (object?)parentId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$name", name);
        cmd.Parameters.AddWithValue("$nameLower", name.ToLowerInvariant());
        cmd.Parameters.AddWithValue("$path", path);
        cmd.Parameters.AddWithValue("$pathLower", PathUtil.ToLowerKey(path));
        cmd.Parameters.AddWithValue("$isDir", isDir ? 1 : 0);
        cmd.Parameters.AddWithValue("$ext", isDir ? (object)DBNull.Value : GetExt(name));
        cmd.Parameters.AddWithValue("$size", (object?)size ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$mtime", (object?)mtime ?? DBNull.Value);
    }

    public static string GetExt(string name)
    {
        string e = Path.GetExtension(name);
        return e.Length > 1 ? e.Substring(1).ToLowerInvariant() : string.Empty;
    }

    public void UpdateMetadata(long id, string name, string path, long? size, long? mtime, SqliteTransaction? tx)
    {
        using var cmd = Cmd(tx, "UPDATE entries SET name=$name, name_lower=$nameLower, path=$path, ext=CASE WHEN is_dir=1 THEN NULL ELSE $ext END, size=$size, mtime=$mtime WHERE id=$id");
        cmd.Parameters.AddWithValue("$id", id);
        cmd.Parameters.AddWithValue("$name", name);
        cmd.Parameters.AddWithValue("$nameLower", name.ToLowerInvariant());
        cmd.Parameters.AddWithValue("$path", path);
        cmd.Parameters.AddWithValue("$ext", GetExt(name));
        cmd.Parameters.AddWithValue("$size", (object?)size ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$mtime", (object?)mtime ?? DBNull.Value);
        cmd.ExecuteNonQuery();
    }

    public List<DbChild> GetChildren(long parentId, SqliteTransaction? tx)
    {
        var list = new List<DbChild>();
        using var cmd = Cmd(tx, "SELECT id, name, is_dir, size, mtime FROM entries WHERE parent_id=$p");
        cmd.Parameters.AddWithValue("$p", parentId);
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            list.Add(new DbChild(r.GetInt64(0), r.GetString(1), r.GetInt64(2) != 0,
                r.IsDBNull(3) ? null : r.GetInt64(3), r.IsDBNull(4) ? null : r.GetInt64(4)));
        }
        return list;
    }

    /// <summary>경로와 그 모든 하위 항목을 삭제한다. 삭제된 행 수.</summary>
    public int DeleteSubtree(string path, SqliteTransaction? tx)
    {
        string lower = PathUtil.ToLowerKey(path);
        var (lo, hi) = PathUtil.DescendantRange(lower);
        int n;
        using (var cmd = Cmd(tx, "DELETE FROM entries WHERE path_lower >= $lo AND path_lower < $hi"))
        {
            cmd.Parameters.AddWithValue("$lo", lo);
            cmd.Parameters.AddWithValue("$hi", hi);
            n = cmd.ExecuteNonQuery();
        }
        using (var cmd = Cmd(tx, "DELETE FROM entries WHERE path_lower = $p"))
        {
            cmd.Parameters.AddWithValue("$p", lower);
            n += cmd.ExecuteNonQuery();
        }
        return n;
    }

    /// <summary>
    /// 항목 이름 변경/이동: 루트 행을 갱신하고 모든 하위 항목의 경로 접두사를 새 경로로 바꾼다.
    /// id와 parent_id 관계는 유지되므로 하위 항목은 그대로 연결된다.
    /// </summary>
    public void MoveSubtree(long id, string oldPath, string newPath, long? newParentId, SqliteTransaction? tx)
    {
        string newName = PathUtil.GetDisplayName(newPath);
        using (var cmd = Cmd(tx, "UPDATE entries SET parent_id=$parent, name=$name, name_lower=$nameLower, path=$path, path_lower=$pathLower, ext=CASE WHEN is_dir=1 THEN NULL ELSE $ext END WHERE id=$id"))
        {
            cmd.Parameters.AddWithValue("$id", id);
            cmd.Parameters.AddWithValue("$parent", (object?)newParentId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$name", newName);
            cmd.Parameters.AddWithValue("$nameLower", newName.ToLowerInvariant());
            cmd.Parameters.AddWithValue("$path", newPath);
            cmd.Parameters.AddWithValue("$pathLower", PathUtil.ToLowerKey(newPath));
            cmd.Parameters.AddWithValue("$ext", GetExt(newName));
            cmd.ExecuteNonQuery();
        }
        string oldLower = PathUtil.ToLowerKey(oldPath);
        var (lo, hi) = PathUtil.DescendantRange(oldLower);
        // length()는 SQLite 문자 수 기준이므로 .NET 문자열 길이(UTF-16) 차이 문제를 피한다.
        using (var cmd = Cmd(tx, @"UPDATE entries SET
    path = $newPath || substr(path, length($oldPath) + 1),
    path_lower = $newLower || substr(path_lower, length($oldLower) + 1)
WHERE path_lower >= $lo AND path_lower < $hi"))
        {
            cmd.Parameters.AddWithValue("$newPath", newPath);
            cmd.Parameters.AddWithValue("$oldPath", oldPath);
            cmd.Parameters.AddWithValue("$newLower", PathUtil.ToLowerKey(newPath));
            cmd.Parameters.AddWithValue("$oldLower", oldLower);
            cmd.Parameters.AddWithValue("$lo", lo);
            cmd.Parameters.AddWithValue("$hi", hi);
            cmd.ExecuteNonQuery();
        }
    }

    /// <summary>색인 전체를 지운다: DB 파일을 삭제하고 빈 스키마로 다시 만든다(FTS 정합성 유지 목적).</summary>
    public void ResetDatabase()
    {
        _writer?.Dispose();
        _writer = null;
        _initialized = false;
        SqliteConnection.ClearAllPools();
        foreach (string suffix in new[] { "", "-wal", "-shm" })
        {
            try { File.Delete(DbPath + suffix); } catch (Exception) { }
        }
        Initialize();
    }

    // ---------------- 스캔 큐(재개 가능 색인) ----------------

    public void Enqueue(long dirId, SqliteTransaction? tx)
    {
        using var cmd = Cmd(tx, "INSERT OR IGNORE INTO scan_queue(dir_id) VALUES($id)");
        cmd.Parameters.AddWithValue("$id", dirId);
        cmd.ExecuteNonQuery();
    }

    public long? PeekQueue(SqliteTransaction? tx)
    {
        using var cmd = Cmd(tx, "SELECT dir_id FROM scan_queue ORDER BY dir_id DESC LIMIT 1");
        object? r = cmd.ExecuteScalar();
        return r == null || r is DBNull ? null : Convert.ToInt64(r);
    }

    public void Dequeue(long dirId, SqliteTransaction? tx)
    {
        using var cmd = Cmd(tx, "DELETE FROM scan_queue WHERE dir_id=$id");
        cmd.Parameters.AddWithValue("$id", dirId);
        cmd.ExecuteNonQuery();
    }

    public long QueueCount(SqliteTransaction? tx)
    {
        using var cmd = Cmd(tx, "SELECT count(*) FROM scan_queue");
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    public void ClearQueue(SqliteTransaction? tx)
    {
        using var cmd = Cmd(tx, "DELETE FROM scan_queue");
        cmd.ExecuteNonQuery();
    }

    public void RecordSkipped(string path, string reason, SqliteTransaction? tx)
    {
        using var cmd = Cmd(tx, "INSERT OR REPLACE INTO skipped(path, reason, at) VALUES($p, $r, $t)");
        cmd.Parameters.AddWithValue("$p", path);
        cmd.Parameters.AddWithValue("$r", reason);
        cmd.Parameters.AddWithValue("$t", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        cmd.ExecuteNonQuery();
    }

    public void ClearSkipped(SqliteTransaction? tx)
    {
        using var cmd = Cmd(tx, "DELETE FROM skipped");
        cmd.ExecuteNonQuery();
    }

    public bool IsInitialized => _initialized;

    /// <summary>건너뛴 폴더 수(UI 스레드에서 호출 가능: 별도 읽기 연결 사용).</summary>
    public long CountSkipped()
    {
        using SqliteConnection conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT count(*) FROM skipped";
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    /// <summary>색인 항목 수(어느 스레드에서든 호출 가능: 별도 읽기 연결, 커밋된 내용 기준).</summary>
    public long CountEntries()
    {
        using SqliteConnection conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT count(*) FROM entries";
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    /// <summary>WAL 파일을 본 DB에 반영(종료 시·대량 색인 후).</summary>
    public void Checkpoint()
    {
        try
        {
            using var cmd = Cmd(null, "PRAGMA wal_checkpoint(TRUNCATE)");
            cmd.ExecuteNonQuery();
        }
        catch (SqliteException)
        {
            // 읽기 중인 연결이 있으면 나중에 다시 시도된다.
        }
    }

    public void Dispose()
    {
        try
        {
            if (_writer != null)
            {
                Checkpoint();
                _writer.Dispose();
            }
        }
        catch (Exception)
        {
        }
        _writer = null;
        _initialized = false;
    }
}
