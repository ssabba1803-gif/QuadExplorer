using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace QuadExplorer.Dialogs;

/// <summary>다크 테마 메시지/확인 대화상자. 반환값은 누른 버튼의 인덱스(닫기/Esc는 -1).</summary>
public partial class MessageDialog : Window
{
    private int _result = -1;

    public MessageDialog(string title, string message, string? detail, string[] buttons, int defaultIndex, int cancelIndex)
    {
        InitializeComponent();
        TitleText.Text = title;
        Title = title;
        MessageText.Text = message;
        if (!string.IsNullOrEmpty(detail))
        {
            DetailText.Text = detail;
            DetailText.Visibility = Visibility.Visible;
        }
        for (int i = 0; i < buttons.Length; i++)
        {
            int index = i;
            var b = new Button
            {
                Content = buttons[i],
                Style = (Style)FindResource("DialogButton"),
                IsDefault = i == defaultIndex,
                IsCancel = i == cancelIndex,
            };
            System.Windows.Automation.AutomationProperties.SetAutomationId(b, "DialogButton" + i);
            b.Click += (_, _) =>
            {
                _result = index;
                DialogResult = true;
            };
            ButtonPanel.Children.Add(b);
        }
        Loaded += (_, _) =>
        {
            if (defaultIndex >= 0 && defaultIndex < ButtonPanel.Children.Count) ((Button)ButtonPanel.Children[defaultIndex]).Focus();
        };
    }

    public static int Show(Window? owner, string title, string message, string? detail, string[] buttons, int defaultIndex = 0, int cancelIndex = -1)
    {
        var dlg = new MessageDialog(title, message, detail, buttons, defaultIndex, cancelIndex) { Owner = owner != null && owner.IsVisible ? owner : null };
        if (dlg.Owner == null) dlg.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        dlg.ShowDialog();
        return dlg._result;
    }

    public static void Info(Window? owner, string title, string message, string? detail = null) =>
        Show(owner, title, message, detail, new[] { "확인" }, 0, 0);

    public static bool Confirm(Window? owner, string title, string message, string okText = "확인", string? detail = null, bool defaultCancel = false) =>
        Show(owner, title, message, detail, new[] { okText, "취소" }, defaultCancel ? 1 : 0, 1) == 0;

    private void OnDrag(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed) DragMove();
    }
}
