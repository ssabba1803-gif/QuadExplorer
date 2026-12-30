using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using Microsoft.Data.Sqlite;
using QuadExplorer.Models;
using QuadExplorer.Services.Interop;

namespace QuadExplorer.Services;

public sealed class IndexingOptions
{
    public string Root { get; set; } = @"D:\";
    /// <summary>색인하지 않을 경로(예: 앱 데이터 폴더가 D:에 있을 때 DB 파일 변경이 다시 색인되는 것 방지).</summary>
    public List<string> ExcludedPaths { get; set; } = new();
    public int BatchEntries { get; set; } = 2000;
    public TimeSpan BatchTime { get; set; } = TimeSpan.FromMilliseconds(400);
    /// <summary>배치 사이 쉬는 시간(CPU·디스크 부하 제한).</summary>
    public int ThrottleMs { get; set; } = 15;
    public TimeSpan UsnPollInterval { get; set; } = TimeSpan.FromSeconds(5);
    public TimeSpan DrivePollInterval { get; set; } = TimeSpan.FromSeconds(30);
    public TimeSpan WatcherBatchDelay { get; set; } = TimeSpan.FromSeconds(1);
    /// <summary>파일 감시(대체) 모드에서의 주기적 정합성 검증 간격.</summary>
    public TimeSpan VerifyInterval { get; set; } = TimeSpan.FromHours(6);
    /// <summary>대체 모드에서 앱 시작 후 첫 검증까지 대기(시작을 가볍게).</summary>
    public TimeSpan StartupVerifyDelay { get; set; } = TimeSpan.FromMinutes(2);
    public bool UseUsnJournal { get; set; } = true;
    public bool UseFileWatcher { get; set; } = true;
}

/// <summary>
/// D드라이브 최초 색인(재개 가능, 반복 순회, 배치 트랜잭션)과 증분 색인(USN 저널 → 실패 시 FileSystemWatcher + 주기 검증).
/// 전용 저우선순위 스레드 하나에서 실행되며 UI와 분리된다. 색인은 파일 내용을 읽지 않고 파일 시스템을 변경하지 않는다.
/// </summary>
public sealed class IndexingService : IDisposable
{
    private const string StateNone = "none";
    private const string StateScanning = "scanning";
    private const string StateVerifying = "verifying";
    private const string StateComplete = "complete";

    private static readonly string[] RootExcludedNames = { "$recycle.bin", "system volume information", "$windows.~bt", "$windows.~ws", "$sysreset" };

    private static readonly EnumerationOptions ScanOptions = new()
    {
        IgnoreInaccessible = false,
        RecurseSubdirectories = false,
        ReturnSpecialDirectories = false,
        AttributesToSkip = 0,
    };

    private readonly DatabaseService _db;
    private readonly IndexingOptions _options;
    private readonly string _root;
    private readonly AutoResetEvent _wake = new(false);
    private CancellationTokenSource? _cts;
    private Thread? _thread;

    private UsnJournalService? _usn;
    private FileWatcherService? _watcher;
    private ulong _usnJournalId;
    private long _usnNext;
    private volatile bool _rebuildRequested;
    private volatile bool _verifyRequested;
    private DateTime _nextVerifyUtc = DateTime.MaxValue;
    private bool _dbReady;
    private bool _connected;
    private long? _rootId;
    private long _indexedCount;
    private DateTime _lastProgressReport;

    public IndexingService(DatabaseService db, IndexingOptions? options = null)
    {
        _db = db;
        _options = options ?? new IndexingOptions();
        _root = NormalizeRoot(_options.Root);
    }

    private static string NormalizeRoot(string root)
    {
        string r = PathUtil.Normalize(root);
        return r;
    }

    public string Root => _root;
    public IndexStatus Status { get; private set; } = IndexStatus.Preparing;
    public string StatusDetail { get; private set; } = IndexStatusText.ToKorean(IndexStatus.Preparing);
    public string TrackingMode { get; private set; } = "없음";
    public string? LastError { get; private set; }
    public long IndexedCount => Interlocked.Read(ref _indexedCount);
    public bool IsRunning => _thread != null;

