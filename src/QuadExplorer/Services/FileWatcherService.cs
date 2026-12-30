using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using QuadExplorer.Models;

namespace QuadExplorer.Services;

/// <summary>
/// USN 저널을 쓸 수 없을 때의 대체 변경 감지(FileSystemWatcher). 이벤트는 큐에 쌓아 색인 스레드가 묶어서 처리한다.
/// 버퍼 초과(이벤트 유실)나 오류가 나면 Overflow/Failed로 알려 정합성 검증을 예약하게 한다.
/// </summary>
public sealed class FileWatcherService : IDisposable
{
    private readonly string _root;
    private FileSystemWatcher? _watcher;
    private readonly ConcurrentQueue<ChangeEvent> _queue = new();
    private const int MaxQueued = 200000;

    public FileWatcherService(string root)
    {
        _root = root;
    }

    public bool IsRunning => _watcher != null;

    /// <summary>새 이벤트가 들어오면 호출(색인 스레드 깨우기용).</summary>
    public event Action? ChangesAvailable;

    /// <summary>내부 버퍼 초과 등으로 이벤트가 유실됨.</summary>
    public event Action? Overflow;

    /// <summary>감시 불가(드라이브 분리 등).</summary>
    public event Action<Exception>? Failed;

    public void Start()
    {
        Stop();
        var w = new FileSystemWatcher(_root)
        {
            IncludeSubdirectories = true,
            InternalBufferSize = 64 * 1024,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.Size | NotifyFilters.LastWrite,
        };
        w.Created += (_, e) => Enqueue(new ChangeEvent(ChangeKind.CreatedOrChanged, e.FullPath));
        w.Changed += (_, e) => Enqueue(new ChangeEvent(ChangeKind.CreatedOrChanged, e.FullPath));
        w.Deleted += (_, e) => Enqueue(new ChangeEvent(ChangeKind.Deleted, e.FullPath));
        w.Renamed += (_, e) => Enqueue(new ChangeEvent(ChangeKind.Renamed, e.FullPath, e.OldFullPath));
        w.Error += OnError;
        w.EnableRaisingEvents = true;
        _watcher = w;
    }

    private void Enqueue(ChangeEvent e)
    {
        if (_queue.Count >= MaxQueued)
        {
            // 너무 많이 쌓이면 버리고 전체 검증에 맡긴다.
            while (_queue.TryDequeue(out _)) { }
            Overflow?.Invoke();
            return;
        }
        _queue.Enqueue(e);
        ChangesAvailable?.Invoke();
    }

    private void OnError(object sender, ErrorEventArgs e)
    {
        Exception ex = e.GetException();
        if (ex is InternalBufferOverflowException)
        {
            Overflow?.Invoke();
            return;
        }
        Failed?.Invoke(ex);
    }

    /// <summary>쌓인 이벤트를 꺼낸다.</summary>
    public int Drain(List<ChangeEvent> into, int max = 50000)
    {
        int n = 0;
        while (n < max && _queue.TryDequeue(out ChangeEvent e))
        {
            into.Add(e);
            n++;
        }
        return n;
    }

    public bool HasPending => !_queue.IsEmpty;

    public void Stop()
    {
        if (_watcher != null)
        {
            try
            {
                _watcher.EnableRaisingEvents = false;
                _watcher.Dispose();
            }
            catch (Exception)
            {
            }
            _watcher = null;
        }
    }

    public void Dispose() => Stop();
}
