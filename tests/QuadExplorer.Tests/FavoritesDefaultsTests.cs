using System;
using System.Collections.Generic;
using System.IO;
using QuadExplorer.Models;
using QuadExplorer.Services;
using Xunit;

namespace QuadExplorer.Tests;

public class FavoritesDefaultsTests
{
    private static IReadOnlyList<QuickFolder> Both(string desktop, string downloads) =>
        new[] { new QuickFolder(ShellFolders.DesktopLabel, desktop), new QuickFolder(ShellFolders.DownloadsLabel, downloads) };

    private static SettingsService Load(string file)
    {
        var s = new SettingsService(file);
        s.Load();
        return s;
    }

    [Fact]
    public void FirstRun_SeedsDesktopAndDownloads_AndSavesThem()
    {
        using var tmp = new TempDir();
        string desktop = tmp.Dir("바탕 화면");
        string downloads = tmp.Dir("다운로드");
        string file = tmp.Combine("settings.json");
        SettingsService settings = Load(file);
        Assert.False(File.Exists(file)); // 설정 파일이 없는 최초 실행

        var fav = new FavoritesService(settings, () => Both(desktop, downloads));

        Assert.Equal(2, fav.Items.Count);
        Assert.Equal(ShellFolders.DesktopLabel, fav.Items[0].Name);
        Assert.Equal(PathUtil.Normalize(desktop), fav.Items[0].Path);
        Assert.Equal(ShellFolders.DownloadsLabel, fav.Items[1].Name);
        Assert.Equal(PathUtil.Normalize(downloads), fav.Items[1].Path);
        Assert.True(settings.Current.FavoritesInitialized);

        // 바로 설정 파일에 저장되어 다음 실행에서도 같은 목록이다.
        AppSettings saved = Load(file).Current;
        Assert.True(saved.FavoritesInitialized);
        Assert.Equal(2, saved.Favorites.Count);
        Assert.Equal(fav.Paths, new[] { saved.Favorites[0].Path, saved.Favorites[1].Path });
    }

    [Fact]
    public void DeletedDefaults_DoNotComeBack_OnNextRun()
    {
        using var tmp = new TempDir();
        string desktop = tmp.Dir("Desktop");
        string downloads = tmp.Dir("Downloads");
        string file = tmp.Combine("settings.json");

        SettingsService first = Load(file);
        var fav = new FavoritesService(first, () => Both(desktop, downloads));
        Assert.Equal(2, fav.Items.Count);
        Assert.True(fav.Remove(desktop));
        Assert.True(fav.Remove(downloads));
        Assert.Empty(fav.Items);

        // 다시 실행해도 사용자가 지운 기본 즐겨찾기는 되살아나지 않는다.
        SettingsService secondSettings = Load(file);
        var second = new FavoritesService(secondSettings, () => Both(desktop, downloads));
        Assert.Empty(second.Items);
        Assert.True(secondSettings.Current.FavoritesInitialized);
        Assert.Empty(Load(file).Current.Favorites);
    }

    [Fact]
    public void ExistingFavorites_AreKept_AndMissingDefaultsAppendedOnce_WithoutDuplicates()
    {
        using var tmp = new TempDir();
        string desktop = tmp.Dir("Desktop");
        string downloads = tmp.Dir("Downloads");
        string projects = tmp.Dir("Projects");
        string file = tmp.Combine("settings.json");

        // 예전 버전 설정: 저장된 즐겨찾기는 있고 FavoritesInitialized는 없다.
        SettingsService old = Load(file);
        old.Current.Favorites.Add(new FavoriteItem { Path = projects, Name = "작업" });
        // 같은 바탕 화면 폴더지만 이름·대소문자·끝 구분자가 다르다 → 중복으로 넣으면 안 된다.
        old.Current.Favorites.Add(new FavoriteItem { Path = desktop.ToUpperInvariant() + Path.DirectorySeparatorChar, Name = "내 바탕 화면" });
        old.Save();

        SettingsService settings = Load(file);
        var fav = new FavoritesService(settings, () => Both(desktop, downloads));

        Assert.Equal(3, fav.Items.Count);
        Assert.Equal("작업", fav.Items[0].Name);
        Assert.Equal(PathUtil.Normalize(projects), fav.Items[0].Path);
        Assert.Equal("내 바탕 화면", fav.Items[1].Name); // 기존 항목은 이름까지 그대로
        Assert.Equal(ShellFolders.DownloadsLabel, fav.Items[2].Name);
        Assert.Equal(PathUtil.Normalize(downloads), fav.Items[2].Path);
        Assert.Single(fav.Items, f => PathUtil.PathEquals(f.Path, desktop));
        Assert.True(settings.Current.FavoritesInitialized);

        // 두 번째 실행에서는 아무것도 더 붙지 않는다.
        SettingsService again = Load(file);
        var fav2 = new FavoritesService(again, () => Both(desktop, downloads));
        Assert.Equal(3, fav2.Items.Count);
        Assert.False(fav2.EnsureDefaultFavorites());
    }

