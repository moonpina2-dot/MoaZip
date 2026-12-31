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
        SettingsDialog(Associations.ForCurrentUser(), Desktop.MenuEnabled, Desktop.SetMenu).ShowDialog());

    internal Window SettingsDialog(Associations apps, bool menuEnabled, Action<bool> setMenu)
    {
        var panel = new StackPanel();
        var scroll = new ScrollViewer
        {
            Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, MaxHeight = Math.Max(220, SystemParameters.WorkArea.Height - 130)
        };
        var dialog = CreateDialog("설정", scroll, Math.Min(534, SystemParameters.WorkArea.Width - 16));
        ((Border)dialog.Content).Background = dialog.Background;
        Border Divider() => new() { Height = 1, Background = Resource<Brush>("Line"), Margin = new Thickness(0, 20, 0, 16) };
        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 12) };
        var status = new TextBlock { Name = "RegistrationStatus", FontSize = 12, FontWeight = FontWeights.SemiBold };
        var badge = new Border { CornerRadius = new CornerRadius(12), Padding = new Thickness(10, 4, 10, 4), Child = status };
        DockPanel.SetDock(badge, Dock.Right);
        header.Children.Add(badge);
        var title = Note("압축 파일 기본 앱", true);
        title.Margin = new Thickness(0);
        title.VerticalAlignment = VerticalAlignment.Center;
        header.Children.Add(title);
        panel.Children.Add(header);
        panel.Children.Add(Note($"ZIP, 7Z, MOA 등 {Desktop.Extensions.Count}개 확장자에 모아집을 연결할 수 있습니다.\nWindows 설정에서 원하는 확장자마다 모아집을 선택하세요."));

        var actions = new WrapPanel();
        var open = new MoaButton
        {
            Name = "OpenDefaultApps", Style = Resource<Style>("Primary"), Height = 38,
            Glyph = Geometry.Parse("M14,3 H21 V10 M21,3 L11,13 M9,5 H4 V20 H19 V15"),
            Padding = new Thickness(16, 0, 16, 0), Margin = new Thickness(0, 0, 8, 4)
        };
        var remove = new MoaButton { Name = "RemoveRegistration", Content = "등록 해제", Height = 38, Margin = new Thickness(0, 0, 0, 4) };
        actions.Children.Add(open);
        actions.Children.Add(remove);
        panel.Children.Add(actions);
        var hint = Note("");
        hint.Margin = new Thickness(0, 6, 0, 0);
        panel.Children.Add(hint);

        void Refresh()
        {
            var state = apps.State;
            status.Text = state switch
            {
                Registration.Current => "후보 등록됨",
                Registration.Outdated => "등록 갱신 필요",
                _ => "미등록"
            };
            status.Foreground = Resource<Brush>(state == Registration.Outdated ? "Error" : "Accent");
            badge.Background = state == Registration.Outdated ? Brushes.MistyRose : Resource<Brush>("Soft");
            open.Content = state switch
            {
                Registration.Current => "기본 앱 설정 열기",
                Registration.Outdated => "등록 갱신하고 설정 열기",
                _ => "등록하고 기본 앱 설정 열기"
            };
            remove.Visibility = VisibleWhen(state != Registration.Missing);
            hint.Foreground = Resource<Brush>("Dull");
            hint.Text = state switch
            {
                Registration.Current => "기본 앱으로 사용 중이면 등록을 해제하기 전에 다른 앱을 선택하세요.",
                Registration.Outdated => "현재 실행 중인 모아집의 위치와 지원 형식으로 등록 정보를 갱신합니다.",
                _ => "현재 사용자에게만 등록하며 기존 기본 앱은 그대로 유지됩니다."
            };
        }

        void ChangeRegistration(Action action)
        {
            try
            {
                action();
                Refresh();
            }
            catch (Exception error)
            {
                // Registration may have succeeded even when launching Windows Settings failed.
                try { Refresh(); } catch { open.IsEnabled = remove.IsEnabled = false; }
                hint.Foreground = Resource<Brush>("Error");
                hint.Text = error is UnauthorizedAccessException or System.Security.SecurityException
                    ? "현재 사용자 계정에 앱 등록 정보를 수정할 권한이 없습니다. Windows의 ‘연결 프로그램’을 이용해 주세요."
                    : error.Message;
            }
        }

        open.Click += (_, _) => ChangeRegistration(apps.RegisterAndOpen);
        remove.Click += (_, _) => ChangeRegistration(apps.Remove);
        Refresh();
        panel.Children.Add(Divider());
        panel.Children.Add(Note("파일 탐색기", true));
        var menu = new CheckBox
        {
            Name = "ExplorerMenu", Content = "우클릭 메뉴에 모아집 추가", IsChecked = menuEnabled,
            Margin = new Thickness(0, 0, 0, 8)
        };
        panel.Children.Add(menu);
        var menuHint = Note("파일이나 폴더를 오른쪽 클릭해 압축하거나 바로 풀 수 있습니다.\nWindows 11에서는 ‘더 많은 옵션 표시’에서 찾을 수 있습니다.");
        menuHint.Margin = new Thickness(0);
        menu.Click += (_, _) =>
        {
            bool next = menu.IsChecked == true;
            try
            {
                setMenu(next);
                menuEnabled = next;
                menuHint.Foreground = Resource<Brush>("Good");
                menuHint.Text = next ? "우클릭 메뉴를 추가했습니다. 앱을 옮기거나 삭제하기 전에 해제해 주세요."
                                     : "우클릭 메뉴를 제거했습니다.";
            }
            catch (Exception error)
            {
                menu.IsChecked = menuEnabled;
                menuHint.Foreground = Resource<Brush>("Error");
                menuHint.Text = error.Message;
            }
        };
        panel.Children.Add(menuHint);
        panel.Children.Add(Divider());
        var bottom = new DockPanel();
        var close = new MoaButton { Content = "닫기", IsCancel = true, Width = 74, VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(close, Dock.Right);
        bottom.Children.Add(close);
        var about = new StackPanel();
        var version = typeof(MainWindow).Assembly.GetName().Version.ToString(3);
        var product = Note($"모아집  {version}    ·    Windows x64");
        product.FontWeight = FontWeights.Bold;
        product.Foreground = Resource<Brush>("Ink");
        product.Margin = new Thickness(0, 0, 0, 5);
        about.Children.Add(product);
        var engine = Note("MoaEngine  ·  Zstandard 1.6.0  ·  libdeflate 1.27  ·  7-Zip 26.07");
        engine.FontSize = 12;
        engine.Margin = new Thickness(0, 0, 4, 0);
        about.Children.Add(engine);
        bottom.Children.Add(about);
        panel.Children.Add(bottom);
        return dialog;
    }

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
