using System;
using System.IO;
using QuadExplorer.Services;

namespace QuadExplorer;

/// <summary>
/// 테스트 프로필(--test-profile)에서만 쓰는 진단 기록(debug.log). 일반 실행에서는 아무것도 하지 않는다.
/// UI 자동화 테스트가 실패했을 때 앱 안에서 무슨 일이 있었는지(드래그, 단축키 등) 보기 위한 것이다.
/// </summary>
public static class AppDebug
{
    private static readonly object Gate = new();

    /// <summary>테스트 프로필에서만: 메시지와 함께 관리 힙·개인 바이트·작업 집합을 기록한다.</summary>
    public static void LogMemory(string message)
    {
        if (!AppOptions.Current.IsTestProfile) return;
        try
        {
            using var p = System.Diagnostics.Process.GetCurrentProcess();
            Log($"{message} | managed={GC.GetTotalMemory(false) / 1048576} MB private={p.PrivateMemorySize64 / 1048576} MB ws={p.WorkingSet64 / 1048576} MB");
        }
        catch (Exception)
        {
        }
    }

    public static void Log(string message)
    {
        if (!AppOptions.Current.IsTestProfile) return;
        try
        {
            lock (Gate)
            {
                File.AppendAllText(Path.Combine(SettingsService.AppDataDirectory, "debug.log"), $"[{DateTime.Now:HH:mm:ss.fff}] {message}\r\n");
            }
        }
        catch (Exception)
        {
        }
    }
}
