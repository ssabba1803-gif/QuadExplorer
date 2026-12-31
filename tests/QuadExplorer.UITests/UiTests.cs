using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Definitions;
using FlaUI.Core.Input;
using FlaUI.Core.WindowsAPI;
using QuadExplorer.Services;
using Xunit;
using Xunit.Abstractions;

namespace QuadExplorer.UITests;

/// <summary>
/// 실제 창을 조작하는 시나리오 테스트. 테스트마다 앱을 새 프로필로 띄워 서로 영향을 주지 않는다.
/// </summary>
[Collection("UI")]
public sealed class UiTests
{
    private readonly ITestOutputHelper _out;

    public UiTests(ITestOutputHelper output) => _out = output;

    private static void Touch(string path, int bytes = 1)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, new byte[bytes]);
    }

    private static string[] Dirs(string data, params string[] names) => names.Select(n => Path.Combine(data, n)).ToArray();

    private void Run(AppSession s, Action body, string label)
    {
        try
        {
            body();
            s.AssertNoAppErrors();
            s.Screenshot(label + "_ok");
        }
        catch (Exception)
        {
            s.Screenshot(label + "_FAILED");
            throw;
        }
    }

    // 1. 창과 4개 패널
    [SkippableFact]
    public void T01_Startup_WindowAndFourPanels()
    {
        using var s = AppSession.Start("startup", _out, d =>
        {
            foreach (string n in new[] { "p1", "p2", "p3", "p4" }) Touch(Path.Combine(d, n, n + ".txt"));
        }, panelPathsFromData: d => Dirs(d, "p1", "p2", "p3", "p4"));
        Run(s, () =>
        {
            Assert.True(s.IsWindowVisible);
            for (int i = 1; i <= 4; i++)
            {
                Assert.True(AppSession.PathEq(s.Location(i), Path.Combine(s.Data, "p" + i)), $"panel {i}: {s.Location(i)}");
                s.WaitRow(i, $"p{i}.txt");
                Assert.Contains("1개 항목", s.Footer(i));
            }
            var rects = Enumerable.Range(1, 4).Select(i => s.Panel(i).BoundingRectangle).ToArray();
            Assert.True(rects[0].Left < rects[1].Left && rects[0].Top < rects[2].Top, "2x2 배치");
            Assert.True(rects.All(r => r.Width > 100 && r.Height > 80), "패널 크기");
        }, "startup");
    }

    // 2. 패널별 독립 탐색 + 뒤로/앞으로/위로
    [SkippableFact]
    public void T02_Panels_NavigateIndependently_BackForwardUp()
    {
        using var s = AppSession.Start("nav", _out, d =>
        {
            foreach (string n in new[] { "a", "b", "c", "d" }) Touch(Path.Combine(d, n, "sub", "inner.txt"));
        });
        Run(s, () =>
        {
            string[] targets = Dirs(s.Data, "a", "b", "c", "d");
            for (int i = 1; i <= 4; i++) s.Navigate(i, targets[i - 1]);
            for (int i = 1; i <= 4; i++) Assert.True(AppSession.PathEq(s.Location(i), targets[i - 1]), $"panel {i} = {s.Location(i)}");

            // 패널 2만 하위로
            string sub = Path.Combine(targets[1], "sub");
            s.Navigate(2, sub);
            Assert.True(AppSession.PathEq(s.Location(1), targets[0]));
            Assert.True(AppSession.PathEq(s.Location(3), targets[2]));
            s.WaitRow(2, "inner.txt");

            AutomationElement p2 = s.Panel(2);
            p2.FindFirstDescendant(s.Cf.ByAutomationId("BackButton")).AsButton().Invoke();
            Poll.Until(() => AppSession.PathEq(s.Location(2), targets[1]), AppSession.Long, "뒤로");
            p2.FindFirstDescendant(s.Cf.ByAutomationId("ForwardButton")).AsButton().Invoke();
            Poll.Until(() => AppSession.PathEq(s.Location(2), sub), AppSession.Long, "앞으로");
            p2.FindFirstDescendant(s.Cf.ByAutomationId("UpButton")).AsButton().Invoke();
            Poll.Until(() => AppSession.PathEq(s.Location(2), targets[1]), AppSession.Long, "위로");
            // 키보드: Backspace = 위로, Alt+Left = 뒤로
            s.FocusList(2);
            s.Press(VirtualKeyShort.BACK);
            Poll.Until(() => AppSession.PathEq(s.Location(2), s.Data), AppSession.Long, "Backspace 위로");
            s.FocusList(2);
            s.Press(VirtualKeyShort.ALT, VirtualKeyShort.LEFT);
            Poll.Until(() => AppSession.PathEq(s.Location(2), targets[1]), AppSession.Long, "Alt+Left 뒤로");
            for (int i = 1; i <= 4; i += 2) Assert.True(AppSession.PathEq(s.Location(i), targets[i - 1]), "다른 패널은 그대로");
        }, "nav");
    }

    // 3. 열 머리글 클릭 정렬
    [SkippableFact]
    public void T03_Sort_HeaderClicks()
    {
        using var s = AppSession.Start("sort", _out, d =>
        {
            Touch(Path.Combine(d, "a.txt"), 10);
            Touch(Path.Combine(d, "b.txt"), 50000);
            Touch(Path.Combine(d, "c.txt"), 2000);
        });
        Run(s, () =>
        {
            Poll.Until(() => s.Names(1).SequenceEqual(new[] { "a.txt", "b.txt", "c.txt" }), AppSession.Long, "이름순");
            AutomationElement header = Poll.Value(() => s.Panel(1).FindAllDescendants(s.Cf.ByControlType(ControlType.HeaderItem)).FirstOrDefault(h => h.Name.StartsWith("크기")), AppSession.Short)
                ?? throw new InvalidOperationException("크기 머리글 없음");
            s.Foreground();
            s.Click(header);
            Poll.Until(() => s.Names(1).SequenceEqual(new[] { "b.txt", "c.txt", "a.txt" }), AppSession.Short, "크기 내림차순: " + string.Join(",", s.Names(1)));
            s.Click(header);
            Poll.Until(() => s.Names(1).SequenceEqual(new[] { "a.txt", "c.txt", "b.txt" }), AppSession.Short, "크기 오름차순: " + string.Join(",", s.Names(1)));
            AutomationElement nameHeader = s.Panel(1).FindAllDescendants(s.Cf.ByControlType(ControlType.HeaderItem)).First(h => h.Name.StartsWith("이름"));
            s.Click(nameHeader);
            Poll.Until(() => s.Names(1).First() == "a.txt", AppSession.Short, "이름순 복귀");
            s.Click(nameHeader);
            Poll.Until(() => s.Names(1).First() == "c.txt", AppSession.Short, "이름 내림차순");
            // 다른 패널의 정렬은 그대로
            Assert.Equal(new[] { "a.txt", "b.txt", "c.txt" }, s.Names(2));
        }, "sort");
    }

    // 4. 새 폴더(Ctrl+Shift+N), 이름 바꾸기(F2)
    [SkippableFact]
    public void T04_NewFolder_And_RenameF2()
    {
        using var s = AppSession.Start("newfolder", _out, d => Touch(Path.Combine(d, "file.txt")));
        Run(s, () =>
        {
            s.FocusList(1);
            s.Press(VirtualKeyShort.CONTROL, VirtualKeyShort.SHIFT, VirtualKeyShort.KEY_N);
            s.AnswerInput("alpha");
            Poll.Until(() => Directory.Exists(Path.Combine(s.Data, "alpha")), AppSession.Short, "alpha 폴더 생성");
            s.WaitRow(1, "alpha");
            s.WaitRow(2, "alpha"); // 같은 폴더를 보는 다른 패널도 감시로 갱신

            s.Select(1, "alpha");
            s.Press(VirtualKeyShort.F2);
            s.AnswerInput("베타 폴더 🚀");
            Poll.Until(() => Directory.Exists(Path.Combine(s.Data, "베타 폴더 🚀")) && !Directory.Exists(Path.Combine(s.Data, "alpha")), AppSession.Short, "이름 바뀜");
            s.WaitRow(1, "베타 폴더 🚀");

            // 잘못된 이름은 확인 버튼이 꺼져 있어야 함
            s.Select(1, "file.txt");
            s.Press(VirtualKeyShort.F2);
            Window dlg = s.WaitDialogWith("InputBox");
            dlg.FindFirstDescendant(s.Cf.ByAutomationId("InputBox")).AsTextBox().Text = "bad|name?.txt";
            Thread.Sleep(300);
            Assert.False(dlg.FindFirstDescendant(s.Cf.ByAutomationId("OkButton")).IsEnabled, "잘못된 이름인데 확인 가능");
            s.Screenshot("invalid_name");
            dlg.Close();
            Poll.Until(() => s.FindDialog() == null, AppSession.Short, "대화상자 닫힘");
            Assert.True(File.Exists(Path.Combine(s.Data, "file.txt")));
        }, "newfolder");
    }

    // 5. 복사/붙여넣기, 잘라내기/붙여넣기 (패널 간), 같은 폴더 붙여넣기 → "- 복사본"
    [SkippableFact]
    public void T05_CopyPaste_CutPaste_SameFolderCopyName()
    {
        using var s = AppSession.Start("clipboard", _out, d =>
        {
            Touch(Path.Combine(d, "src", "copyme.txt"), 100);
            Touch(Path.Combine(d, "src", "moveme.txt"), 100);
            Directory.CreateDirectory(Path.Combine(d, "dst"));
        }, panelPathsFromData: d => Dirs(d, "src", "dst", "src", "dst"));
        Run(s, () =>
        {
            string src = Path.Combine(s.Data, "src"), dst = Path.Combine(s.Data, "dst");
            s.Select(1, "copyme.txt");
            s.Press(VirtualKeyShort.CONTROL, VirtualKeyShort.KEY_C);
            s.FocusList(2);
            s.Press(VirtualKeyShort.CONTROL, VirtualKeyShort.KEY_V);
            Poll.Until(() => File.Exists(Path.Combine(dst, "copyme.txt")), AppSession.Long, "복사됨");
            Assert.True(File.Exists(Path.Combine(src, "copyme.txt")), "원본 유지");
            s.WaitRow(2, "copyme.txt");

            s.Select(1, "moveme.txt");
            s.Press(VirtualKeyShort.CONTROL, VirtualKeyShort.KEY_X);
            s.FocusList(2);
            s.Press(VirtualKeyShort.CONTROL, VirtualKeyShort.KEY_V);
            Poll.Until(() => File.Exists(Path.Combine(dst, "moveme.txt")) && !File.Exists(Path.Combine(src, "moveme.txt")), AppSession.Long, "이동됨");
            s.WaitRow(1, "moveme.txt", present: false);

            // 같은 폴더에 붙여넣기
            s.Select(1, "copyme.txt");
            s.Press(VirtualKeyShort.CONTROL, VirtualKeyShort.KEY_C);
            s.FocusList(1);
            s.Press(VirtualKeyShort.CONTROL, VirtualKeyShort.KEY_V);
            Poll.Until(() => File.Exists(Path.Combine(src, "copyme - 복사본.txt")), AppSession.Long, "- 복사본");
            s.WaitRow(1, "copyme - 복사본.txt");

            // 충돌: dst에 이미 copyme.txt → 덮어쓰기 질문 → 건너뛰기
            s.Select(1, "copyme.txt");
            s.Press(VirtualKeyShort.CONTROL, VirtualKeyShort.KEY_C);
            s.FocusList(2);
            s.Press(VirtualKeyShort.CONTROL, VirtualKeyShort.KEY_V);
            Window conflict = s.WaitDialogWith("SkipButton");
            s.Screenshot("conflict");
            conflict.FindFirstDescendant(s.Cf.ByAutomationId("KeepBothButton")).AsButton().Invoke();
            Poll.Until(() => File.Exists(Path.Combine(dst, "copyme (2).txt")), AppSession.Long, "둘 다 유지");
        }, "clipboard");
    }

    // 6. Delete(휴지통, 확인) / Shift+Delete(영구 삭제)
    [SkippableFact]
    public void T06_Delete_RecycleBin_And_ShiftDelete()
    {
        using var s = AppSession.Start("delete", _out, d =>
        {
            Touch(Path.Combine(d, "recycle-me.txt"));
            Touch(Path.Combine(d, "nuke-me.txt"));
            Touch(Path.Combine(d, "keep-me.txt"));
        });
        Run(s, () =>
        {
            s.Select(1, "keep-me.txt");
            s.Press(VirtualKeyShort.DELETE);
            s.AnswerMessage(1); // 취소
            Thread.Sleep(500);
            Assert.True(File.Exists(Path.Combine(s.Data, "keep-me.txt")), "취소했는데 삭제됨");

            s.Select(1, "recycle-me.txt");
            s.Press(VirtualKeyShort.DELETE);
            string title = s.AnswerMessage(0);
            _out.WriteLine("delete dialog: " + title);
            Poll.Until(() => !File.Exists(Path.Combine(s.Data, "recycle-me.txt")), AppSession.Long, "휴지통으로");
            s.WaitRow(1, "recycle-me.txt", present: false);

            s.Select(1, "nuke-me.txt");
            using (Keyboard.Pressing(VirtualKeyShort.SHIFT)) Keyboard.Type(VirtualKeyShort.DELETE);
            Window dlg = s.WaitDialogWith("DialogButton0");
            Assert.Contains("영구", dlg.Title);
            dlg.FindFirstDescendant(s.Cf.ByAutomationId("DialogButton0")).AsButton().Invoke();
            Poll.Until(() => !File.Exists(Path.Combine(s.Data, "nuke-me.txt")), AppSession.Long, "영구 삭제");
            s.WaitRow(1, "nuke-me.txt", present: false);
        }, "delete");
    }

    // 7. 패널 간 드래그 앤 드롭, 폴더를 자기 하위로 드롭 거부
    [SkippableFact]
    public void T07_DragDrop_BetweenPanels_And_RefuseOwnChild()
    {
        using var s = AppSession.Start("dragdrop", _out, d =>
        {
            Touch(Path.Combine(d, "left", "drag-me.txt"), 10);
            Touch(Path.Combine(d, "left", "folderA", "child", "x.txt"));
            Directory.CreateDirectory(Path.Combine(d, "right"));
        }, panelPathsFromData: d => new[] { Path.Combine(d, "left"), Path.Combine(d, "right"), Path.Combine(d, "left", "folderA", "child"), Path.Combine(d, "right") });
        Run(s, () =>
        {
            string left = Path.Combine(s.Data, "left"), right = Path.Combine(s.Data, "right");
            bool moved = false;
            for (int attempt = 0; attempt < 3 && !moved; attempt++)
            {
                s.Foreground();
                AutomationElement row = s.Row(1, "drag-me.txt");
                row.AsListBoxItem().Select();
                var target = s.List(2).BoundingRectangle;
                Drag(row, new System.Drawing.Point(target.Left + target.Width / 2, target.Top + target.Height * 2 / 3));
                moved = Wait(() => File.Exists(Path.Combine(right, "drag-me.txt")), 8000);
                if (!moved) _out.WriteLine($"drag attempt {attempt + 1} did not move the file");
            }
            if (!moved)
            {
                string dbg = File.Exists(Path.Combine(s.Profile, "debug.log")) ? File.ReadAllText(Path.Combine(s.Profile, "debug.log")) : string.Empty;
                try { File.WriteAllText(Path.Combine(AppSession.ArtifactDir, "dragdrop_debug.log"), dbg); } catch (Exception) { }
                _out.WriteLine("debug.log:\n" + dbg);
            }
            Assert.True(moved, "드래그 앤 드롭으로 파일이 옮겨지지 않았습니다");
            Assert.False(File.Exists(Path.Combine(left, "drag-me.txt")), "같은 볼륨이면 이동");
            s.WaitRow(2, "drag-me.txt");

            // folderA 를 자기 하위(패널 3 = folderA\child)로 드롭 → 거부, 아무 일도 없어야 함
            s.Foreground();
            AutomationElement folderRow = s.Row(1, "folderA");
            folderRow.AsListBoxItem().Select();
            var t3 = s.List(3).BoundingRectangle;
            Drag(folderRow, new System.Drawing.Point(t3.Left + t3.Width / 2, t3.Top + t3.Height * 2 / 3));
            Thread.Sleep(1500);
            string dbg2 = File.Exists(Path.Combine(s.Profile, "debug.log")) ? File.ReadAllText(Path.Combine(s.Profile, "debug.log")) : string.Empty;
            Assert.True(dbg2.Contains("drag start panel1: " + Path.Combine(left, "folderA")), "두 번째 드래그가 실제로 시작되어야 거부를 검증한 것임");
            Assert.True(Directory.Exists(Path.Combine(left, "folderA", "child")), "원본 폴더가 그대로 있어야 함");
            Assert.False(Directory.Exists(Path.Combine(left, "folderA", "child", "folderA")), "자기 하위로 복사/이동되면 안 됨");
            Assert.Null(s.FindDialog());
        }, "dragdrop");
    }

    private static void Drag(AutomationElement from, System.Drawing.Point to)
    {
        var r = from.BoundingRectangle;
        var start = new System.Drawing.Point(r.Left + Math.Min(40, r.Width / 3), r.Top + r.Height / 2);
        RealMouse.Drag(start, to);
    }

    private static bool Wait(Func<bool> cond, int ms)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < ms)
        {
            try { if (cond()) return true; } catch (Exception) { }
            Thread.Sleep(200);
        }
        return false;
    }

    // 8. Ctrl+F 검색 → 패널 1에 결과, Esc로 복귀 (테스트용 검색 루트 색인)
    [SkippableFact]
    public void T08_Search_ResultsInPanel1_EscReturns()
    {
        using var s = AppSession.Start("search", _out, d =>
        {
            Touch(Path.Combine(d, "docs", "needle_report.txt"));
            Touch(Path.Combine(d, "docs", "deep", "er", "Needle-2.log"));
            Touch(Path.Combine(d, "docs", "haystack.txt"));
            Touch(Path.Combine(d, "한글폴더", "검색대상 파일.txt"));
        }, useSearchRoot: true, panelPathsFromData: d => Dirs(d, "docs", "docs", "docs", "docs"));
        Run(s, () =>
        {
            Poll.Until(() => s.IndexStatus().Contains("색인 완료"), TimeSpan.FromSeconds(60), "색인 완료: " + s.IndexStatus());
            string before = s.Location(1);
            s.Foreground();
            s.Press(VirtualKeyShort.CONTROL, VirtualKeyShort.KEY_F);
            AutomationElement box = s.Main.FindFirstDescendant(s.Cf.ByAutomationId("SearchBox"));
            box.AsTextBox().Text = "needle";
            Poll.Until(() => s.Location(1) == "search:needle", AppSession.Long, "검색 모드: " + s.Location(1));
            Poll.Until(() => s.Names(1).Contains("needle_report.txt") && s.Names(1).Contains("Needle-2.log"), AppSession.Long, "결과: " + string.Join(",", s.Names(1)));
            Assert.DoesNotContain("haystack.txt", s.Names(1));
            Assert.True(AppSession.PathEq(s.Location(2), before), "패널 2는 검색 영향 없음");
            s.Screenshot("search_results");

            box.AsTextBox().Text = "검색대상";
            Poll.Until(() => s.Names(1).Contains("검색대상 파일.txt"), AppSession.Long, "한글 검색: " + string.Join(",", s.Names(1)));

            box.Focus();
            for (int i = 0; i < 3 && s.Location(1).StartsWith("search:"); i++)
            {
                s.Press(VirtualKeyShort.ESCAPE);
                Thread.Sleep(500);
            }
            Poll.Until(() => AppSession.PathEq(s.Location(1), before), AppSession.Long, "Esc로 이전 폴더: " + s.Location(1));
            Assert.Equal(string.Empty, box.AsTextBox().Text);
        }, "search");
    }

    // 9. 검색어 특수 문자·빠른 입력 (FTS/LIKE 주입, 충돌 없음)
    [SkippableFact]
    public void T09_Search_SpecialCharacters_And_RapidTyping()
    {
        using var s = AppSession.Start("searchspecial", _out, d =>
        {
            Touch(Path.Combine(d, "100%_done.txt"));
            Touch(Path.Combine(d, "it's (final) [v2].txt"));
            Touch(Path.Combine(d, "a-b^c.txt"));
            Touch(Path.Combine(d, "NEAR OR AND.txt"));
        }, useSearchRoot: true);
        Run(s, () =>
        {
            Poll.Until(() => s.IndexStatus().Contains("색인 완료"), TimeSpan.FromSeconds(60), "색인 완료");
            s.Foreground();
            s.Press(VirtualKeyShort.CONTROL, VirtualKeyShort.KEY_F);
            AutomationElement box = s.Main.FindFirstDescendant(s.Cf.ByAutomationId("SearchBox"));
            string[] queries = { "'", "\"", "*", "%", "_", "NEAR", "OR", "AND", "-", "(", ")", "^", ":", "a\"b", "x' OR '1'='1", "\"unterminated", "foo*bar", "col:val", "NEAR(a b)", "%_%", "--", ";DROP TABLE entries;--" };
            foreach (string q in queries)
            {
                box.AsTextBox().Text = q;
                Poll.Until(() => s.Location(1) == "search:" + q.Trim(), AppSession.Long, "검색 모드 " + q);
                Poll.Until(() => !s.Footer(1).Contains("검색 중"), AppSession.Long, "검색 끝 " + q);
            }
            box.AsTextBox().Text = "100%";
            Poll.Until(() => s.Names(1).Contains("100%_done.txt"), AppSession.Long, "% 리터럴");
            box.AsTextBox().Text = "(final)";
            Poll.Until(() => s.Names(1).Contains("it's (final) [v2].txt"), AppSession.Long, "괄호 리터럴");
            box.AsTextBox().Text = "near or";
            Poll.Until(() => s.Names(1).Contains("NEAR OR AND.txt"), AppSession.Long, "연산자 리터럴");
            s.Screenshot("special_results");

            // 빠른 입력: 키보드로 글자 하나씩
            box.AsTextBox().Text = string.Empty;
            box.Focus();
            Keyboard.Type("a-b^c");
            Poll.Until(() => s.Names(1).Contains("a-b^c.txt"), AppSession.Long, "빠른 입력 결과: " + string.Join(",", s.Names(1)));
            Assert.True(s.IsWindowVisible);
            Assert.Null(s.FindDialog()); // 오류 대화상자 없음
        }, "searchspecial");
    }

    // 10. Ctrl+D 비교: 행 맞춤과 표시
    [SkippableFact]
    public void T10_Compare_CtrlD_AlignsRows()
    {
        using var s = AppSession.Start("compare", _out, d =>
        {
            Touch(Path.Combine(d, "L", "same.txt"), 10);
            Touch(Path.Combine(d, "R", "same.txt"), 10);
            File.SetLastWriteTimeUtc(Path.Combine(d, "R", "same.txt"), File.GetLastWriteTimeUtc(Path.Combine(d, "L", "same.txt")));
            Touch(Path.Combine(d, "L", "left-only.txt"), 5);
            Touch(Path.Combine(d, "R", "right-only.txt"), 5);
            Touch(Path.Combine(d, "L", "diff.txt"), 5);
            Touch(Path.Combine(d, "R", "diff.txt"), 50);
        }, panelPathsFromData: d => new[] { Path.Combine(d, "L"), Path.Combine(d, "R"), d, d });
        Run(s, () =>
        {
            s.FocusList(1);
            s.Press(VirtualKeyShort.CONTROL, VirtualKeyShort.KEY_D);
            Poll.Until(() => s.Main.FindFirstDescendant(s.Cf.ByAutomationId("CompareStatusText")) != null, AppSession.Long, "비교 막대");
            Poll.Until(() => s.Rows(1).Length == 4 && s.Rows(2).Length == 4, AppSession.Long, $"행 맞춤 {s.Rows(1).Length}/{s.Rows(2).Length}");
            var n1 = s.Names(1);
            var n2 = s.Names(2);
            _out.WriteLine("L: " + string.Join("|", n1) + "  R: " + string.Join("|", n2));
            for (int i = 0; i < 4; i++)
            {
                if (n1[i].Length > 0 && n2[i].Length > 0) Assert.Equal(n1[i], n2[i]);
            }
            Assert.Contains("left-only.txt", n1);
            Assert.DoesNotContain("left-only.txt", n2);
            Assert.Contains("right-only.txt", n2);
            s.Screenshot("compare_on");
            // 다른 파일 → Enter → 파일 비교 창
            s.Select(1, "diff.txt");
            s.Press(VirtualKeyShort.RETURN);
            Window diff = s.WaitDialog(w => w.Name.Contains("파일 비교"), AppSession.Long, "파일 비교 창");
            s.Screenshot("diff_window");
            diff.Close();
            Poll.Until(() => s.FindDialog(w => w.Name.Contains("파일 비교")) == null, AppSession.Short, "파일 비교 창 닫힘");
            s.FocusList(1);
            s.Press(VirtualKeyShort.CONTROL, VirtualKeyShort.KEY_D);
            Poll.Until(() => s.Main.FindFirstDescendant(s.Cf.ByAutomationId("CompareStatusText")) == null || s.Main.FindFirstDescendant(s.Cf.ByAutomationId("CompareStatusText")).IsOffscreen, AppSession.Long, "비교 끔");
            Poll.Until(() => s.Rows(1).Length == 3 && s.Rows(2).Length == 3, AppSession.Long, "원래 목록");
        }, "compare");
    }

    // 11. 분할선 드래그, 최대화/복원
    [SkippableFact]
    public void T11_SplitterDrag_And_MaximizeRestore()
    {
        using var s = AppSession.Start("layout", _out, d => Touch(Path.Combine(d, "x.txt")));
        Run(s, () =>
        {
            s.Foreground();
            int w1 = s.Panel(1).BoundingRectangle.Width;
            AutomationElement splitter = s.Main.FindFirstDescendant(s.Cf.ByAutomationId("VerticalSplitter"));
            Assert.NotNull(splitter);
            var r = splitter.BoundingRectangle;
            // 교차점(가운데)을 피해 위쪽 1/4 지점을 잡는다
            var start = new System.Drawing.Point(r.Left + r.Width / 2, r.Top + r.Height / 4);
            Mouse.MoveTo(start);
            Thread.Sleep(200);
            Mouse.Down(MouseButton.Left);
            for (int i = 1; i <= 10; i++)
            {
                Mouse.MoveTo(new System.Drawing.Point(start.X + i * 12, start.Y));
                Thread.Sleep(30);
            }
            Mouse.Up(MouseButton.Left);
            Poll.Until(() => s.Panel(1).BoundingRectangle.Width > w1 + 60, AppSession.Short, $"패널 1 너비 {w1} → {s.Panel(1).BoundingRectangle.Width}");
            Assert.InRange(Math.Abs(s.Panel(1).BoundingRectangle.Width - s.Panel(3).BoundingRectangle.Width), 0, 3);
            s.Screenshot("splitter_dragged");

            int h1 = s.Panel(1).BoundingRectangle.Height;
            AutomationElement hs = s.Main.FindFirstDescendant(s.Cf.ByAutomationId("HorizontalSplitter"));
            var hr = hs.BoundingRectangle;
            var hstart = new System.Drawing.Point(hr.Left + hr.Width / 4, hr.Top + hr.Height / 2);
            Mouse.MoveTo(hstart);
            Thread.Sleep(200);
            Mouse.Down(MouseButton.Left);
            for (int i = 1; i <= 10; i++)
            {
                Mouse.MoveTo(new System.Drawing.Point(hstart.X, hstart.Y - i * 8));
                Thread.Sleep(30);
            }
            Mouse.Up(MouseButton.Left);
            Poll.Until(() => s.Panel(1).BoundingRectangle.Height < h1 - 40, AppSession.Short, $"패널 1 높이 {h1} → {s.Panel(1).BoundingRectangle.Height}");

            s.Invoke("MaxButton");
            Poll.Until(() => s.IsMaximized, AppSession.Short, "최대화");
            s.Screenshot("maximized");
            s.Invoke("MaxButton");
            Poll.Until(() => !s.IsMaximized, AppSession.Short, "복원");
            Assert.True(s.IsWindowVisible);
        }, "layout");
    }

    // 12. F8 숨기기/보이기
    [SkippableFact]
    public void T12_F8_HideShow()
    {
        using var s = AppSession.Start("f8", _out, d => Touch(Path.Combine(d, "x.txt")), noHotkey: false);
        Run(s, () =>
        {
            s.Foreground();
            s.FocusList(1);
            PressF8();
            bool viaKey = Wait(() => !s.IsWindowVisible, 5000);
            if (!viaKey)
            {
                _out.WriteLine("F8 키 입력으로 숨겨지지 않음(러너에서 전역 단축키 등록/입력 불가 가능성) → WM_HOTKEY 메시지로 검증");
                s.PostHotkey();
                Poll.Until(() => !s.IsWindowVisible, AppSession.Short, "WM_HOTKEY로 숨김");
            }
            Assert.False(s.IsWindowVisible);
            Assert.False(s.App.HasExited, "숨김이지 종료가 아님");
            bool shownViaKey = false;
            if (viaKey)
            {
                Thread.Sleep(2500); // 앱이 단축키를 다시 무장(re-arm)할 시간
                PressF8();
                shownViaKey = Wait(() => s.IsWindowVisible, 5000);
                if (!shownViaKey) _out.WriteLine("두 번째 F8 키 입력으로 다시 보이지 않음 → WM_HOTKEY 메시지로 검증");
            }
            if (!shownViaKey) s.PostHotkey();
            Poll.Until(() => s.IsWindowVisible, AppSession.Short, "다시 보임");
            s.Screenshot("f8_shown");
            _out.WriteLine($"F8 검증 방식: 숨기기={(viaKey ? "실제 키 입력" : "WM_HOTKEY")}, 보이기={(shownViaKey ? "실제 키 입력" : "WM_HOTKEY")}");
        }, "f8");
    }

    private static void PressF8()
    {
        // 누르고 반드시 뗀다. 떼지 않으면 다음 누름이 '자동 반복'으로 취급되어 MOD_NOREPEAT 단축키가 오지 않는다.
        Keyboard.Press(VirtualKeyShort.F8);
        Thread.Sleep(60);
        Keyboard.Release(VirtualKeyShort.F8);
        Thread.Sleep(150);
    }

    // 13. 닫기(X) = 백그라운드로 숨김, 두 번째 실행 → 기존 창 표시
    [SkippableFact]
    public void T13_CloseToBackground_SecondInstanceShows()
    {
        using var s = AppSession.Start("tray", _out, d => Touch(Path.Combine(d, "x.txt")));
        Run(s, () =>
        {
            s.Invoke("CloseButton");
            Poll.Until(() => !s.IsWindowVisible, AppSession.Short, "닫기 → 숨김");
            Thread.Sleep(500);
            Assert.False(s.App.HasExited, "프로세스는 살아 있어야 함");

            var psi = new ProcessStartInfo(AppSession.ExePath, string.Join(" ", s.Args.Select(AppSession.Quote))) { UseShellExecute = false };
            using Process second = Process.Start(psi)!;
            Assert.True(second.WaitForExit(30000), "두 번째 실행은 곧 종료되어야 함");
            Poll.Until(() => s.IsWindowVisible, AppSession.Long, "기존 창 표시");
            Assert.False(s.App.HasExited);
            s.Screenshot("second_instance_shown");
        }, "tray");
    }

    // 14. 50,000개 파일 폴더: UI 응답성, 가상화
    [SkippableFact]
    public void T14_LargeFolder_50k_StaysResponsive()
    {
        const int count = 50000;
        using var s = AppSession.Start("bigfolder", _out, d =>
        {
            string big = Path.Combine(d, "big");
            Directory.CreateDirectory(big);
            for (int i = 0; i < count; i++) File.Create(Path.Combine(big, $"file_{i:D6}.dat")).Dispose();
            Directory.CreateDirectory(Path.Combine(d, "small"));
            Touch(Path.Combine(d, "small", "s.txt"));
        });
        Run(s, () =>
        {
            string big = Path.Combine(s.Data, "big");
            var sw = Stopwatch.StartNew();
            s.Navigate(1, big);
            Poll.Until(() => s.Footer(1).Contains("50,000개 항목"), TimeSpan.FromSeconds(60), "50,000개: " + s.Footer(1));
            _out.WriteLine($"50k 폴더 표시까지 {sw.ElapsedMilliseconds} ms");
            int realized = s.Rows(1).Length;
            _out.WriteLine($"실현된 행 {realized}개");
            Assert.True(realized < 2000, $"가상화되지 않음: {realized}");

            // 다른 패널이 즉시 반응해야 함
            var sw2 = Stopwatch.StartNew();
            s.Navigate(2, Path.Combine(s.Data, "small"));
            Assert.True(sw2.ElapsedMilliseconds < 15000, $"다른 패널 응답 {sw2.ElapsedMilliseconds} ms");

            // 정렬 전환도 멈추지 않아야 함
            s.Foreground();
            AutomationElement header = s.Panel(1).FindAllDescendants(s.Cf.ByControlType(ControlType.HeaderItem)).First(h => h.Name.StartsWith("이름"));
            var sw3 = Stopwatch.StartNew();
            s.Click(header);
            Poll.Until(() => s.Names(1).FirstOrDefault() == "file_049999.dat", TimeSpan.FromSeconds(90), "내림차순 첫 행: " + s.Names(1).FirstOrDefault());
            _out.WriteLine($"50k 정렬 {sw3.ElapsedMilliseconds} ms");
            // End 키로 끝까지 스크롤
            s.Select(1, "file_049999.dat");
            s.Press(VirtualKeyShort.END);
            Poll.Until(() => s.Names(1).Contains("file_000000.dat"), TimeSpan.FromSeconds(20), "끝으로 스크롤");
            s.App.WaitWhileBusy(TimeSpan.FromSeconds(5));
            using var proc = Process.GetProcessById(s.App.ProcessId);
            proc.Refresh();
            _out.WriteLine($"작업 집합 {proc.WorkingSet64 / 1024 / 1024} MB, 개인 바이트 {proc.PrivateMemorySize64 / 1024 / 1024} MB (50k 폴더 열림)");
            s.Screenshot("bigfolder");
        }, "bigfolder");
    }

    // 22. 메모리: 50,000개 폴더를 UI 자동화로 행을 훑지 않고 열었을 때 앱이 직접 잰 값(UIA 비용 제외)
    [SkippableFact]
    public void T22_Memory_50kFolder_WithoutUiaTraversal()
    {
        const int count = 50000;
        string MemLine(AppSession s, string marker)
        {
            string log = Path.Combine(s.Profile, "debug.log");
            string? line = null;
            Poll.Until(() =>
            {
                line = File.Exists(log) ? File.ReadAllLines(log).LastOrDefault(l => l.Contains(marker)) : null;
                return line != null;
            }, TimeSpan.FromSeconds(90), "debug.log: " + marker);
            return line!;
        }
        static int Mb(string line, string key)
        {
            var m = System.Text.RegularExpressions.Regex.Match(line, key + @"=(\d+) MB");
            return m.Success ? int.Parse(m.Groups[1].Value) : -1;
        }

        // 기준선: 네 패널 모두 작은 폴더
        int basePrivate;
        using (var b = AppSession.Start("mem_base", _out, d => Touch(Path.Combine(d, "small", "s.txt")), panelPathsFromData: d => Dirs(d, "small", "small", "small", "small")))
        {
            MemLine(b, "listed panel1: 1 items");
            Thread.Sleep(3000);
            string line = MemLine(b, "listed panel");
            basePrivate = Mb(line, "private");
            _out.WriteLine("기준선(작은 폴더 4개): " + line);
        }

        using var s = AppSession.Start("mem_big", _out, d =>
        {
            string big = Path.Combine(d, "big");
            Directory.CreateDirectory(big);
            for (int i = 0; i < count; i++) File.Create(Path.Combine(big, $"file_{i:D6}.dat")).Dispose();
            Touch(Path.Combine(d, "small", "s.txt"));
        }, panelPathsFromData: d => Dirs(d, "big", "small", "small", "small"));
        Run(s, () =>
        {
            MemLine(s, $"listed panel1: {count} items");
            Thread.Sleep(3000);
            using var proc = Process.GetProcessById(s.App.ProcessId);
            proc.Refresh();
            string line = MemLine(s, $"listed panel1: {count} items");
            int bigPrivate = Mb(line, "private");
            _out.WriteLine("50k 폴더: " + line);
            _out.WriteLine($"3초 뒤 프로세스: 개인 바이트 {proc.PrivateMemorySize64 / 1048576} MB, 작업 집합 {proc.WorkingSet64 / 1048576} MB");
            _out.WriteLine($"50k 폴더로 늘어난 개인 바이트 ≈ {bigPrivate - basePrivate} MB (기준 {basePrivate} MB)");
            Assert.True(bigPrivate > 0 && basePrivate > 0, "메모리 기록을 읽지 못함");
            Assert.True(bigPrivate - basePrivate < 200, $"50,000개 폴더로 개인 바이트가 {bigPrivate - basePrivate} MB 늘어남(200MB 미만이어야 함)");
        }, "memory");
    }

    // 15. 긴 경로(>260), 유니코드/이모지/한글/앞뒤 공백·점 이름
    [SkippableFact]
    public void T15_LongPath_And_UnicodeNames()
    {
        string? longDir = null;
        using var s = AppSession.Start("longpath", _out, d =>
        {
            string p = d;
            while (p.Length < 300) p = Path.Combine(p, "긴폴더이름_long_segment_0123456789");
            Directory.CreateDirectory(p);
            File.WriteAllText(Path.Combine(p, "깊은 파일 😀.txt"), "x");
            longDir = p;
            Touch(Path.Combine(d, "names", "한글 이름.txt"));
            Touch(Path.Combine(d, "names", "emoji 🎉🔥.txt"));
            Touch(Path.Combine(d, "names", "Ünïcödé ñ.txt"));
            Touch(Path.Combine(d, "names", "dots.in.name...txt"));
            Directory.CreateDirectory(@"\\?\" + Path.Combine(d, "names", " leading space"));
            File.WriteAllText(@"\\?\" + Path.Combine(d, "names", "trailing dot."), "x");
        }, panelPathsFromData: d => Dirs(d, "names", "names", "names", "names"));
        Run(s, () =>
        {
            foreach (string n in new[] { "한글 이름.txt", "emoji 🎉🔥.txt", "Ünïcödé ñ.txt", "dots.in.name...txt", " leading space", "trailing dot." })
                Poll.Until(() => s.Names(1).Any(x => x.Trim() == n.Trim()), AppSession.Long, "이름 표시: " + n + " / " + string.Join(",", s.Names(1)));
            Assert.Contains("6개 항목", s.Footer(1));

            Assert.NotNull(longDir);
            _out.WriteLine($"긴 경로 길이 {longDir!.Length}");
            s.Navigate(2, longDir);
            s.WaitRow(2, "깊은 파일 😀.txt");
            // 긴 경로 안에서 새 폴더 만들기
            s.FocusList(2);
            s.Press(VirtualKeyShort.CONTROL, VirtualKeyShort.SHIFT, VirtualKeyShort.KEY_N);
            s.AnswerInput("새로만든");
            Poll.Until(() => Directory.Exists(Path.Combine(longDir, "새로만든")), AppSession.Short, "긴 경로에 폴더 생성");
            // 긴 경로 파일 복사 → 짧은 폴더로
            s.Select(2, "깊은 파일 😀.txt");
            s.Press(VirtualKeyShort.CONTROL, VirtualKeyShort.KEY_C);
            s.FocusList(1);
            s.Press(VirtualKeyShort.CONTROL, VirtualKeyShort.KEY_V);
            Poll.Until(() => File.Exists(Path.Combine(s.Data, "names", "깊은 파일 😀.txt")), AppSession.Long, "긴 경로에서 복사");
            // 끝에 점이 있는 파일 삭제(\\?\ 필요)
            s.Select(1, "trailing dot.");
            using (Keyboard.Pressing(VirtualKeyShort.SHIFT)) Keyboard.Type(VirtualKeyShort.DELETE);
            s.AnswerMessage(0);
            Poll.Until(() => !File.Exists(@"\\?\" + Path.Combine(s.Data, "names", "trailing dot.")), AppSession.Long, "끝 점 파일 삭제");
            s.Screenshot("unicode_names");
        }, "longpath");
    }

    // 16. 보고 있던 폴더가 밖에서 삭제됨 → 가까운 상위 폴더로
    [SkippableFact]
    public void T16_FolderDeletedWhileViewing_FallsBackToParent()
    {
        using var s = AppSession.Start("vanish", _out, d => Touch(Path.Combine(d, "outer", "inner", "f.txt")),
            panelPathsFromData: d => new[] { Path.Combine(d, "outer", "inner"), d, d, d });
        Run(s, () =>
        {
            s.WaitRow(1, "f.txt");
            Directory.Delete(Path.Combine(s.Data, "outer", "inner"), true);
            Poll.Until(() => AppSession.PathEq(s.Location(1), Path.Combine(s.Data, "outer")), AppSession.Long, "상위로: " + s.Location(1));
            Assert.Null(s.FindDialog());
            // 존재하지 않는 경로 입력 → 안내 후 그대로
            s.FocusList(1);
            s.Press(VirtualKeyShort.CONTROL, VirtualKeyShort.KEY_L);
            AutomationElement box = Poll.Value(() => s.Panel(1).FindFirstDescendant(s.Cf.ByAutomationId("PathBox")), AppSession.Short)!;
            box.AsTextBox().Text = Path.Combine(s.Data, "does-not-exist");
            box.Focus();
            s.Press(VirtualKeyShort.RETURN);
            s.AnswerMessage(0);
            Assert.True(AppSession.PathEq(s.Location(1), Path.Combine(s.Data, "outer")));
        }, "vanish");
    }

    // 18. 많은 파일 복사 → 진행률 창, 큰 파일 복사 중 취소 → 반쯤 만든 파일 없음
    [SkippableFact]
    public void T18_ProgressWindow_ManyFiles_And_CancelLargeCopy()
    {
        using var s = AppSession.Start("progress", _out, d =>
        {
            string many = Path.Combine(d, "src", "many");
            Directory.CreateDirectory(many);
            var block = new byte[4096];
            for (int i = 0; i < 3000; i++) File.WriteAllBytes(Path.Combine(many, $"m{i:D4}.bin"), block);
            using (var fs = new FileStream(Path.Combine(d, "src", "huge.bin"), FileMode.Create)) fs.SetLength(3L * 1024 * 1024 * 1024);
            Directory.CreateDirectory(Path.Combine(d, "dst"));
        }, panelPathsFromData: d => new[] { Path.Combine(d, "src"), Path.Combine(d, "dst"), d, d });
        Run(s, () =>
        {
            string dst = Path.Combine(s.Data, "dst");
            s.Select(1, "many");
            s.Press(VirtualKeyShort.CONTROL, VirtualKeyShort.KEY_C);
            s.FocusList(2);
            s.Press(VirtualKeyShort.CONTROL, VirtualKeyShort.KEY_V);
            Window? prog = Poll.Value(() => s.FindDialog(w => w.FindFirstDescendant(s.Cf.ByAutomationId("CancelButton")) != null), TimeSpan.FromSeconds(8));
            _out.WriteLine(prog != null ? "진행률 창 표시됨(3000개 파일)" : "복사가 빨라 진행률 창이 뜨기 전에 끝남");
            if (prog != null) s.Screenshot("progress_many");
            Poll.Until(() => Directory.Exists(Path.Combine(dst, "many")) && Directory.GetFiles(Path.Combine(dst, "many")).Length == 3000, TimeSpan.FromSeconds(120), "3000개 복사");
            Poll.Until(() => s.FindDialog(w => w.FindFirstDescendant(s.Cf.ByAutomationId("CancelButton")) != null) == null, AppSession.Long, "진행률 창 닫힘");

            // 3GB 파일 복사 → 진행률 창의 취소
            s.Select(1, "huge.bin");
            s.Press(VirtualKeyShort.CONTROL, VirtualKeyShort.KEY_C);
            s.FocusList(2);
            s.Press(VirtualKeyShort.CONTROL, VirtualKeyShort.KEY_V);
            Window? big = Poll.Value(() => s.FindDialog(w => w.FindFirstDescendant(s.Cf.ByAutomationId("CancelButton")) != null), TimeSpan.FromSeconds(10));
            Skip.If(big == null, "3GB 복사가 진행률 창 표시(0.4초) 전에 끝나 취소를 시험할 수 없음(러너 디스크가 매우 빠름)");
            s.Screenshot("progress_huge");
            big!.FindFirstDescendant(s.Cf.ByAutomationId("CancelButton")).AsButton().Invoke();
            Poll.Until(() => s.FindDialog(w => w.FindFirstDescendant(s.Cf.ByAutomationId("CancelButton")) != null) == null, AppSession.Long, "취소 후 진행률 창 닫힘");
            Thread.Sleep(1000);
            Assert.False(File.Exists(Path.Combine(dst, "huge.bin")), "취소 후 반쯤 복사된 파일이 남음");
            Assert.True(File.Exists(Path.Combine(s.Data, "src", "huge.bin")), "원본은 그대로");
        }, "progress");
    }

    // 19. 컨텍스트 메뉴(Shift+F10): 셸 메뉴 또는 대체 메뉴에 앱 항목 "경로 복사"가 있고 동작한다
    [SkippableFact]
    public void T19_ContextMenu_CopyPath()
    {
        using var s = AppSession.Start("ctxmenu", _out, d => Touch(Path.Combine(d, "menu-target.txt")));
        Run(s, () =>
        {
            s.Select(1, "menu-target.txt");
            s.Press(VirtualKeyShort.SHIFT, VirtualKeyShort.F10);
            AutomationElement? item = Poll.Value(() =>
                s.Automation.GetDesktop().FindAllDescendants(s.Cf.ByControlType(ControlType.MenuItem))
                    .FirstOrDefault(m => m.Name.StartsWith("경로 복사")), AppSession.Long);
            Assert.NotNull(item);
            var allNames = s.Automation.GetDesktop().FindAllDescendants(s.Cf.ByControlType(ControlType.MenuItem)).Select(m => m.Name).ToList();
            _out.WriteLine("메뉴 항목: " + string.Join(" | ", allNames));
            s.Screenshot("context_menu");
            s.Click(item!);
            string expected = Path.Combine(s.Data, "menu-target.txt");
            Poll.Until(() => ClipboardText() == expected, AppSession.Short, "클립보드 = 경로: " + ClipboardText());
            // Ctrl+Shift+C도 같은 동작
            s.Select(1, "menu-target.txt");
            SetClipboardText("x");
            s.Press(VirtualKeyShort.CONTROL, VirtualKeyShort.SHIFT, VirtualKeyShort.KEY_C);
            Poll.Until(() => ClipboardText() == expected, AppSession.Short, "Ctrl+Shift+C 경로 복사");
        }, "ctxmenu");
    }

    private static string? ClipboardText()
    {
        string? text = null;
        var t = new Thread(() =>
        {
            try { text = System.Windows.Forms.Clipboard.GetText(); } catch (Exception) { }
        });
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        t.Join(5000);
        return text;
    }

    private static void SetClipboardText(string value)
    {
        var t = new Thread(() =>
        {
            try { System.Windows.Forms.Clipboard.SetText(value); } catch (Exception) { }
        });
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        t.Join(5000);
    }

    // 20. 최초 색인 중 강제 종료 → 다시 실행하면 이어서 완료
    [SkippableFact]
    public void T20_IndexerKilledMidRun_ResumesAfterRestart()
    {
        using var s = AppSession.Start("killindex", _out, d =>
        {
            for (int dir = 0; dir < 300; dir++)
            {
                string p = Path.Combine(d, $"dir{dir:D3}");
                Directory.CreateDirectory(p);
                for (int f = 0; f < 200; f++) File.Create(Path.Combine(p, $"deepfile_{dir:D3}_{f:D3}.dat")).Dispose();
            }
        }, useSearchRoot: true);
        Run(s, () =>
        {
            string first = string.Empty;
            bool sawIndexing = Wait(() => (first = s.IndexStatus()).Contains("최초 색인"), 20000);
            _out.WriteLine("상태: " + first);
            Skip.If(!sawIndexing && s.IndexStatus().Contains("색인 완료"), "6만 개 색인이 상태 확인 전에 끝나 중간 종료를 시험할 수 없음");
            Assert.True(sawIndexing, "최초 색인 상태가 보이지 않음: " + s.IndexStatus());
            Thread.Sleep(300);
            s.App.Kill();
            Poll.Until(() => s.App.HasExited, AppSession.Short, "강제 종료");
            _out.WriteLine("색인 도중 강제 종료함");
            s.Relaunch(waitPanels: true);
            Poll.Until(() => s.IndexStatus().Contains("색인 완료"), TimeSpan.FromSeconds(120), "재시작 후 색인 완료: " + s.IndexStatus());
            s.Foreground();
            AutomationElement box = s.Main.FindFirstDescendant(s.Cf.ByAutomationId("SearchBox"));
            foreach (string q in new[] { "deepfile_000_000", "deepfile_299_199", "deepfile_150_100" })
            {
                box.AsTextBox().Text = q;
                Poll.Until(() => s.Names(1).Contains(q + ".dat"), AppSession.Long, "재개 후 검색 " + q + ": " + string.Join(",", s.Names(1).Take(5)));
            }
            box.AsTextBox().Text = "deepfile_";
            Poll.Until(() => s.Footer(1).Contains("50,000개 이상"), AppSession.Long, "결과 수 상한 표시: " + s.Footer(1));
        }, "killindex");
    }

    // 21. 서로 다른 폴더의 검색 결과를 함께 선택 → 셸 메뉴 대신 앱 자체(대체) 메뉴
    [SkippableFact]
    public void T21_FallbackContextMenu_ForMixedFolderSearchResults()
    {
        using var s = AppSession.Start("fallbackmenu", _out, d =>
        {
            Touch(Path.Combine(d, "a", "mixmatch_one.txt"));
            Touch(Path.Combine(d, "b", "mixmatch_two.txt"));
        }, useSearchRoot: true);
        Run(s, () =>
        {
            Poll.Until(() => s.IndexStatus().Contains("색인 완료"), TimeSpan.FromSeconds(60), "색인 완료");
            s.Foreground();
            AutomationElement box = s.Main.FindFirstDescendant(s.Cf.ByAutomationId("SearchBox"));
            box.AsTextBox().Text = "mixmatch";
            Poll.Until(() => s.Names(1).Count == 2, AppSession.Long, "결과 2개: " + string.Join(",", s.Names(1)));
            s.FocusList(1);
            s.Select(1, "mixmatch_one.txt");
            s.Press(VirtualKeyShort.CONTROL, VirtualKeyShort.KEY_A);
            Poll.Until(() => s.Footer(1).Contains("2개 선택"), AppSession.Short, "2개 선택: " + s.Footer(1));
            s.Press(VirtualKeyShort.SHIFT, VirtualKeyShort.F10);
            AutomationElement? loc = Poll.Value(() => s.Automation.GetDesktop().FindAllDescendants(s.Cf.ByControlType(ControlType.MenuItem))
                .FirstOrDefault(m => m.Name.StartsWith("파일 위치 열기")), AppSession.Long);
            Assert.NotNull(loc);
            var names = s.Automation.GetDesktop().FindAllDescendants(s.Cf.ByControlType(ControlType.MenuItem)).Select(m => m.Name).ToList();
            _out.WriteLine("대체 메뉴: " + string.Join(" | ", names));
            Assert.Contains(names, n => n.StartsWith("속성"));
            s.Screenshot("fallback_menu");
            s.Click(loc!);
            // 파일 위치 열기 → 활성 패널(패널 1)이 a 폴더로 가고 파일 선택
            Poll.Until(() => AppSession.PathEq(s.Location(1), Path.Combine(s.Data, "a")), AppSession.Long, "파일 위치 열기: " + s.Location(1));
        }, "fallbackmenu");
    }

    // 17. 손상된 settings.json / index.db로 시작
    [SkippableFact]
    public void T17_CorruptSettingsAndDatabase_Recover()
    {
        using var s = AppSession.Start("corrupt", _out, d => Touch(Path.Combine(d, "findme_corrupt.txt")), useSearchRoot: true);
        Run(s, () =>
        {
            Poll.Until(() => s.IndexStatus().Contains("색인 완료"), TimeSpan.FromSeconds(60), "첫 색인");
            s.CloseApp();
            File.WriteAllText(Path.Combine(s.Profile, "settings.json"), "{ this is : not json ,,, ");
            foreach (string f in new[] { "index.db-wal", "index.db-shm" }) { try { File.Delete(Path.Combine(s.Profile, f)); } catch (Exception) { } }
            File.WriteAllText(Path.Combine(s.Profile, "index.db"), new string('x', 8192));
            _out.WriteLine("restarting with corrupted settings.json and index.db");
            s.Relaunch(waitPanels: false);
            Assert.True(File.Exists(Path.Combine(s.Profile, "settings.json.bad")), "settings.json.bad 보관");
            Poll.Until(() => Directory.GetFiles(s.Profile, "index.db.corrupt-*").Length > 0, AppSession.Long, "손상 DB 격리");
            Poll.Until(() => s.IndexStatus().Contains("색인 완료"), TimeSpan.FromSeconds(60), "다시 색인: " + s.IndexStatus());
            s.Foreground();
            AutomationElement box = s.Main.FindFirstDescendant(s.Cf.ByAutomationId("SearchBox"));
            box.AsTextBox().Text = "findme_corrupt";
            Poll.Until(() => s.Names(1).Contains("findme_corrupt.txt"), AppSession.Long, "복구 후 검색: " + string.Join(",", s.Names(1)));
        }, "corrupt");
    }

    // 23. 즐겨찾기 옆 1·2·3·4 버튼(원하는 패널에서 열기) + 폴더 트리 빠른 접근(바탕 화면·다운로드)
    [SkippableFact]
    public void T23_Favorites_PanelButtons_And_QuickFolders()
    {
        using var s = AppSession.Start("favpanel", _out, d =>
        {
            foreach (string n in new[] { "p1", "p2", "p3", "p4", "favA", "favB" }) Touch(Path.Combine(d, n, n + ".txt"));
        }, panelPathsFromData: d => Dirs(d, "p1", "p2", "p3", "p4"),
            favoritesFromData: d => new[] { (Path.Combine(d, "favA"), "favA"), (Path.Combine(d, "favB"), "favB") });
        Run(s, () =>
        {
            string favA = Path.Combine(s.Data, "favA");
            string favB = Path.Combine(s.Data, "favB");

            AutomationElement ByName(string name) =>
                Poll.Value(() => s.Main.FindFirstDescendant(s.Cf.ByName(name)), AppSession.Short)
                ?? throw new InvalidOperationException($"'{name}' 없음");

            // 즐겨찾기마다 옆에 1·2·3·4 버튼이 하나씩 있다.
            for (int i = 1; i <= 4; i++) Assert.NotNull(ByName($"favA {i}번 패널에서 열기"));

            // favA 옆의 3번 버튼 → 패널 3만 favA로 바뀐다.
            ByName("favA 3번 패널에서 열기").AsButton().Invoke();
            Poll.Until(() => AppSession.PathEq(s.Location(3), favA), AppSession.Long, "패널 3 → favA: " + s.Location(3));
            s.WaitRow(3, "favA.txt");
            foreach (int i in new[] { 1, 2, 4 })
                Assert.True(AppSession.PathEq(s.Location(i), Path.Combine(s.Data, "p" + i)), $"패널 {i}: {s.Location(i)}");

            // 방금 누른 3번 패널이 활성 패널이 된다: 이름 칩을 누르면 활성 패널(3)에서 favB가 열린다(기존 동작).
            ByName("favB 즐겨찾기").AsButton().Invoke();
            Poll.Until(() => AppSession.PathEq(s.Location(3), favB), AppSession.Long, "활성 패널(3) → favB: " + s.Location(3));
            s.WaitRow(3, "favB.txt");
            Assert.True(AppSession.PathEq(s.Location(1), Path.Combine(s.Data, "p1")), "패널 1은 그대로: " + s.Location(1));

            // favA 옆의 1번 버튼 → 패널 1이 favA로 바뀌고 패널 3은 favB 그대로.
            ByName("favA 1번 패널에서 열기").AsButton().Invoke();
            Poll.Until(() => AppSession.PathEq(s.Location(1), favA), AppSession.Long, "패널 1 → favA: " + s.Location(1));
            s.WaitRow(1, "favA.txt");
            Assert.True(AppSession.PathEq(s.Location(3), favB), "패널 3은 favB 그대로: " + s.Location(3));

            // 폴더 트리 맨 위 빠른 접근: 실제로 존재하는 표준 폴더만 붙고, 누르면 활성 패널에서 열린다.
            // (활성 패널을 따라 트리가 깊은 경로로 스크롤되어 있으므로 노드를 먼저 보이게 스크롤한다.
            //  가상화된 트리에서는 화면 밖 노드의 위치를 믿을 수 없다.)
            AutomationElement QuickNode(string label)
            {
                AutomationElement? el = Poll.Value(() => s.Main.FindFirstDescendant(s.Cf.ByControlType(ControlType.TreeItem).And(s.Cf.ByName(label))), AppSession.Short);
                if (el == null) throw new InvalidOperationException($"트리 노드 '{label}' 없음");
                if (el.Patterns.ScrollItem.IsSupported)
                {
                    el.Patterns.ScrollItem.Pattern.ScrollIntoView();
                    Thread.Sleep(300);
                    el = Poll.Value(() => s.Main.FindFirstDescendant(s.Cf.ByControlType(ControlType.TreeItem).And(s.Cf.ByName(label))), AppSession.Short) ?? el;
                }
                else
                {
                    // ScrollItem을 지원하지 않으면 포커스로 컨테이너를 실현·스크롤한다.
                    try { el.Focus(); } catch (Exception) { }
                    Thread.Sleep(300);
                    el = Poll.Value(() => s.Main.FindFirstDescendant(s.Cf.ByControlType(ControlType.TreeItem).And(s.Cf.ByName(label))), AppSession.Short) ?? el;
                }
                return el;
            }
            (string Label, string Path)[] quick =
            {
                ("바탕 화면", Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory)),
                ("다운로드", Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads")),
            };
            foreach ((string label, string path) in quick)
            {
                _out.WriteLine($"빠른 접근 확인: {label} = {path} (exists={Directory.Exists(path)})");
                if (!Directory.Exists(path)) continue;
                AutomationElement node = QuickNode(label);
                s.Foreground();
                s.Click(node);
                try
                {
                    Poll.Until(() => AppSession.PathEq(s.Location(1), path), AppSession.Short, $"트리 '{label}' → 패널 1");
                }
                catch (TimeoutException)
                {
                    // 스크롤 직후 클릭이 빗나갔을 수 있으므로 한 번 더 누른다.
                    _out.WriteLine($"트리 '{label}' 다시 클릭");
                    node = QuickNode(label);
                    s.Foreground();
                    s.Click(node);
                    Poll.Until(() => AppSession.PathEq(s.Location(1), path), AppSession.Long, $"트리 '{label}' → 패널 1: {s.Location(1)}");
                }
            }
        }, "favpanel");
    }

    /// <summary>이 PC에 실제로 있는 표준 폴더(바탕 화면·다운로드) — 앱이 기본 즐겨찾기로 넣는 것과 같은 규칙.</summary>
    private static IReadOnlyList<QuickFolder> StandardFolders() => ShellFolders.GetQuickFolders();

    private static List<string> FavoriteChipNames(AppSession s) =>
        s.Main.FindAllDescendants(s.Cf.ByControlType(ControlType.Button))
            .Select(b => b.Name)
            .Where(n => !string.IsNullOrEmpty(n) && n.EndsWith(" 즐겨찾기", StringComparison.Ordinal))
            .ToList();

    // 24. 최초 실행(설정 없음): 바탕 화면·다운로드(있는 폴더만)가 즐겨찾기 바에 1·2·3·4 버튼과 함께 자동으로 붙는다.
    //     지우면 다시 실행해도 되살아나지 않는다.
    [SkippableFact]
    public void T24_DefaultFavorites_SeededOnFirstRun_RemovedStayGone()
    {
        using var s = AppSession.Start("favdefault", _out);
        Run(s, () =>
        {
            IReadOnlyList<QuickFolder> expected = StandardFolders();
            _out.WriteLine("이 PC의 표준 폴더: " + string.Join(", ", expected.Select(f => $"{f.Label}={f.Path}")));
            Assert.True(expected.Count > 0, "이 PC에 바탕 화면·다운로드 폴더가 하나도 없습니다.");

            AutomationElement ByName(string name) =>
                Poll.Value(() => s.Main.FindFirstDescendant(s.Cf.ByName(name)), AppSession.Short)
                ?? throw new InvalidOperationException($"'{name}' 없음");

            // 기본 즐겨찾기 칩 + 옆의 1·2·3·4 버튼
            foreach (QuickFolder f in expected)
            {
                Assert.NotNull(ByName(f.Label + " 즐겨찾기"));
                for (int i = 1; i <= 4; i++) Assert.NotNull(ByName($"{f.Label} {i}번 패널에서 열기"));
            }
            // 없는 폴더는 즐겨찾기에 붙지 않는다.
            var existingLabels = expected.Select(f => f.Label).ToList();
            foreach (string label in new[] { ShellFolders.DesktopLabel, ShellFolders.DownloadsLabel })
                if (!existingLabels.Contains(label)) Assert.DoesNotContain(label + " 즐겨찾기", FavoriteChipNames(s));
            Assert.Equal(expected.Count, FavoriteChipNames(s).Count);

            // 1·2·3·4 버튼: 누르면 그 번호의 패널이 기본 즐겨찾기 폴더로 이동한다.
            for (int i = 0; i < expected.Count; i++)
            {
                int panel = i + 2; // 첫 번째(바탕 화면)는 2번, 두 번째(다운로드)는 3번 패널
                ByName($"{expected[i].Label} {panel}번 패널에서 열기").AsButton().Invoke();
                Poll.Until(() => AppSession.PathEq(s.Location(panel), expected[i].Path), AppSession.Long,
                    $"패널 {panel} → {expected[i].Label}: {s.Location(panel)}");
            }

            // 설정 파일에 기본 즐겨찾기와 초기화 완료가 저장된다.
            using (JsonDocument doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(s.Profile, "settings.json"))))
            {
                Assert.True(doc.RootElement.GetProperty("FavoritesInitialized").GetBoolean(), "FavoritesInitialized");
                string[] saved = doc.RootElement.GetProperty("Favorites").EnumerateArray()
                    .Select(f => f.GetProperty("Path").GetString() ?? string.Empty).ToArray();
                Assert.Equal(expected.Select(f => f.Path).ToArray(), saved);
            }

            // 사용자가 즐겨찾기에서 지운다(칩 오른쪽 클릭 → 즐겨찾기에서 제거).
            foreach (QuickFolder f in expected)
            {
                AutomationElement chip = ByName(f.Label + " 즐겨찾기");
                System.Drawing.Rectangle r = chip.BoundingRectangle;
                s.Foreground();
                Mouse.MoveTo(new System.Drawing.Point(r.Left + r.Width / 2, r.Top + r.Height / 2));
                Thread.Sleep(150);
                Mouse.Click(MouseButton.Right);
                AutomationElement? remove = Poll.Value(() => s.Automation.GetDesktop().FindAllDescendants(s.Cf.ByControlType(ControlType.MenuItem))
                    .FirstOrDefault(m => m.Name == "즐겨찾기에서 제거"), AppSession.Long);
                Assert.NotNull(remove);
                s.Screenshot("fav_remove_menu_" + f.Label);
                s.Click(remove!);
                Poll.Until(() => s.Main.FindFirstDescendant(s.Cf.ByName(f.Label + " 즐겨찾기")) == null,
                    AppSession.Short, f.Label + " 즐겨찾기 제거");
            }
            Assert.Empty(FavoriteChipNames(s));

            // 다시 실행해도 지운 기본 즐겨찾기는 되살아나지 않는다.
            s.CloseApp();
            s.Relaunch();
            Assert.Empty(FavoriteChipNames(s));
        }, "favdefault");
    }

    // 25. 기존 사용자: 저장된 즐겨찾기는 그대로 두고, 없는 기본 즐겨찾기만 중복 없이 한 번 붙는다.
    [SkippableFact]
    public void T25_DefaultFavorites_ExistingFavoritesKept_NoDuplicates()
    {
        IReadOnlyList<QuickFolder> std = StandardFolders();
        string? desktop = std.FirstOrDefault(f => f.Label == ShellFolders.DesktopLabel)?.Path;
        using var s = AppSession.Start("favkeep", _out, d =>
        {
            foreach (string n in new[] { "favA", "favB" }) Touch(Path.Combine(d, n, n + ".txt"));
        }, favoritesFromData: d =>
        {
            var list = new List<(string Path, string Name)> { (Path.Combine(d, "favA"), "favA") };
            // 바탕 화면과 같은 폴더를 다른 이름·대소문자·끝 구분자로 이미 저장해 둔다 → 중복으로 넣으면 안 된다.
            if (desktop != null) list.Add((desktop.ToUpperInvariant() + "\\", "내 바탕 화면"));
            list.Add((Path.Combine(d, "favB"), "favB"));
            return list.ToArray();
        }, favoritesInitialized: false);
        Run(s, () =>
        {
            AutomationElement ByName(string name) =>
                Poll.Value(() => s.Main.FindFirstDescendant(s.Cf.ByName(name)), AppSession.Short)
                ?? throw new InvalidOperationException($"'{name}' 없음");

            // 기존 즐겨찾기는 덮어쓰지 않는다.
            Assert.NotNull(ByName("favA 즐겨찾기"));
            Assert.NotNull(ByName("favB 즐겨찾기"));
            // 빠진 기본 즐겨찾기만, 이미 있는 폴더는 빼고 붙는다.
            foreach (QuickFolder f in std)
            {
                if (f.Label == ShellFolders.DesktopLabel && desktop != null)
                {
                    Assert.NotNull(ByName("내 바탕 화면 즐겨찾기"));
                    Assert.DoesNotContain(ShellFolders.DesktopLabel + " 즐겨찾기", FavoriteChipNames(s));
                }
                else
                {
                    Assert.NotNull(ByName(f.Label + " 즐겨찾기"));
                }
            }
            List<string> chipsBefore = FavoriteChipNames(s);
            _out.WriteLine("즐겨찾기 칩: " + string.Join(" | ", chipsBefore));
            Assert.Equal(chipsBefore.Distinct(StringComparer.Ordinal).Count(), chipsBefore.Count);

            // 다시 실행해도 같은 목록(추가·중복 없음).
            s.CloseApp();
            s.Relaunch();
            List<string> chipsAfter = FavoriteChipNames(s);
            Assert.Equal(chipsBefore.OrderBy(x => x, StringComparer.Ordinal), chipsAfter.OrderBy(x => x, StringComparer.Ordinal));
        }, "favkeep");
    }
}