    /// <summary>테스트용: 스캔 배치 커밋 직후 호출(중간 종료 재현).</summary>
    internal Action? AfterBatchForTests { get; set; }

    /// <summary>상태 변경(색인 스레드에서 발생, UI는 디스패처로 넘겨야 함).</summary>
    public event Action<IndexStatus, string>? StatusChanged;

    private void SetStatus(IndexStatus status, string? detail = null)
    {
        string text = detail ?? IndexStatusText.ToKorean(status);
        if (status == Status && text == StatusDetail) return;
        Status = status;
        StatusDetail = text;
        try
        {
            StatusChanged?.Invoke(status, text);
        }
        catch (Exception)
        {
        }
    }

    // ---------------- 수명 ----------------

    public void Start()
    {
        if (_thread != null) return;
        _cts = new CancellationTokenSource();
        CancellationToken ct = _cts.Token;
        _thread = new Thread(() => RunLoop(ct))
        {
            IsBackground = true,
            Name = "QuadExplorer.Indexing",
            Priority = ThreadPriority.Lowest,
        };
        _thread.Start();
    }

    public void Stop(TimeSpan? timeout = null)
    {
        if (_thread == null) return;
        try
        {
            _cts?.Cancel();
            _wake.Set();
            _thread.Join(timeout ?? TimeSpan.FromSeconds(3));
        }
        catch (Exception)
        {
        }
        _thread = null;
        StopTrackers();
    }

    /// <summary>색인을 처음부터 다시 만든다.</summary>
    public void RequestRebuild()
    {
        _rebuildRequested = true;
        _wake.Set();
    }

    /// <summary>색인과 실제 파일 시스템의 정합성 검증을 요청한다.</summary>
    public void RequestVerify()
    {
        _verifyRequested = true;
        _wake.Set();
    }

    /// <summary>장치 연결/분리 알림(WM_DEVICECHANGE) 시 호출 → 즉시 드라이브 상태 확인.</summary>
    public void NotifyDeviceChange() => _wake.Set();

    public void Dispose()
    {
        Stop();
        _wake.Dispose();
        _cts?.Dispose();
    }

    private bool Wait(TimeSpan timeout, CancellationToken ct)
    {
        if (ct.IsCancellationRequested) return false;
        WaitHandle.WaitAny(new[] { _wake, ct.WaitHandle }, timeout);
        return !ct.IsCancellationRequested;
    }

