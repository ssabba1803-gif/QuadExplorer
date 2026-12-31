using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using QuadExplorer.Models;

namespace QuadExplorer.Services;

/// <summary>설정 JSON을 %LOCALAPPDATA%\QuadExplorer\settings.json에 저장한다(원자적 쓰기).</summary>
public sealed class SettingsService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private readonly object _gate = new();

    public SettingsService(string? filePath = null)
    {
        FilePath = filePath ?? Path.Combine(AppDataDirectory, "settings.json");
    }

    /// <summary>테스트 프로필(--test-profile)이 지정되면 설정·DB·로그를 이 폴더에 둔다.</summary>
    public static string? AppDataDirectoryOverride { get; set; }

    public static string AppDataDirectory =>
        AppDataDirectoryOverride ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "QuadExplorer");

    public string FilePath { get; }

    public AppSettings Current { get; private set; } = new();

    /// <summary>설정 저장 실패 시 발생. 앱이 종료되지 않도록 예외를 밖으로 던지지 않는 대신 이 콜백·<see cref="LastSaveError"/>로 알린다.</summary>
    public event Action<Exception>? SaveFailed;

    /// <summary>마지막 저장 실패 원인(성공하면 null).</summary>
    public Exception? LastSaveError { get; private set; }

    /// <summary>설정 로드. 파일이 없거나 손상되면 기본값을 쓰고 손상 파일은 .bad로 보관한다.</summary>
    public AppSettings Load()
    {
        lock (_gate)
        {
            try
            {
                if (File.Exists(FilePath))
                {
                    string json = File.ReadAllText(FilePath);
                    AppSettings? s = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions);
                    Current = Sanitize(s ?? new AppSettings());
                    return Current;
                }
            }
            catch (Exception)
            {
                try
                {
                    File.Copy(FilePath, FilePath + ".bad", true);
                }
                catch (Exception)
                {
                    // 백업 실패는 무시
                }
            }
            Current = Sanitize(new AppSettings());
            return Current;
        }
    }

    /// <summary>설정을 저장한다. 성공하면 true, 실패하면 false를 돌려주고 <see cref="LastSaveError"/>와 <see cref="SaveFailed"/>로 알린다(예외를 던지지 않음).</summary>
    public bool Save()
    {
        Exception? failure = null;
        lock (_gate)
        {
            string? tmp = null;
            try
            {
                // LastSaveError 읽기·쓰기는 모두 이 lock 안에서 한다(동시 저장 시 성공/실패 결과가 뒤바뀌지 않게).
                LastSaveError = null;
                string dir = Path.GetDirectoryName(FilePath)!;
                Directory.CreateDirectory(dir);
                // 고정 settings.json.tmp를 쓰면 동시에 저장하는 두 호출이 서로의 임시 파일을 지우거나 반쯤 쓴 파일을 옮길 수 있다.
                // 프로세스 ID·GUID가 들어간 고유 임시 파일(.quad-settings-*.tmp)에 쓰고 원자적으로 교체한다.
                tmp = TempFileCleanup.NewTempPath(dir, TempFileCleanup.SettingsTag);
                File.WriteAllText(tmp, JsonSerializer.Serialize(Current, JsonOptions));
                File.Move(tmp, FilePath, true);
                return true;
            }
            catch (Exception ex)
            {
                // 설정 저장 실패로 앱이 종료되면 안 되므로 예외는 삼키되, LastSaveError·SaveFailed로 노출한다.
                LastSaveError = ex;
                failure = ex;
                if (tmp != null)
                {
                    try
                    {
                        if (File.Exists(tmp)) File.Delete(tmp);
                    }
                    catch (Exception)
                    {
                        // 정리 실패가 원래 저장 오류를 가리지 않게 한다(오래된 임시 파일은 시작 시 정리된다).
                    }
                }
            }
        }
        // 이벤트는 lock 밖에서 부른다(구독자가 다시 Save를 불러도 막히지 않게).
        try { SaveFailed?.Invoke(failure!); } catch (Exception) { }
        return false;
    }

    /// <summary>모든 설정을 기본값으로 되돌리고 저장한다.</summary>
    public AppSettings Reset()
    {
        lock (_gate)
        {
            Current = Sanitize(new AppSettings());
        }
        Save();
        return Current;
    }

    public static AppSettings Sanitize(AppSettings s)
    {
        s.Panels ??= new();
        while (s.Panels.Count < 4) s.Panels.Add(new PanelSettings());
        if (s.Panels.Count > 4) s.Panels.RemoveRange(4, s.Panels.Count - 4);
        for (int i = 0; i < s.Panels.Count; i++)
        {
            s.Panels[i] ??= new PanelSettings();
            if (!Enum.IsDefined(typeof(SortField), s.Panels[i].SortField) || s.Panels[i].SortField == SortField.Path)
                s.Panels[i].SortField = SortField.Name;
        }
        s.Favorites ??= new();
        s.Favorites.RemoveAll(f => f == null || string.IsNullOrWhiteSpace(f.Path));
        s.ColumnRatio = Clamp(s.ColumnRatio, 0.1, 0.9, 0.5);
        s.RowRatio = Clamp(s.RowRatio, 0.1, 0.9, 0.5);
        s.TreeWidth = Clamp(s.TreeWidth, 120, 800, AppSettings.DefaultTreeWidth);
        s.WindowWidth = Clamp(s.WindowWidth, 480, 20000, 1280);
        s.WindowHeight = Clamp(s.WindowHeight, 320, 20000, 800);
        if (s.ActivePanel < 0 || s.ActivePanel > 3) s.ActivePanel = 0;
        return s;
    }

    private static double Clamp(double v, double min, double max, double fallback)
    {
        if (double.IsNaN(v) || double.IsInfinity(v)) return fallback;
        return Math.Min(max, Math.Max(min, v));
    }
}
