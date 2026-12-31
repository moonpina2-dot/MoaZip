using System;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using static MoaZip.Display;

namespace MoaZip;

public partial class MainWindow
{
    private Window CreateDialog(string title, UIElement content, double width = 450)
    {
        var window = new Window
        {
            Style = Resource<Style>("BaseWindow"), Width = width, SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize, Owner = this, Title = title + "  ·  모아집",
            ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new Border { Padding = new Thickness(24), Child = content }
        };
        window.PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) window.Close(); };
        return window;
    }

    private static TextBlock Note(string message, bool header = false) => new()
    {
        Text = message, Foreground = Resource<Brush>(header ? "Ink" : "Dull"), TextWrapping = TextWrapping.Wrap,
        FontSize = header ? 17 : 13, FontWeight = header ? FontWeights.Bold : FontWeights.Normal,
        Margin = new Thickness(0, 0, 0, 12)
    };

    private static void Actions(Window window, Panel content, string action, Func<bool> submit)
    {
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 18, 0, 0) };
        var cancel = new MoaButton { Content = "취소", IsCancel = true, Margin = new Thickness(0, 0, 8, 0) };
        var ok = new MoaButton { Content = action, IsDefault = true, Style = Resource<Style>("Primary"), Height = 36 };
        ok.Click += (_, _) => { if (submit()) window.DialogResult = true; };
        buttons.Children.Add(cancel);
        buttons.Children.Add(ok);
        content.Children.Add(buttons);
    }

    private string? AskPassword(string name, bool create, string message)
    {
        var panel = new StackPanel();
        var dialog = CreateDialog(create ? "암호 설정" : "암호 입력", panel);
        panel.Children.Add(Note(name, true));
        panel.Children.Add(Note(message));
        var first = new PasswordBox { Height = 36, VerticalContentAlignment = VerticalAlignment.Center, Padding = new Thickness(8, 0, 8, 0) };
        var second = new PasswordBox { Height = 36, VerticalContentAlignment = VerticalAlignment.Center, Padding = new Thickness(8, 0, 8, 0) };
        panel.Children.Add(first);
        if (create)
        {
            var hint = Note("암호 확인");
            hint.Margin = new Thickness(0, 12, 0, 6);
            panel.Children.Add(hint);
            panel.Children.Add(second);
        }
        var error = Note("");
        error.Margin = new Thickness(0, 8, 0, 0);
        error.Foreground = Resource<Brush>("Error");
        panel.Children.Add(error);
        Actions(dialog, panel, "확인", () =>
        {
            if (first.Password.Length == 0) error.Text = "암호를 입력해 주세요.";
            else if (create && first.Password != second.Password) error.Text = "두 암호가 다릅니다.";
            else return true;
            return false;
        });
        dialog.Loaded += (_, _) => first.Focus();
        bool accepted = dialog.ShowDialog() == true;
        string? result = accepted ? first.Password : null;
        first.Clear();
        second.Clear();
        return result;
    }

    private void Settings(object sender, RoutedEventArgs e) => Guard(() =>
    {
        bool enabled = Desktop.MenuEnabled;
        var panel = new StackPanel();
        var dialog = CreateDialog("설정", panel, 480);
        panel.Children.Add(Note("Windows 탐색기", true));
        var menu = new CheckBox { Content = "우클릭 메뉴에 모아집 추가", IsChecked = enabled, Margin = new Thickness(0, 4, 0, 10) };
        panel.Children.Add(menu);
        panel.Children.Add(Note("파일 또는 폴더를 오른쪽 클릭해 압축하거나 바로 풀 수 있습니다. Windows 11에서는 ‘더 많은 옵션 표시’에서 찾을 수 있습니다."));
        panel.Children.Add(Note("현재 사용자의 메뉴만 변경합니다. 앱을 옮기거나 삭제하기 전에 이 설정을 해제해 주세요."));
        panel.Children.Add(new Separator { Margin = new Thickness(0, 5, 0, 16) });
        panel.Children.Add(Note("모아집  1.0    ·    Windows x64", true));
        panel.Children.Add(Note("압축 엔진  7-Zip 26.07   © Igor Pavlov\n작업 기록과 암호를 디스크에 저장하지 않습니다."));
        Actions(dialog, panel, "적용", () =>
        {
            bool next = menu.IsChecked == true;
            if (next || enabled) Desktop.SetMenu(next);
            return true;
        });
        if (dialog.ShowDialog() == true) Feedback("설정을 적용했습니다.", "Good");
    });

    private void Help(object sender, RoutedEventArgs e)
    {
        var panel = new StackPanel();
        var dialog = CreateDialog("단축키", panel, 420);
        panel.Children.Add(Note("단축키", true));
        foreach (var entry in new[] { ("Ctrl + O", "압축 파일 열기"), ("Ctrl + N", "새로 압축"), ("Ctrl + F", "압축 파일 안에서 찾기"),
                     ("Ctrl + Enter", "압축 또는 풀기 시작"), ("Enter", "선택한 이미지나 텍스트 미리 보기"),
                     ("Delete", "추가한 목록에서 선택 항목 지우기"), ("Esc", "작업 취소 또는 검색·선택 해제") })
        {
            var row = new DockPanel { Margin = new Thickness(0, 8, 0, 8) };
            row.Children.Add(new TextBlock { Text = entry.Item1, Foreground = Resource<Brush>("Accent"), FontWeight = FontWeights.SemiBold, Width = 106 });
            row.Children.Add(new TextBlock { Text = entry.Item2, FontSize = 13 });
            panel.Children.Add(row);
        }
        panel.Children.Add(new MoaButton { Content = "닫기", IsCancel = true, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) });
        dialog.ShowDialog();
    }

    private void DisplayPreview(string name, byte[] data, bool image)
    {
        FrameworkElement content;
        if (image)
        {
            using var stream = new MemoryStream(data, false);
            var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
            var frame = decoder.Frames[0];
            if ((long)frame.PixelWidth * frame.PixelHeight > 40000000)
                throw new IOException("이미지가 너무 커서 미리 볼 수 없습니다.");
            stream.Position = 0;
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            if (frame.PixelWidth > 1600) bitmap.DecodePixelWidth = 1600;
            bitmap.StreamSource = stream;
            bitmap.EndInit();
            bitmap.Freeze();
            content = new Image { Source = bitmap, Stretch = Stretch.Uniform, StretchDirection = StretchDirection.DownOnly };
        }
        else
        {
            string text;
            try
            {
                using var stream = new MemoryStream(data, false);
                using var reader = new StreamReader(stream, new UTF8Encoding(false, true), true);
                text = reader.ReadToEnd();
            }
            catch (DecoderFallbackException) { text = Encoding.GetEncoding(949).GetString(data); }
            if (text.IndexOf('\0') >= 0) throw new IOException("텍스트로 표시할 수 없는 파일입니다.");
            content = new TextBox
            {
                Text = text, IsReadOnly = true, FontFamily = new FontFamily("Consolas, Malgun Gothic"),
                FontSize = 14, Height = double.NaN, VerticalContentAlignment = VerticalAlignment.Top,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                BorderThickness = new Thickness(0), Padding = new Thickness(12)
            };
        }
        var dialog = CreateDialog(name, content, Math.Min(830, ActualWidth - 42));
        dialog.SizeToContent = SizeToContent.Manual;
        dialog.Height = Math.Min(620, ActualHeight - 45);
        dialog.ResizeMode = ResizeMode.CanResize;
        dialog.ShowDialog();
    }
}