    public bool IsRootAvailable()
    {
        try
        {
            if (!Directory.Exists(_root)) return false;
            if (PathUtil.IsRoot(_root) && OperatingSystem.IsWindows())
            {
                var di = new DriveInfo(_root);
                return di.IsReady;
            }
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    // ---------------- 메인 루프 ----------------

    private void RunLoop(CancellationToken ct)
    {
        try
        {
            RunLoopCore(ct);
        }
        catch (Exception ex)
        {
            // 백그라운드 스레드의 예외가 프로세스를 종료시키지 않도록 한다.
            LastError = ex.Message;
            try { SetStatus(IndexStatus.Error, "색인 오류"); } catch (Exception) { }
        }
    }

    private void RunLoopCore(CancellationToken ct)
    {
        ShellNative.BeginBackgroundMode();
        SetStatus(IndexStatus.Preparing);
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (!IsRootAvailable())
                {
                    if (_connected || Status != IndexStatus.DriveNotConnected)
                    {
                        StopTrackers();
                        _connected = false;
                        SetStatus(IndexStatus.DriveNotConnected);
                    }
                    Wait(_options.DrivePollInterval, ct);
                    continue;
                }

                if (!_dbReady)
                {
                    if (!_db.IsInitialized) _db.Initialize();
                    _dbReady = true;
                    _rootId = null;
                }

                if (_rebuildRequested)
                {
                    _rebuildRequested = false;
                    StopTrackers();
                    _db.ResetDatabase();
                    _rootId = null;
                    _connected = false;
                }

                if (!_connected)
                {
                    SetStatus(IndexStatus.Preparing);
                    OnConnected();
                    _connected = true;
                }

                string state = _db.GetMeta("index_state") ?? StateNone;
                if (state == StateNone || state == StateScanning)
                {
                    RunScanWithBaseline(verify: false, ct);
                }
                else if (state == StateVerifying || _verifyRequested || DateTime.UtcNow >= _nextVerifyUtc)
                {
                    _verifyRequested = false;
                    RunScanWithBaseline(verify: true, ct);
                    ScheduleNextVerify();
                }

                bool hadChanges = ProcessPendingChanges(ct);
                if (Status != IndexStatus.Ready && !hadChanges) SetStatus(IndexStatus.Ready, ReadyText());

                TimeSpan wait = _usn != null ? _options.UsnPollInterval : Timeout.InfiniteTimeSpan;
                if (_nextVerifyUtc != DateTime.MaxValue)
                {
                    TimeSpan untilVerify = _nextVerifyUtc - DateTime.UtcNow;
                    if (untilVerify < TimeSpan.Zero) untilVerify = TimeSpan.Zero;
                    if (wait == Timeout.InfiniteTimeSpan || untilVerify < wait) wait = untilVerify;
                }
                if (_watcher != null && _usn == null && wait == Timeout.InfiniteTimeSpan)
                {
                    // 파일 감시 모드: 이벤트가 오면 깨어나고, 잠깐 모았다가 한 번에 처리한다.
                    Wait(Timeout.InfiniteTimeSpan, ct);
                    if (_watcher != null && _watcher.HasPending) Wait(_options.WatcherBatchDelay, ct);
                    continue;
                }
                Wait(wait, ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (VolumeUnavailableException)
            {
                StopTrackers();
                _connected = false;
                SetStatus(IndexStatus.DriveNotConnected);
            }
            catch (SqliteException ex) when (DatabaseService.IsCorruption(ex))
            {
                LastError = "색인 데이터베이스 손상 — 새로 만듭니다.";
                StopTrackers();
                try { _db.QuarantineDatabase(); } catch (Exception) { }
                _dbReady = false;
                _connected = false;
                SetStatus(IndexStatus.Error, "색인 오류 · DB 복구 중");
                Wait(TimeSpan.FromSeconds(2), ct);
            }
            catch (Exception ex)
            {
                if (!IsRootAvailable())
                {
                    StopTrackers();
                    _connected = false;
                    SetStatus(IndexStatus.DriveNotConnected);
                    continue;
                }
                LastError = ex.Message;
                SetStatus(IndexStatus.Error, "색인 오류");
                StopTrackers();
                _connected = false;
                Wait(TimeSpan.FromSeconds(60), ct);
            }
        }
        StopTrackers();
    }

    private string ReadyText()
    {
        return "색인 완료";
    }

    private void ScheduleNextVerify()
    {
        _nextVerifyUtc = _usn == null && _watcher != null ? DateTime.UtcNow + _options.VerifyInterval : DateTime.MaxValue;
    }

    /// <summary>드라이브 연결(시작/재연결) 시: 볼륨 확인, 변경 추적 방식 결정, 필요한 검증 예약.</summary>
    private void OnConnected()
    {
        StopTrackers();
        var vi = ShellNative.GetVolumeInfo(PathUtil.IsRoot(_root) ? _root : (PathUtil.SafeGetRoot(_root) ?? _root));
        if (vi != null)
        {
            string serial = vi.Value.serial.ToString("X8", CultureInfo.InvariantCulture);
            string? stored = _db.GetMeta("volume_serial");
            if (stored != null && !string.Equals(stored, serial, StringComparison.Ordinal))
            {
                // 다른 디스크가 같은 드라이브 문자로 연결됨 → 색인 새로 만들기
                _db.ResetDatabase();
                _rootId = null;
            }
            _db.SetMeta("volume_serial", serial);
        }
        string? storedRoot = _db.GetMeta("root");
        if (storedRoot != null && !PathUtil.PathEquals(storedRoot, _root))
        {
            _db.ResetDatabase();
            _rootId = null;
        }
        _db.SetMeta("root", _root);

        string state = _db.GetMeta("index_state") ?? StateNone;
        bool ntfs = vi == null || string.Equals(vi.Value.fileSystem, "NTFS", StringComparison.OrdinalIgnoreCase) || string.Equals(vi.Value.fileSystem, "ReFS", StringComparison.OrdinalIgnoreCase);

        if (_options.UseUsnJournal && ntfs && PathUtil.IsRoot(_root) && OperatingSystem.IsWindows())
        {
            var usn = new UsnJournalService(_root);
            if (usn.TryOpen(out string? reason))
            {
                _usn = usn;
                TrackingMode = usn.ModeDescription;
                UsnJournalInfo info = usn.Query();
                ulong.TryParse(_db.GetMeta("usn_journal_id"), NumberStyles.Integer, CultureInfo.InvariantCulture, out ulong storedId);
                long.TryParse(_db.GetMeta("usn_next"), NumberStyles.Integer, CultureInfo.InvariantCulture, out long storedNext);
                if (state == StateComplete)
                {
                    if (storedId == info.JournalId && storedNext >= info.FirstUsn && storedNext > 0)
                    {
                        _usnJournalId = storedId;
                        _usnNext = storedNext; // 앱이 꺼져 있던 동안의 변경을 이어서 읽는다.
                    }
                    else
                    {
                        // 저널 ID 변경·기록 유실 → 정합성 검증(차이만 반영)
                        _usnJournalId = info.JournalId;
                        _usnNext = info.NextUsn;
                        _verifyRequested = true;
                    }
                }
                _nextVerifyUtc = DateTime.MaxValue;
                return;
            }
            usn.Dispose();
            LastError = "USN 저널 사용 불가(" + reason + ") — 파일 감시로 대체";
        }

        if (_options.UseFileWatcher)
        {
            try
            {
                var w = new FileWatcherService(_root);
                w.ChangesAvailable += () => _wake.Set();
                w.Overflow += () => RequestVerify();
                w.Failed += _ => _wake.Set();
                w.Start();
                _watcher = w;
                TrackingMode = "파일 감시(대체)";
            }
            catch (Exception ex)
            {
                LastError = "파일 감시 시작 실패: " + ex.Message;
                TrackingMode = "주기 검증만";
            }
        }
        else
        {
            TrackingMode = "주기 검증만";
        }
        // 앱이 꺼져 있던 동안의 변경은 알 수 없으므로 시작 후 잠시 뒤 검증한다.
        if (state == StateComplete) _nextVerifyUtc = DateTime.UtcNow + _options.StartupVerifyDelay;
    }

    private void StopTrackers()
    {
        try { _usn?.Dispose(); } catch (Exception) { }
        _usn = null;
        try { _watcher?.Dispose(); } catch (Exception) { }
        _watcher = null;
        TrackingMode = "없음";
    }

    private void RunScanWithBaseline(bool verify, CancellationToken ct)
    {
        UsnJournalInfo? baseline = null;
        if (_usn != null)
        {
            try
            {
                baseline = _usn.Query();
            }
            catch (UsnJournalResetException)
            {
                baseline = null;
            }
        }
        RunScan(verify, ct);
        if (baseline != null)
        {
            // 스캔 중 발생한 변경은 기준점부터 다시 읽어 반영한다(적용은 멱등).
            _usnJournalId = baseline.JournalId;
            _usnNext = baseline.NextUsn;
            _db.SetMeta("usn_journal_id", _usnJournalId.ToString(CultureInfo.InvariantCulture));
            _db.SetMeta("usn_next", _usnNext.ToString(CultureInfo.InvariantCulture));
        }
    }

    // ---------------- 스캔(최초 색인 / 정합성 검증) ----------------

    /// <summary>
    /// 디렉터리 단위 차이 비교 스캔. 대기 폴더 큐를 DB(scan_queue)에 두므로 중간에 종료되어도 다음 실행에서 이어서 진행한다.
    /// verify=false: 최초 색인, verify=true: 기존 색인 검증(변경분만 기록).
    /// </summary>
    public void RunScan(bool verify, CancellationToken ct)
    {
        if (!_dbReady)
        {
            if (!_db.IsInitialized) _db.Initialize();
            _dbReady = true;
        }
        string state = _db.GetMeta("index_state") ?? StateNone;
        bool resume = state == StateScanning || state == StateVerifying;
        if (resume) verify = state == StateVerifying;
        if (!resume)
        {
            using var tx = _db.BeginWrite();
            _db.ClearQueue(tx);
            _db.ClearSkipped(tx);
            long rootId = EnsureRoot(tx);
            _db.Enqueue(rootId, tx);
            _db.SetMeta("index_state", verify ? StateVerifying : StateScanning, tx);
            tx.Commit();
        }
        Interlocked.Exchange(ref _indexedCount, _db.CountEntries());
        ReportScanProgress(verify, true);
        ProcessQueue(verify, ct);
        _db.SetMeta("index_state", StateComplete);
        _db.SetMeta(verify ? "last_verify_utc" : "last_full_scan_utc", DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture));
        Interlocked.Exchange(ref _indexedCount, _db.CountEntries());
        _db.Checkpoint();
        SetStatus(IndexStatus.Ready, ReadyText());
    }

    private void ReportScanProgress(bool verify, bool force = false)
    {
        DateTime now = DateTime.UtcNow;
        if (!force && (now - _lastProgressReport).TotalMilliseconds < 500) return;
        _lastProgressReport = now;
        long n = IndexedCount;
        if (verify) SetStatus(IndexStatus.Updating, $"변경 사항 업데이트 중 · 검증 {n:N0}개");
        else SetStatus(IndexStatus.InitialIndexing, $"최초 색인 중 · {n:N0}개");
    }

    private long EnsureRoot(SqliteTransaction tx)
    {
        if (_rootId != null && _db.GetPathById(_rootId.Value, tx) != null) return _rootId.Value;
        long? id = _db.GetIdByPath(_root, tx);
        if (id == null)
        {
            long? mtime = null;
            try { mtime = new DirectoryInfo(_root).LastWriteTimeUtc.ToFileTimeUtc(); } catch (Exception) { }
            id = _db.Upsert(null, PathUtil.GetDisplayName(_root), _root, true, null, mtime, tx);
        }
        _rootId = id;
        return id.Value;
    }

    /// <summary>scan_queue가 빌 때까지 폴더를 처리한다(배치 트랜잭션 + 부하 제한).</summary>
    private void ProcessQueue(bool verify, CancellationToken ct)
    {
        var sw = new Stopwatch();
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            int processed = 0;
            bool empty = false;
            sw.Restart();
            using (var tx = _db.BeginWrite())
            {
                long rootId = EnsureRoot(tx);
                while (processed < _options.BatchEntries && sw.Elapsed < _options.BatchTime)
                {
                    long? dirId = _db.PeekQueue(tx);
                    if (dirId == null)
                    {
                        empty = true;
                        break;
                    }
                    string? path = _db.GetPathById(dirId.Value, tx);
                    if (path != null) processed += ProcessDirectory(dirId.Value, path, dirId.Value == rootId, tx) + 1;
                    _db.Dequeue(dirId.Value, tx);
                    if (ct.IsCancellationRequested) break;
                }
                tx.Commit();
            }
            AfterBatchForTests?.Invoke();
            ReportScanProgress(verify);
            if (empty) return;
            if (_options.ThrottleMs > 0) Thread.Sleep(_options.ThrottleMs);
        }
    }

