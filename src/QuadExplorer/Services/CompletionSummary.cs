using System;
using System.Globalization;
using System.Text;

namespace QuadExplorer.Services;

/// <summary>작업 완료 뒤 3초 동안 보여 주는 한 줄 요약(예: "복사 12개 · 실패 0 · 3.2초").</summary>
public static class CompletionSummary
{
    public static string Format(OperationRequest request, OperationResult result, TimeSpan elapsed)
    {
        var sb = new StringBuilder(64);
        sb.Append(request.Title).Append(' ').Append(result.CompletedItems).Append("개");
        sb.Append(" · 실패 ").Append(result.Errors.Count);
        if (result.SkippedItems > 0) sb.Append(" · 건너뜀 ").Append(result.SkippedItems);
        if (result.Cancelled) sb.Append(" · 취소됨");
        sb.Append(" · ").Append(FormatElapsed(elapsed));
        return sb.ToString();
    }

    public static string FormatElapsed(TimeSpan elapsed)
    {
        if (elapsed < TimeSpan.Zero) elapsed = TimeSpan.Zero;
        if (elapsed.TotalMinutes >= 1)
            return $"{(int)elapsed.TotalMinutes}분 {elapsed.Seconds}초";
        return elapsed.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture) + "초";
    }
}
