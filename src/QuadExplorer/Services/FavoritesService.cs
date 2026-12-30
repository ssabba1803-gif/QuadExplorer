using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using QuadExplorer.Models;

namespace QuadExplorer.Services;

/// <summary>즐겨찾기 목록. 설정 파일에 저장된다.</summary>
public sealed class FavoritesService
{
    private readonly SettingsService _settings;

    public FavoritesService(SettingsService settings)
    {
        _settings = settings;
        Items = new ObservableCollection<FavoriteItem>(settings.Current.Favorites);
    }

    public ObservableCollection<FavoriteItem> Items { get; }

    public event EventHandler? Changed;

    public bool Contains(string path) => Items.Any(f => PathUtil.PathEquals(f.Path, path));

    /// <summary>폴더를 추가한다. 이미 있으면 false.</summary>
    public bool Add(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        string normalized = PathUtil.Normalize(path);
        if (Contains(normalized)) return false;
        Items.Add(new FavoriteItem { Path = normalized, Name = PathUtil.GetDisplayName(normalized) });
        Persist();
        return true;
    }

    public bool Remove(string path)
    {
        FavoriteItem? item = Items.FirstOrDefault(f => PathUtil.PathEquals(f.Path, path));
        if (item == null) return false;
        Items.Remove(item);
        Persist();
        return true;
    }

    public void Move(int from, int to)
    {
        if (from < 0 || from >= Items.Count || to < 0 || to >= Items.Count || from == to) return;
        Items.Move(from, to);
        Persist();
    }

    /// <summary>설정 초기화 후 목록을 다시 읽는다.</summary>
    public void Reload()
    {
        Items.Clear();
        foreach (FavoriteItem f in _settings.Current.Favorites) Items.Add(f);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public IReadOnlyList<string> Paths => Items.Select(f => f.Path).ToList();

    private void Persist()
    {
        _settings.Current.Favorites = Items.ToList();
        _settings.Save();
        Changed?.Invoke(this, EventArgs.Empty);
    }
}
