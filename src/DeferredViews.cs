using System;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;

namespace MoaZip;

public partial class MainWindow
{
    // Build a hidden panel only when the user first needs it. Each
    // DataTemplate has its own name scope and keeps its state across tabs.
    private T Part<T>(Grid host, [CallerMemberName] string name = "") where T : FrameworkElement
    {
        if (host.Children.Count == 0)
        {
            var template = (DataTemplate)Resources[host.Name + "Page"];
            host.Children.Add((FrameworkElement)template.LoadContent());
            if (host == Work)
            {
                Format.SelectedIndex = 0;
                Level.SelectedIndex = (int)Core.PackLevel.Normal;
            }
            else if (host == History) LogList.ItemsSource = log;
        }
        var view = (FrameworkElement)host.Children[0];
        return (T)(view.FindName(name) ?? throw new InvalidOperationException(name));
    }

    private MoaButton BackButton => Part<MoaButton>(Work);
    private StackPanel ArchiveTools => Part<StackPanel>(Work);
    private TextBlock Headline => Part<TextBlock>(Work);
    private TextBlock Summary => Part<TextBlock>(Work);
    private StackPanel AddTools => Part<StackPanel>(Work);
    private MoaButton AddDirectory => Part<MoaButton>(Work);
    private StackPanel EditTools => Part<StackPanel>(Work);
    private MoaButton RemoveButton => Part<MoaButton>(Work);
    private StackPanel ViewTools => Part<StackPanel>(Work);
    private MoaButton Deselect => Part<MoaButton>(Work);
    private MoaButton PreviewButton => Part<MoaButton>(Work);
    private Grid FindBox => Part<Grid>(Work);
    private TextBox Query => Part<TextBox>(Work);
    private TextBlock Watermark => Part<TextBlock>(Work);
    private MoaButton ClearSearch => Part<MoaButton>(Work);
    private DataGrid Files => Part<DataGrid>(Work);
    private StackPanel EmptyList => Part<StackPanel>(Work);
    private TextBlock EmptyHint => Part<TextBlock>(Work);
    private TextBlock TargetLabel => Part<TextBlock>(Work);
    private TextBox Destination => Part<TextBox>(Work);
    private MoaButton StartButton => Part<MoaButton>(Work);
    private StackPanel ExtractOptions => Part<StackPanel>(Work);
    private CheckBox Smart => Part<CheckBox>(Work);
    private CheckBox UnpackTar => Part<CheckBox>(Work);
    private TextBlock ExtractHint => Part<TextBlock>(Work);
    private StackPanel PackOptions => Part<StackPanel>(Work);
    private ComboBox NameEncoding => Part<ComboBox>(Work);
    private ComboBox Format => Part<ComboBox>(Work);
    private ComboBox ZipVolumeStyle => Part<ComboBox>(Work);
    private ComboBoxItem EggOption => Part<ComboBoxItem>(Work);
    private ComboBoxItem MoaOption => Part<ComboBoxItem>(Work);
    private ComboBox Level => Part<ComboBox>(Work);
    private ComboBoxItem TurboOption => Part<ComboBoxItem>(Work);
    private ComboBox Volumes => Part<ComboBox>(Work);
    private CheckBox Encrypt => Part<CheckBox>(Work);

    private TextBlock EmptyHistory => Part<TextBlock>(History);
    private ListBox LogList => Part<ListBox>(History);

    private MoaButton CancelButton => Part<MoaButton>(Busy);
    private TextBlock JobDetail => Part<TextBlock>(Busy);
    private TextBlock JobTitle => Part<TextBlock>(Busy);
    private ProgressBar Bar => Part<ProgressBar>(Busy);
    private TextBlock Percent => Part<TextBlock>(Busy);
}
