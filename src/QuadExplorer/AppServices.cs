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
        var options = new IndexingOptions { Root = @"D:\" };
        options.ExcludedPaths.Add(SettingsService.AppDataDirectory);
        string temp = Path.GetTempPath();
        if (!string.IsNullOrEmpty(temp)) options.ExcludedPaths.Add(temp);
        Indexing = new IndexingService(Database, options);
        Runner = new OperationRunner(Operations);
    }

    public static AppServices Current { get; set; } = null!;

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
