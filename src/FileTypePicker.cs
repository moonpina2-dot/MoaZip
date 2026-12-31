using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using static MoaZip.Display;

namespace MoaZip;

public partial class MainWindow
{
    // This control is independent of the list of current Bandizip defaults.
    // A newly registered type can have no default at all.
    private static Action AddFileTypePicker(Window dialog, Panel parent, Associations apps,
        Action endGuide, Action<Action> change)
    {
        string[] common = { ".zip", ".z01", ".z02", ".egg", ".alz", ".7z" };
        var extensions = new ObservableCollection<string>(common.Concat(apps.Formats().Except(common)
            .OrderBy(e => e, StringComparer.Ordinal)));
        var quick = new WrapPanel { Margin = new Thickness(0, 0, 0, 6) };
        parent.Children.Add(quick);
        var row = new DockPanel();
        var types = new ComboBox
        {
            Name = "AllFormats", IsEditable = true, IsTextSearchEnabled = false,
            MaxDropDownHeight = 276, ItemsSource = extensions, SelectedIndex = 0,
            Width = 132, ToolTip = "확장자를 입력하거나 목록에서 선택하세요. .z100 같은 큰 번호도 직접 입력할 수 있습니다."
        };
        AutomationProperties.SetName(types, "전체 확장자 검색");
        var choose = new MoaButton
        {
            Name = "ChooseFormat", Content = "기본 앱 선택", Height = 36,
            Padding = new Thickness(14, 0, 14, 0), Margin = new Thickness(8, 0, 0, 0)
        };
        DockPanel.SetDock(choose, Dock.Right);
        row.Children.Add(choose);
        row.Children.Add(types);
        var current = Note("");
        current.Name = "CurrentHandler";
        current.VerticalAlignment = VerticalAlignment.Center;
        current.Margin = new Thickness(12, 0, 0, 0);
        row.Children.Add(current);
        parent.Children.Add(row);
        var tip = Note("분할 파일은 모든 조각을 같은 폴더에 모은 뒤 하나만 열어도 됩니다.");
        tip.Margin = new Thickness(0, 7, 0, 14);
        parent.Children.Add(tip);
        CancellationTokenSource? navigation = null;
        string Extension() => "." + types.Text.Trim().TrimStart('*', '.').ToLowerInvariant();
        void Cancel()
        {
            navigation?.Cancel();
            navigation?.Dispose();
            navigation = null;
        }
        void Refresh()
        {
            string ext = Extension();
            bool supported = Desktop.CanAssociate(ext);
            choose.IsEnabled = supported;
            current.Text = !supported ? "확장자를 확인하세요." : apps.Owner(ext) switch
            {
                DefaultApp.MoaZip => "현재 앱   모아집",
                DefaultApp.Bandizip => "현재 앱   반디집",
                _ => "다른 앱 또는 미지정"
            };
            foreach (var button in quick.Children.OfType<MoaButton>())
            {
                bool active = (string)button.Content == ext;
                button.Foreground = Resource<Brush>(active ? "Accent" : "Ink");
                button.Background = active ? Resource<Brush>("Soft") : Brushes.White;
                button.FontWeight = active ? FontWeights.Bold : FontWeights.Normal;
            }
        }
        async void Pick(string extension)
        {
            if (!Desktop.CanAssociate(extension)) return;
            Cancel();
            var cts = new CancellationTokenSource();
            navigation = cts;
            var token = cts.Token;
            bool launched = false;
            change(() => { endGuide(); apps.RegisterAndOpen(extension); launched = true; });
            if (!launched) return;
            if (!extensions.Contains(extension)) extensions.Add(extension);
            tip.Text = $"Windows에서 {extension}의 기본 앱을 선택하세요.";
            bool found;
            try { found = await apps.OpenChooser(extension, token, onlyBandizip: false); }
            catch (Exception) { found = false; }
            if (token.IsCancellationRequested) return;
            if (!found) tip.Text = $"Windows 기본 앱에서 {extension} 항목을 찾아 모아집을 선택하세요.";
        }
        foreach (string ext in common)
        {
            var button = new MoaButton
            {
                Name = "Quick_" + ext.Substring(1), Content = ext, Height = 30, MinWidth = 61,
                Margin = new Thickness(0, 0, 6, 4), Padding = new Thickness(10, 0, 10, 0),
                ToolTip = ext + " 기본 앱 선택"
            };
            button.Click += (_, _) => { types.SelectedItem = ext; types.Text = ext; Refresh(); Pick(ext); };
            quick.Children.Add(button);
        }
        choose.Click += (_, _) => Pick(Extension());
        types.AddHandler(TextBox.TextChangedEvent, new TextChangedEventHandler((_, _) => Refresh()));
        types.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter && !types.IsDropDownOpen) { Pick(Extension()); e.Handled = true; }
        };
        dialog.Activated += (_, _) => Refresh();
        dialog.Loaded += (_, _) => Refresh();
        dialog.Closed += (_, _) => Cancel();
        Refresh();
        return Cancel;
    }
}
