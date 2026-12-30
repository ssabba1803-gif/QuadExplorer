namespace QuadExplorer.Models;

public enum SortField
{
    Name = 0,
    Type = 1,
    Size = 2,
    Modified = 3,
    Path = 4,
}

public enum IndexStatus
{
    Preparing,
    InitialIndexing,
    Ready,
    Updating,
    DriveNotConnected,
    Error,
}

public static class IndexStatusText
{
    public static string ToKorean(IndexStatus status) => status switch
    {
        IndexStatus.Preparing => "색인 준비 중",
        IndexStatus.InitialIndexing => "최초 색인 중",
        IndexStatus.Ready => "색인 완료",
        IndexStatus.Updating => "변경 사항 업데이트 중",
        IndexStatus.DriveNotConnected => "D드라이브 연결 안 됨",
        IndexStatus.Error => "색인 오류",
        _ => string.Empty,
    };
}

public enum ChangeKind
{
    CreatedOrChanged,
    Deleted,
    Renamed,
}

/// <summary>파일 시스템 변경 한 건(USN 저널 또는 FileSystemWatcher에서 생성).</summary>
public readonly record struct ChangeEvent(ChangeKind Kind, string Path, string? OldPath = null);

/// <summary>파일 목록에서 글꼴 문자 대신 전용 벡터 아이콘으로 그리는 파일 종류.</summary>
public enum FileIconKind
{
    Default = 0,
    Excel,
    PowerPoint,
}