    private bool IsExcluded(string path)
    {
        foreach (string ex in _options.ExcludedPaths)
        {
            if (PathUtil.IsSameOrDescendant(path, ex)) return true;
        }
        return false;
    }

    private static bool IsRootExcludedName(string name) =>
        Array.IndexOf(RootExcludedNames, name.ToLowerInvariant()) >= 0;

    private static long? SafeMtime(FileSystemInfo fsi)
    {
        try { return fsi.LastWriteTimeUtc.ToFileTimeUtc(); } catch (Exception) { return null; }
    }

    private static long? SafeSize(FileSystemInfo fsi)
    {
        try { return fsi is FileInfo fi ? fi.Length : null; } catch (Exception) { return null; }
    }

    /// <summary>폴더 하나의 실제 목록과 DB 자식 목록을 비교해 추가/갱신/삭제한다. 반환: 처리한 항목 수.</summary>
    private int ProcessDirectory(long dirId, string dirPath, bool isRoot, SqliteTransaction tx)
    {
        List<FileSystemInfo> items;
        try
        {
            items = new DirectoryInfo(dirPath).EnumerateFileSystemInfos("*", ScanOptions).ToList();
        }
        catch (DirectoryNotFoundException)
        {
            if (!isRoot) _db.DeleteSubtree(dirPath, tx);
            return 0;
        }
        catch (Exception ex)
        {
            // 권한 없음 등: 건너뛰고 기록한다(기존 색인은 유지).
            _db.RecordSkipped(dirPath, PathUtil.DescribeError(ex), tx);
            return 0;
        }

        var existing = new Dictionary<string, DbChild>(StringComparer.OrdinalIgnoreCase);
        foreach (DbChild c in _db.GetChildren(dirId, tx)) existing.TryAdd(c.Name, c);

        int n = 0;
        foreach (FileSystemInfo fsi in items)
        {
            string name;
            FileAttributes attrs;
            try
            {
                name = fsi.Name;
                attrs = fsi.Attributes;
            }
            catch (Exception)
            {
                continue;
            }
            if (isRoot && IsRootExcludedName(name)) continue;
            string path = Path.Combine(dirPath, name);
            if (_options.ExcludedPaths.Count > 0 && IsExcluded(path)) continue;
            bool isDir = (attrs & FileAttributes.Directory) != 0;
            bool isReparse = (attrs & FileAttributes.ReparsePoint) != 0;
            long? size = isDir ? null : SafeSize(fsi);
            long? mtime = SafeMtime(fsi);
            long id;
            try
            {
                if (existing.Remove(name, out DbChild c))
                {
                    if (c.IsDir != isDir)
                    {
                        _db.DeleteSubtree(path, tx);
                        id = _db.Upsert(dirId, name, path, isDir, size, mtime, tx);
                    }
                    else
                    {
                        if (!string.Equals(c.Name, name, StringComparison.Ordinal) || c.Size != size || c.Mtime != mtime)
                        {
                            if (!string.Equals(c.Name, name, StringComparison.Ordinal) && isDir)
                                _db.MoveSubtree(c.Id, Path.Combine(dirPath, c.Name), path, dirId, tx);
                            _db.UpdateMetadata(c.Id, name, path, size, mtime, tx);
                        }
                        id = c.Id;
                    }
                }
                else
                {
                    id = _db.Upsert(dirId, name, path, isDir, size, mtime, tx);
                    Interlocked.Increment(ref _indexedCount);
                }
            }
            catch (SqliteException ex) when (!DatabaseService.IsCorruption(ex))
            {
                // 개별 항목 오류(예: 이상한 이름)는 건너뛴다.
                continue;
            }
            if (isDir && !isReparse) _db.Enqueue(id, tx); // 재분석 지점은 들어가지 않아 순환 방지
            n++;
        }
        foreach (DbChild gone in existing.Values)
        {
            _db.DeleteSubtree(Path.Combine(dirPath, gone.Name), tx);
        }
        return n;
    }

