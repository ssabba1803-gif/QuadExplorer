using System;
using System.Collections.Generic;

namespace QuadExplorer.Services;

/// <summary>
/// 패널 하나의 탐색 기록(뒤로/앞으로). 패널마다 독립 인스턴스를 사용한다.
/// 항목은 폴더 경로 또는 검색 상태 같은 임의 위치 키다.
/// </summary>
public sealed class NavigationHistory<T> where T : class
{
    private readonly List<T> _back = new();
    private readonly List<T> _forward = new();
    private readonly Func<T, T, bool> _equals;

    public NavigationHistory(int capacity = 100, Func<T, T, bool>? equals = null)
    {
        Capacity = Math.Max(1, capacity);
        _equals = equals ?? ((a, b) => Equals(a, b));
    }

    public int Capacity { get; }
    public T? Current { get; private set; }
    public bool CanGoBack => _back.Count > 0;
    public bool CanGoForward => _forward.Count > 0;
    public IReadOnlyList<T> BackItems => _back;
    public IReadOnlyList<T> ForwardItems => _forward;

    /// <summary>새 위치로 이동. 현재와 같으면 기록하지 않는다. 앞으로 기록은 지워진다.</summary>
    public void Navigate(T location)
    {
        if (Current != null && _equals(Current, location))
        {
            Current = location;
            return;
        }
        if (Current != null)
        {
            _back.Add(Current);
            if (_back.Count > Capacity) _back.RemoveAt(0);
        }
        _forward.Clear();
        Current = location;
    }

    /// <summary>기록을 남기지 않고 현재 위치만 교체한다(예: 삭제된 폴더 대신 상위 폴더).</summary>
    public void ReplaceCurrent(T location) => Current = location;

    public T? GoBack()
    {
        if (_back.Count == 0) return null;
        T target = _back[^1];
        _back.RemoveAt(_back.Count - 1);
        if (Current != null) _forward.Add(Current);
        Current = target;
        return target;
    }

    public T? GoForward()
    {
        if (_forward.Count == 0) return null;
        T target = _forward[^1];
        _forward.RemoveAt(_forward.Count - 1);
        if (Current != null) _back.Add(Current);
        Current = target;
        return target;
    }

    /// <summary>뒤로 가기 실패(대상 폴더 없음) 시 되돌리기.</summary>
    public void UndoBack()
    {
        if (_forward.Count == 0) return;
        T previous = _forward[^1];
        _forward.RemoveAt(_forward.Count - 1);
        if (Current != null) _back.Add(Current);
        Current = previous;
    }

    public void UndoForward()
    {
        if (_back.Count == 0) return;
        T previous = _back[^1];
        _back.RemoveAt(_back.Count - 1);
        if (Current != null) _forward.Add(Current);
        Current = previous;
    }

    public void Clear()
    {
        _back.Clear();
        _forward.Clear();
        Current = null;
    }
}

/// <summary>패널 위치: 폴더 또는 검색 결과.</summary>
public sealed class PanelLocation
{
    private PanelLocation(string? folder, string? searchQuery)
    {
        Folder = folder;
        SearchQuery = searchQuery;
    }

    public string? Folder { get; }
    public string? SearchQuery { get; }
    public bool IsSearch => SearchQuery != null;

    public static PanelLocation ForFolder(string path) => new(path, null);
    public static PanelLocation ForSearch(string query) => new(null, query);

    public static bool AreEqual(PanelLocation a, PanelLocation b)
    {
        if (a.IsSearch != b.IsSearch) return false;
        return a.IsSearch
            ? string.Equals(a.SearchQuery, b.SearchQuery, StringComparison.Ordinal)
            : PathUtil.PathEquals(a.Folder, b.Folder);
    }

    public override string ToString() => IsSearch ? "검색: " + SearchQuery : Folder ?? string.Empty;
}
