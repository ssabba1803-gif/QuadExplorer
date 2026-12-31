using System;
using System.IO;
using QuadExplorer.Services;
using QuadExplorer.Views;

namespace QuadExplorer;

/// <summary>앱 전역 서비스 묶음(App 시작 시 1회 생성).</summary>
public sealed class AppServices : IDisposable
{
    public AppServices()
    {
        Settings = new SettingsService();
        Settings.Load();
        // 설정 저장 실패는 삼키지 않고 오류 로그(error.log)에 남긴다. UI에서는 SettingsService.LastSaveError로도 읽을 수 있다.
        Settings.SaveFailed += App.Log;
        Favorites = new FavoritesService(Settings);
        FileSystem = new FileSystemService { ShowHidden = Settings.Current.ShowHidden };
        Operations = new OperationService();
        Database = new DatabaseService();
        try
        {
            // 검색이 색인 스레드보다 먼저 실행돼도 스키마가 있도록 미리 연다(빠름).
            Database.Initialize();
        }
        catch (Exception)
        {
            // 실패하면 색인 스레드가 다시 시도한다.
        }
        Search = new SearchService(Database);
        SearchRoot = AppOptions.Current.SearchRoot ?? @"D:\";
        var options = new IndexingOptions { Root = SearchRoot };
        // 제외 폴더가 검색 루트 자신이거나 그 상위이면 전부 제외되어 버리므로 넣지 않는다(테스트용 루트가 TEMP 아래인 경우).
        void Exclude(string? dir)
        {
            if (string.IsNullOrEmpty(dir)) return;
            if (PathUtil.IsSameOrDescendant(SearchRoot, dir)) return;
            options.ExcludedPaths.Add(dir);
        }
        Exclude(SettingsService.AppDataDirectory);
        Exclude(Path.GetTempPath());
        Indexing = new IndexingService(Database, options);
        Runner = new OperationRunner(Operations);
    }

    public static AppServices Current { get; set; } = null!;

    /// <summary>검색 색인 범위(기본 D:\, 테스트에서는 --search-root).</summary>
    public string SearchRoot { get; }

    /// <summary>화면에 보여 줄 검색 범위 이름(예: "D:\").</summary>
    public string SearchRootDisplay => SearchRoot.Length <= 3 ? SearchRoot : PathUtil.GetDisplayName(SearchRoot);

    public SettingsService Settings { get; }
    public FavoritesService Favorites { get; }
    public FileSystemService FileSystem { get; }
    public OperationService Operations { get; }
    public DatabaseService Database { get; }
    public SearchService Search { get; }
    public IndexingService Indexing { get; }
    public OperationRunner Runner { get; }

    public void Dispose()
    {
        try { Indexing.Dispose(); } catch (Exception) { }
        try { Database.Dispose(); } catch (Exception) { }
    }
}