    // ---------------- 증분 변경 ----------------

    private bool ProcessPendingChanges(CancellationToken ct)
    {
        var events = new List<ChangeEvent>();
        if (_usn != null)
        {
            try
            {
                List<UsnRecord> records = _usn.ReadChanges(_usnJournalId, _usnNext, out long next);
                if (records.Count > 0) events.AddRange(_usn.ToChangeEvents(records));
                if (next != _usnNext)
                {
                    if (events.Count > 0)
                    {
                        SetStatus(IndexStatus.Updating);
                        ApplyChanges(events, ct);
                    }
                    _usnNext = next;
                    _db.SetMeta("usn_next", _usnNext.ToString(CultureInfo.InvariantCulture));
                    SetStatus(IndexStatus.Ready, ReadyText());
                    return events.Count > 0;
                }
                return false;
            }
            catch (UsnJournalResetException)
            {
                // 저널 초기화/유실 → 기준점 재설정 후 검증 스캔
                try
                {
                    UsnJournalInfo info = _usn.Query();
                    _usnJournalId = info.JournalId;
                    _usnNext = info.NextUsn;
                }
                catch (Exception)
                {
                    StopTrackers();
                    _connected = false;
                }
                _verifyRequested = true;
                _wake.Set();
                return false;
            }
        }
        if (_watcher != null)
        {
            _watcher.Drain(events);
            if (events.Count == 0) return false;
            SetStatus(IndexStatus.Updating);
            ApplyChanges(events, ct);
            SetStatus(IndexStatus.Ready, ReadyText());
            return true;
        }
        return false;
    }

