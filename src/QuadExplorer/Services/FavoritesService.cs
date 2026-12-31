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
    private readonly Func<IReadOnlyList<QuickFolder>> _quickFolders;

    /// <param name="quickFolders">기본 즐겨찾기로 넣을 표준 폴더(바탕 화면·다운로드). 테스트에서는 가짜 조회를 넣는다.</param>
    public FavoritesService(SettingsService settings, Func<IReadOnlyList<QuickFolder>>? quickFolders = null)
    {
        _settings = settings;
        _quickFolders = quickFolders ?? ShellFolders.GetQuickFolders;
        Items = new ObservableCollection<FavoriteItem>(settings.Current.Favorites);
        EnsureDefaultFavorites();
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

    /// <summary>설정 초기화 후 목록을 다시 읽는다. 초기화로 FavoritesInitialized가 꺼지므로 기본 즐겨찾기도 다시 채워진다.</summary>
    public void Reload()
    {
        Items.Clear();
        foreach (FavoriteItem f in _settings.Current.Favorites) Items.Add(f);
        EnsureDefaultFavorites();
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// 기본 즐겨찾기(바탕 화면·다운로드, 실제로 있는 폴더만)를 딱 한 번 채운다.
    /// 이미 저장된 즐겨찾기는 그대로 두고 없는 것만 뒤에 붙인다(중복 없음).
    /// 한 번 지나면 FavoritesInitialized가 남아 사용자가 모두 지워도 다시 생기지 않는다.
    /// </summary>
    /// <returns>즐겨찾기에 새로 추가된 항목이 있으면 true.</returns>
    public bool EnsureDefaultFavorites()
    {
        if (_settings.Current.FavoritesInitialized) return false;
        IReadOnlyList<QuickFolder> defaults;
        try
        {
            defaults = _quickFolders() ?? Array.Empty<QuickFolder>();
        }
        catch (Exception)
        {
            // 조회 실패로 앱이 시작되지 않으면 안 된다. 플래그를 남기지 않아 다음 실행에서 다시 시도한다.
            return false;
        }
        bool added = false;
        foreach (QuickFolder folder in defaults)
        {
            if (folder == null || string.IsNullOrWhiteSpace(folder.Path)) continue;
            string normalized;
            try { normalized = PathUtil.Normalize(folder.Path.Trim()); }
            catch (Exception) { continue; }
            if (string.IsNullOrWhiteSpace(normalized) || Contains(normalized)) continue;
            string name = string.IsNullOrWhiteSpace(folder.Label) ? PathUtil.GetDisplayName(normalized) : folder.Label.Trim();
            Items.Add(new FavoriteItem { Path = normalized, Name = name });
            added = true;
        }
        _settings.Current.FavoritesInitialized = true;
        _settings.Current.Favorites = Items.ToList();
        _settings.Save();
        return added;
    }

    public IReadOnlyList<string> Paths => Items.Select(f => f.Path).ToList();

    private void Persist()
    {
        _settings.Current.Favorites = Items.ToList();
        _settings.Save();
        Changed?.Invoke(this, EventArgs.Empty);
    }
}