    [Fact]
    public void OnlyExistingFolders_AreSeeded()
    {
        using var tmp = new TempDir();
        string downloads = tmp.Dir("Downloads");
        string file = tmp.Combine("settings.json");
        SettingsService settings = Load(file);

        // ShellFolders.GetQuickFolders는 실제로 없는 폴더를 빼고 돌려준다(다운로드만 있음).
        var fav = new FavoritesService(settings,
            () => new[] { new QuickFolder(ShellFolders.DownloadsLabel, downloads) });

        Assert.Single(fav.Items);
        Assert.Equal(ShellFolders.DownloadsLabel, fav.Items[0].Name);
        Assert.Equal(PathUtil.Normalize(downloads), fav.Items[0].Path);
        Assert.True(settings.Current.FavoritesInitialized);
    }

    [Fact]
    public void NoFoldersFound_StillRemembers_SoLaterRunsDoNotSurpriseAdd()
    {
        using var tmp = new TempDir();
        string desktop = tmp.Dir("Desktop");
        string file = tmp.Combine("settings.json");

        SettingsService first = Load(file);
        var fav = new FavoritesService(first, () => Array.Empty<QuickFolder>());
        Assert.Empty(fav.Items);
        Assert.True(first.Current.FavoritesInitialized);

        // 나중에 폴더가 생겨 조회가 돌려줘도 이미 초기화했으므로 다시 채우지 않는다.
        SettingsService secondSettings = Load(file);
        var second = new FavoritesService(secondSettings,
            () => new[] { new QuickFolder(ShellFolders.DesktopLabel, desktop) });
        Assert.Empty(second.Items);
    }

    [Fact]
    public void ProviderFailure_DoesNotThrowOrMarkInitialized_AndRetriesNextRun()
    {
        using var tmp = new TempDir();
        string desktop = tmp.Dir("Desktop");
        string file = tmp.Combine("settings.json");

        SettingsService first = Load(file);
        var fav = new FavoritesService(first, () => throw new InvalidOperationException("레지스트리 오류"));
        Assert.Empty(fav.Items);
        Assert.False(first.Current.FavoritesInitialized); // 다음 실행에서 다시 시도한다.

        SettingsService secondSettings = Load(file);
        var second = new FavoritesService(secondSettings,
            () => new[] { new QuickFolder(ShellFolders.DesktopLabel, desktop) });
        Assert.Single(second.Items);
        Assert.Equal(ShellFolders.DesktopLabel, second.Items[0].Name);
        Assert.True(secondSettings.Current.FavoritesInitialized);
    }

    [Fact]
    public void Reset_ThenReload_SeedsDefaultsAgain()
    {
        using var tmp = new TempDir();
        string desktop = tmp.Dir("Desktop");
        string downloads = tmp.Dir("Downloads");
        string file = tmp.Combine("settings.json");

        SettingsService settings = Load(file);
        var fav = new FavoritesService(settings, () => Both(desktop, downloads));
        Assert.True(fav.Remove(desktop));
        Assert.True(fav.Remove(downloads));
        Assert.Empty(fav.Items);

        // 설정 초기화 → 기본값으로 되돌리면 기본 즐겨찾기도 다시 들어간다.
        settings.Reset();
        fav.Reload();
        Assert.Equal(2, fav.Items.Count);
        Assert.Equal(ShellFolders.DesktopLabel, fav.Items[0].Name);
        Assert.Equal(ShellFolders.DownloadsLabel, fav.Items[1].Name);
    }

    [Fact]
    public void DefaultProvider_DoesNotThrow_AndReturnsOnlyExistingFolders()
    {
        using var tmp = new TempDir();
        SettingsService settings = Load(tmp.Combine("settings.json"));

        var fav = new FavoritesService(settings);

        Assert.True(fav.Items.Count <= 2);
        foreach (FavoriteItem f in fav.Items)
        {
            Assert.True(Directory.Exists(f.Path), f.Path);
            Assert.Contains(f.Name, new[] { ShellFolders.DesktopLabel, ShellFolders.DownloadsLabel });
        }
    }
}
