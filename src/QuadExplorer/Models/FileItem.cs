using System;
using System.ComponentModel;
using System.IO;

namespace QuadExplorer.Models;

/// <summary>폴더 비교 시 각 행의 상태.</summary>
public enum CompareStatus
{
    None = 0,
    Same,
    LeftOnly,
    RightOnly,
    /// <summary>다름: 이 쪽이 더 최신(또는 날짜가 같고 내용/크기만 다름).</summary>
    DifferentNewer,
    /// <summary>다름: 반대쪽이 더 최신.</summary>
    DifferentOlder,
    /// <summary>다름(어느 쪽이 최신인지 의미 없음, 예: 폴더 하위 차이).</summary>
    Different,
    /// <summary>계산 중.</summary>
    Pending,
    /// <summary>범위 초과 등으로 확인하지 못함.</summary>
    Unknown,
}

/// <summary>
/// 파일 목록 한 행. 가볍게 유지한다(썸네일·아이콘 이미지 없음).
/// 비교 상태와 드롭 대상 표시만 변경 알림을 낸다.
/// </summary>
public sealed class FileItem : INotifyPropertyChanged
{
    public FileItem(string name, string fullPath, bool isDirectory, long? size, DateTime? modified, bool isReparsePoint = false)
    {
        Name = name;
        FullPath = fullPath;
        IsDirectory = isDirectory;
        Size = isDirectory ? null : size;
        Modified = modified;
        IsReparsePoint = isReparsePoint;
        Extension = isDirectory ? string.Empty : System.IO.Path.GetExtension(name);
    }

    private FileItem()
    {
        Name = string.Empty;
        FullPath = string.Empty;
        Extension = string.Empty;
        IsPlaceholder = true;
    }

    /// <summary>폴더 비교에서 한쪽에만 있는 항목의 자리를 맞추는 빈 행.</summary>
    public static FileItem CreatePlaceholder(string nameForSorting)
    {
        return new FileItem { SortKeyName = nameForSorting };
    }

    public string Name { get; }
    public string FullPath { get; }
    public bool IsDirectory { get; }
    public bool IsReparsePoint { get; }
    public long? Size { get; }
    public DateTime? Modified { get; }
    public string Extension { get; }
    public bool IsPlaceholder { get; }
    internal string? SortKeyName { get; private set; }

    /// <summary>검색 결과 모드에서 표시할 상위 폴더 경로.</summary>
    public string ParentPath => IsPlaceholder ? string.Empty : (System.IO.Path.GetDirectoryName(FullPath) ?? FullPath);

    public string TypeName => IsPlaceholder ? string.Empty : GetTypeName(IsDirectory, Extension);

    public string SizeText => IsPlaceholder || IsDirectory || Size is null ? string.Empty : FormatSizeKb(Size.Value);

    public string ModifiedText => Modified is null ? string.Empty : Modified.Value.ToString("yyyy-MM-dd HH:mm");

    /// <summary>아이콘 글꼴(Segoe Fluent Icons / Segoe MDL2 Assets) 문자.</summary>
    public string Glyph => IsPlaceholder ? string.Empty : IsDirectory ? (IsReparsePoint ? "\uE71B" : "\uE8B7") : "\uE7C3";

    /// <summary>전용 벡터 아이콘으로 그릴 파일 종류(엑셀·파워포인트). 폴더·빈 행은 기본 글꼴 아이콘.</summary>
    public FileIconKind IconKind => IsPlaceholder || IsDirectory ? FileIconKind.Default : GetIconKind(Extension);

    /// <summary>확장자로 엑셀·파워포인트 파일을 구분한다(대소문자 무시).</summary>
    public static FileIconKind GetIconKind(string? extension)
    {
        switch ((extension ?? string.Empty).Trim().ToLowerInvariant())
        {
            case ".xls":
            case ".xlsx":
            case ".xlsm":
            case ".xlsb":
            case ".xlt":
            case ".xltx":
            case ".xltm":
            case ".csv":
                return FileIconKind.Excel;
            case ".ppt":
            case ".pptx":
            case ".pptm":
            case ".pps":
            case ".ppsx":
            case ".ppsm":
            case ".pot":
            case ".potx":
            case ".potm":
                return FileIconKind.PowerPoint;
            default:
                return FileIconKind.Default;
        }
    }

    private CompareStatus _compareStatus;
    public CompareStatus CompareStatus
    {
        get => _compareStatus;
        set
        {
            if (_compareStatus == value) return;
            _compareStatus = value;
            OnPropertyChanged(nameof(CompareStatus));
            OnPropertyChanged(nameof(CompareText));
        }
    }

    public string CompareText => _compareStatus switch
    {
        CompareStatus.Same => "같음",
        CompareStatus.LeftOnly => "왼쪽만",
        CompareStatus.RightOnly => "오른쪽만",
        CompareStatus.DifferentNewer => "다름 (최신)",
        CompareStatus.DifferentOlder => "다름",
        CompareStatus.Different => "다름",
        CompareStatus.Pending => "비교 중…",
        CompareStatus.Unknown => "확인 불가",
        _ => string.Empty,
    };

    private bool _isDropTarget;
    public bool IsDropTarget
    {
        get => _isDropTarget;
        set
        {
            if (_isDropTarget == value) return;
            _isDropTarget = value;
            OnPropertyChanged(nameof(IsDropTarget));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    public static string GetTypeName(bool isDirectory, string extension)
    {
        if (isDirectory) return "파일 폴더";
        if (string.IsNullOrEmpty(extension) || extension == ".") return "파일";
        return extension.TrimStart('.').ToUpperInvariant() + " 파일";
    }

    /// <summary>Windows 탐색기 상세 보기처럼 KB 단위(올림)로 표시한다.</summary>
    public static string FormatSizeKb(long bytes)
    {
        if (bytes <= 0) return "0 KB";
        long kb = (bytes + 1023) / 1024;
        return kb.ToString("N0") + " KB";
    }

    /// <summary>사람이 읽기 쉬운 크기(B/KB/MB/GB/TB).</summary>
    public static string FormatSizeHuman(long bytes)
    {
        string[] units = { "B", "KB", "MB", "GB", "TB" };
        double value = bytes;
        int unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }
        return unit == 0 ? $"{bytes:N0} B" : $"{value:0.##} {units[unit]}";
    }

    public override string ToString() => FullPath;
}
