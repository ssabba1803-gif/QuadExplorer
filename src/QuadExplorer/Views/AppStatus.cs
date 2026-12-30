using System;

namespace QuadExplorer.Views;

/// <summary>상단 상태 영역에 잠깐 보여줄 안내 메시지(예: F8 등록 실패, 트리 오류).</summary>
public static class AppStatus
{
    public static event Action<string>? MessagePosted;

    public static void Show(string message) => MessagePosted?.Invoke(message);
}