    private bool IsUnderRoot(string path)
    {
        if (!PathUtil.IsSameOrDescendant(path, _root)) return false;
        if (_options.ExcludedPaths.Count > 0 && IsExcluded(path)) return false;
        string rel = path.Length > _root.Length ? path.Substring(_root.TrimEnd(PathUtil.Sep).Length).TrimStart(PathUtil.Sep) : string.Empty;
        int sep = rel.IndexOf(PathUtil.Sep);
        string first = sep < 0 ? rel : rel.Substring(0, sep);
        return first.Length == 0 || !IsRootExcludedName(first);
    }

    /// <summary>변경 이벤트를 한 트랜잭션으로 반영한다. 새 폴더는 큐에 넣어 내용까지 색인한다.</summary>
    public void ApplyChanges(IReadOnlyList<ChangeEvent> events, CancellationToken ct)
    {
        if (!_dbReady)
        {
            if (!_db.IsInitialized) _db.Initialize();
            _dbReady = true;
        }
        if (events.Count == 0) return;
        // 같은 경로의 연속 생성/변경 이벤트는 한 번만 처리
        var lastKind = new Dictionary<string, ChangeKind>(StringComparer.OrdinalIgnoreCase);
        var filtered = new List<ChangeEvent>(events.Count);
        foreach (ChangeEvent e in events)
        {
            if (e.Kind == ChangeKind.CreatedOrChanged && lastKind.TryGetValue(e.Path, out ChangeKind k) && k == ChangeKind.CreatedOrChanged) continue;
            filtered.Add(e);
            lastKind[e.Path] = e.Kind;
            if (e.OldPath != null) lastKind[e.OldPath] = ChangeKind.Deleted;
        }

        bool queued = false;
        using (var tx = _db.BeginWrite())
        {
            EnsureRoot(tx);
            foreach (ChangeEvent e in filtered)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    switch (e.Kind)
                    {
                        case ChangeKind.Deleted:
                            if (IsUnderRoot(e.Path) && !PathUtil.PathEquals(e.Path, _root)) _db.DeleteSubtree(e.Path, tx);
                            break;
                        case ChangeKind.Renamed:
                            queued |= HandleRename(e.OldPath ?? string.Empty, e.Path, tx);
                            break;
                        default:
                            if (IsUnderRoot(e.Path)) queued |= HandleUpsert(e.Path, tx);
                            break;
                    }
                }
                catch (SqliteException ex) when (!DatabaseService.IsCorruption(ex))
                {
                    LastError = ex.Message;
                }
                catch (IOException)
                {
                    // 처리 중 사라진 항목 등: 다음 검증에서 정리된다.
                }
                catch (UnauthorizedAccessException)
                {
                }
            }
            tx.Commit();
        }
        if (queued) ProcessQueue(verify: true, ct);
    }

    private bool HandleUpsert(string path, SqliteTransaction tx)
    {
        if (PathUtil.PathEquals(path, _root)) return false;
        FileSystemInfo info;
        if (Directory.Exists(path)) info = new DirectoryInfo(path);
        else if (File.Exists(path)) info = new FileInfo(path);
        else
        {
            _db.DeleteSubtree(path, tx);
            return false;
        }
        string? parent = Path.GetDirectoryName(path);
        if (parent == null) return false;
        bool queued = false;
        long? parentId = EnsureDirectory(parent, tx, ref queued);
        if (parentId == null) return queued;
        FileAttributes attrs = info.Attributes;
        bool isDir = (attrs & FileAttributes.Directory) != 0;
        bool isReparse = (attrs & FileAttributes.ReparsePoint) != 0;
        var existing = _db.GetEntryByPath(path, tx);
        if (existing != null && existing.Value.isDir != isDir)
        {
            _db.DeleteSubtree(path, tx);
            existing = null;
        }
        long id = _db.Upsert(parentId, info.Name, path, isDir, isDir ? null : SafeSize(info), SafeMtime(info), tx);
        if (existing == null)
        {
            Interlocked.Increment(ref _indexedCount);
            if (isDir && !isReparse)
            {
                _db.Enqueue(id, tx);
                queued = true;
            }
        }
        return queued;
    }

    private long? EnsureDirectory(string dirPath, SqliteTransaction tx, ref bool queued)
    {
        if (PathUtil.PathEquals(dirPath, _root)) return EnsureRoot(tx);
        if (!PathUtil.IsSameOrDescendant(dirPath, _root)) return null;
        long? id = _db.GetIdByPath(dirPath, tx);
        if (id != null) return id;
        string? parent = Path.GetDirectoryName(dirPath);
        if (parent == null) return null;
        long? parentId = EnsureDirectory(parent, tx, ref queued);
        if (parentId == null) return null;
        var di = new DirectoryInfo(dirPath);
        if (!di.Exists) return null;
        id = _db.Upsert(parentId, di.Name, dirPath, true, null, SafeMtime(di), tx);
        _db.Enqueue(id.Value, tx);
        queued = true;
        return id;
    }

    private bool HandleRename(string oldPath, string newPath, SqliteTransaction tx)
    {
        bool oldIn = oldPath.Length > 0 && IsUnderRoot(oldPath);
        bool newIn = IsUnderRoot(newPath);
        if (!newIn)
        {
            if (oldIn) _db.DeleteSubtree(oldPath, tx);
            return false;
        }
        if (!oldIn) return HandleUpsert(newPath, tx);
        var existing = _db.GetEntryByPath(oldPath, tx);
        if (existing == null) return HandleUpsert(newPath, tx);
        if (!string.Equals(PathUtil.ToLowerKey(oldPath), PathUtil.ToLowerKey(newPath), StringComparison.Ordinal))
        {
            var target = _db.GetEntryByPath(newPath, tx);
            if (target != null && target.Value.id != existing.Value.id) _db.DeleteSubtree(newPath, tx);
        }
        bool queued = false;
        string? newParent = Path.GetDirectoryName(newPath);
        long? newParentId = newParent == null ? null : EnsureDirectory(newParent, tx, ref queued);
        if (newParentId == null)
        {
            _db.DeleteSubtree(oldPath, tx);
            return queued;
        }
        _db.MoveSubtree(existing.Value.id, existing.Value.path, newPath, newParentId, tx);
        if (Directory.Exists(newPath) || File.Exists(newPath)) queued |= HandleUpsert(newPath, tx);
        else _db.DeleteSubtree(newPath, tx);
        return queued;
    }
}
