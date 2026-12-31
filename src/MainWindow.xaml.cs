using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using MoaZip.Core;
using static MoaZip.Display;

namespace MoaZip;

public partial class MainWindow : Window
{
    private enum Page { Home, Browse, Batch, Pack, History }
    private Page page, lastOpen;
    private readonly List<FileRow> packFiles = new(), batchFiles = new();
    private List<FileRow> members = new();
    private readonly ObservableCollection<JobRecord> log = new();
    private List<FileRow> Items => page == Page.Pack ? packFiles : page == Page.Batch ? batchFiles : members;
    private readonly DispatcherTimer searchDelay = new() { Interval = TimeSpan.FromMilliseconds(150) };
    private ArchiveInfo? archive;
    private DateTime openedAt;
    private long archiveSize;
    private string? archivePassword;
    private string unpackedText = "";
    private string browseTarget = "", batchTarget = "", packTarget = "";
    private string? lastOutput;
    private bool refreshing, closeAfterCancel;
    private CancellationTokenSource? operation;
    private string Extension => Format.SelectedIndex switch { 1 => ".7z", 2 => ".moa", 3 => ".egg", _ => ".zip" };

    public MainWindow()
    {
        InitializeComponent();
        Mark.Content = Application.LoadComponent(new Uri("/MoaZip;component/Assets/mark.xaml", UriKind.Relative));
        Parcel.Content = Application.LoadComponent(new Uri("/MoaZip;component/Assets/parcel.xaml", UriKind.Relative));
        StateChanged += (_, _) =>
        {
            var max = WindowState == WindowState.Maximized;
            FrameRoot.Margin = new Thickness(max ? 8 : 0);
            MaxButton.Content = max ? "\uE923" : "\uE922";
        };
        var workArea = SystemParameters.WorkArea;
        if (workArea.Height < Height) Height = Math.Max(MinHeight, workArea.Height - 10);
        if (workArea.Width < Width) Width = Math.Max(MinWidth, workArea.Width - 10);
        searchDelay.Tick += (_, _) => Filter();
    }

    private void Minimize(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void Maximize(object sender, RoutedEventArgs e) => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    private void Quit(object sender, RoutedEventArgs e) => Close();
    private void OnClosing(object sender, CancelEventArgs e)
    {
        if (operation == null) return;
        e.Cancel = true;
        closeAfterCancel = true;
        Cancel();
    }

    private void ToHome(object sender, RoutedEventArgs e)
    {
        if (page == Page.Browse)
        {
            archivePassword = null;
            archive = null;
            members.Clear();
        }
        Navigate(Page.Home);
    }
    private void ToOpen(object sender, RoutedEventArgs e) => Navigate(lastOpen);
    private void ToPack(object sender, RoutedEventArgs e) => Navigate(Page.Pack);
    private void ToHistory(object sender, RoutedEventArgs e) => Navigate(Page.History);

    private void Navigate(Page next)
    {
        page = next;
        if (page is not (Page.Pack or Page.History)) lastOpen = page;
        var browse = page == Page.Browse;
        var pack = page == Page.Pack;
        var batch = page == Page.Batch;
        bool work = browse || pack || batch;
        OpenTab.Tag = !pack && page != Page.History ? "active" : null;
        PackTab.Tag = pack ? "active" : null;
        HistoryTab.Tag = page == Page.History ? "active" : null;
        Home.Visibility = VisibleWhen(page == Page.Home);
        History.Visibility = VisibleWhen(page == Page.History);
        Work.Visibility = VisibleWhen(work);
        if (page == Page.History) EmptyHistory.Visibility = VisibleWhen(log.Count == 0);
        Feedback("준비됨");
        Title = browse ? Path.GetFileName(archive!.FilePath) + "  ·  모아집" : "모아집";
        refreshing = true;
        searchDelay.Stop();
        if (work || Work.Children.Count != 0)
        {
            Query.Clear();
            Watermark.Visibility = Visibility.Visible;
            ClearSearch.Visibility = Visibility.Collapsed;
            Files.ItemsSource = null;
        }
        if (work)
        {
            bool canDecode = browse && archive!.Format is "ZIP" or "ALZ" or "EGG" or "TAR" or "RAR"
                or "ARC" or "ARJ" or "ACE" or "BH" or "UU" or "UUE" or "XXE" or "GZIP" or "PMA" or "PEA" or "ZPAQ" or "CHM";
            NameEncoding.Visibility = VisibleWhen(canDecode);
            if (canDecode)
            {
                if (NameEncoding.Items.Count == 0) AddEncodings(NameEncoding, false);
                SelectCodePage(NameEncoding, nameCodePage);
            }
            ArchiveTools.Visibility = FindBox.Visibility = ViewTools.Visibility = VisibleWhen(browse);
            AddTools.Visibility = EditTools.Visibility = VisibleWhen(!browse);
            AddDirectory.Visibility = PackOptions.Visibility = VisibleWhen(pack);
            ExtractOptions.Visibility = VisibleWhen(!pack);
            BackButton.Visibility = VisibleWhen(!pack);
            UnpackTar.Visibility = VisibleWhen(browse ? Archives.IsCompressedTar(archive!.FilePath) :
                batch && batchFiles.Any(item => Archives.IsCompressedTar(item.FullName)));
            TargetLabel.Text = pack ? "저장할 파일" : "풀 위치";
            Destination.Text = pack ? packTarget : batch ? batchTarget : browseTarget;
            Destination.CaretIndex = Destination.Text.Length;
            Headline.Text = browse ? Path.GetFileName(archive!.FilePath) : batch ? "한꺼번에 풀기" : "새로 압축";
            Headline.ToolTip = browse ? archive!.FilePath : null;
            StartButton.Glyph = Resource<Geometry>(pack ? "Pack" : "Extract");
            Files.ItemsSource = new ListCollectionView(Items);
        }
        refreshing = false;
        if (work) UpdateWork();
    }

    private void UpdateWork()
    {
        if (refreshing || page is Page.Home or Page.History) return;
        ZipVolumeStyle.Visibility = VisibleWhen(page == Page.Pack && Extension == ".zip" && Volumes.SelectedIndex > 0);
        int count = Files.Items.Count, selected = Files.SelectedItems.Count;
        EmptyList.Visibility = VisibleWhen(count == 0);
        EmptyHint.Text = page switch
        {
            Page.Pack => "압축할 파일과 폴더를 끌어 놓으세요.",
            Page.Batch => "풀려는 압축 파일을 끌어 놓으세요.",
            _ => members.Count == 0 ? "비어 있는 압축 파일입니다." : "일치하는 파일이 없습니다."
        };
        StartButton.IsEnabled = count > 0;
        RemoveButton.IsEnabled = selected > 0;
        Deselect.IsEnabled = selected > 0;
        PreviewButton.IsEnabled = selected == 1 && Files.SelectedItem is FileRow row && row.Previewable;
        string stats = $"{count:N0}개 항목";
        if (page == Page.Browse)
        {
            bool filtered = !string.IsNullOrWhiteSpace(Query.Text);
            var a = archive!;
            string selection = selected == 0 ? "" : $"    ·    {selected:N0}개 선택";
            Summary.Text = $"{a.Format}    ·    {(filtered ? $"검색 결과 {count:N0}개" : stats)}    ·    압축 {HumanSize(a.PackedSize)}    ·    원본 {unpackedText}{selection}";
            StartButton.Content = selected > 0 ? $"선택 풀기 ({selected:N0})" : filtered ? "검색 결과 풀기" : "모두 풀기";
        }
        else
        {
            Summary.Text = page == Page.Pack ? $"{stats}    ·    {PackHint()}" :
                $"압축 파일 {count:N0}개    ·    앞에서부터 하나씩 풀고 결과를 기록합니다.";
            StartButton.Content = page == Page.Pack ? "압축 시작" : "모두 풀기";
        }
        ExtractHint.Text = UnpackTar.Visibility == Visibility.Visible && UnpackTar.IsChecked == true ?
            "중간 TAR 파일은 자동으로 지웁니다." : Smart.IsChecked == true ?
            "단일 항목은 그대로, 여러 항목은 새 폴더에 풉니다." : "압축 파일 이름으로 새 폴더를 만듭니다.";
    }

    private void UpdateOptions(object sender, RoutedEventArgs e) => UpdateWork();
    private void SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateWork();
    private void ClearSelection(object sender, RoutedEventArgs e) => Files.UnselectAll();
    private void SearchChanged(object sender, TextChangedEventArgs e)
    {
        if (refreshing || page != Page.Browse) return;
        Watermark.Visibility = VisibleWhen(Query.Text.Length == 0);
        ClearSearch.Visibility = VisibleWhen(Query.Text.Length != 0);
        searchDelay.Stop();
        searchDelay.Start();
    }
    private void Filter()
    {
        searchDelay.Stop();
        if (page != Page.Browse) return;
        string term = Query.Text.Trim();
        Files.UnselectAll();
        ((ListCollectionView)Files.ItemsSource).Filter = term.Length == 0 ? null : row => ((FileRow)row).FullName.IndexOf(term, StringComparison.OrdinalIgnoreCase) >= 0;
        UpdateWork();
    }
    private void ResetSearch(object sender, RoutedEventArgs e) { Query.Clear(); Query.Focus(); }
    private void DoubleClickRow(object sender, MouseButtonEventArgs e)
    {
        if (page != Page.Browse || Files.SelectedItem is not FileRow selected ||
            ItemsControl.ContainerFromElement(Files, e.OriginalSource as DependencyObject) is not DataGridRow) return;
        if (selected.DirectoryItem) Query.Text = selected.FullName + "\\";
        else if (selected.Previewable) Preview(sender, e);
        else Feedback("이 형식은 압축을 푼 후 열 수 있습니다.");
    }

    private string PackHint() => Extension switch
    {
        ".egg" => "EGG로 저장합니다. 분할하면 .vol1.egg부터 시작합니다.",
        ".zip" when Volumes.SelectedIndex > 0 => "위에서 ZIP 분할 방식을 선택하세요.",
        ".moa" when Level.SelectedIndex == (int)PackLevel.Maximum => "모아집 전용  ·  같은 데이터는 한 번만 저장합니다.",
        ".moa" => "모아집 전용  ·  암호가 필요하면 7Z를 선택하세요.",
        ".7z" when Level.SelectedIndex == (int)PackLevel.Turbo => "7-Zip 호환  ·  압축 속도를 우선합니다.",
        ".7z" when Encrypt.IsChecked == true => "파일 이름도 암호화합니다.",
        ".7z" => "7-Zip 호환  ·  더 작은 파일은 최대 압축을 선택하세요.",
        _ => "파일과 폴더를 함께 추가할 수 있습니다."
    };

    private void SetPackOptions(bool newFormat)
    {
        bool encrypted = Encrypt.IsChecked == true;
        bool turbo = (Extension is ".7z" or ".moa") && !encrypted;
        MoaOption.IsEnabled = !encrypted;
        EggOption.IsEnabled = !encrypted;
        Encrypt.IsEnabled = Extension is ".zip" or ".7z";
        TurboOption.Visibility = VisibleWhen(turbo);
        TurboOption.IsEnabled = turbo;
        if (newFormat && turbo) Level.SelectedIndex = (int)PackLevel.Turbo;
        else if (!turbo && Level.SelectedIndex == (int)PackLevel.Turbo)
            Level.SelectedIndex = (int)PackLevel.Normal;
        UpdateWork();
    }

    private void EncryptionChanged(object sender, RoutedEventArgs e) => SetPackOptions(false);

    private void FormatChanged(object sender, SelectionChangedEventArgs e)
    {
        SetPackOptions(true);
        if (page != Page.Pack || string.IsNullOrWhiteSpace(packTarget)) return;
        try { Destination.Text = Path.ChangeExtension(packTarget, Extension); }
        catch (ArgumentException) { Feedback("저장 경로를 확인해 주세요.", "Error"); }
    }
    private void TargetChanged(object sender, TextChangedEventArgs e)
    {
        if (!Destination.IsKeyboardFocused) Destination.CaretIndex = Destination.Text.Length;
        if (refreshing) return;
        if (page == Page.Pack) packTarget = Destination.Text;
        if (page == Page.Batch) batchTarget = Destination.Text;
        if (page == Page.Browse) browseTarget = Destination.Text;
    }

    private void ChangeDestination(object sender, RoutedEventArgs e) => Guard(() =>
    {
        if (page == Page.Pack)
        {
            var picker = new SaveFileDialog
            {
                Title = "새 압축 파일 저장", AddExtension = true,
                Filter = "ZIP 파일|*.zip|7Z 파일|*.7z" + (Encrypt.IsChecked == true ? "" : "|MOA 파일|*.moa|EGG 파일|*.egg"),
                FileName = Path.GetFileName(packTarget), FilterIndex = Format.SelectedIndex + 1, OverwritePrompt = false,
                InitialDirectory = string.IsNullOrWhiteSpace(packTarget) ? "" : Path.GetDirectoryName(packTarget)
            };
            if (picker.ShowDialog(this) == true)
            {
                Format.SelectedIndex = picker.FilterIndex - 1;
                Destination.Text = Path.ChangeExtension(picker.FileName, Extension);
            }
        }
        else
        {
            string? dir = Desktop.PickFolder(this, "압축을 풀 위치 선택", Destination.Text);
            if (dir != null) Destination.Text = dir;
        }
    });

    private static string AvailableName(string path, string extension)
    {
        string candidate = path + extension;
        int count = 2;
        int start = path.LastIndexOf(" (", StringComparison.Ordinal);
        if (start > path.LastIndexOf('\\') && path.EndsWith(")", StringComparison.Ordinal) &&
            int.TryParse(path.Substring(start + 2, path.Length - start - 3), out int previous) && previous is >= 2 and < int.MaxValue)
        {
            path = path.Substring(0, start);
            count = previous + 1;
        }
        while (File.Exists(Native.ExtendedPath(candidate)) || Directory.Exists(Native.ExtendedPath(candidate)) ||
               File.Exists(Native.ExtendedPath(candidate + ".001"))) candidate = $"{path} ({count++}){extension}";
        return candidate;
    }
    private void AddInputs(Page mode, IEnumerable<string> paths)
    {
        if (mode == Page.Batch) paths = GroupVolumes(paths);
        var list = mode == Page.Pack ? packFiles : batchFiles;
        string Key(string path) => mode == Page.Batch ? VolumeNames.First(path) : path;
        var existing = new HashSet<string>(list.Select(x => Key(x.FullName)), StringComparer.OrdinalIgnoreCase);
        var items = paths.Select(Path.GetFullPath).Where(p => existing.Add(Key(p))).Select(p => new FileRow(p)).ToList();
        if (mode == Page.Batch && items.Any(x => x.DirectoryItem)) throw new IOException("폴더 대신 압축 파일을 선택해 주세요.");
        if (items.Count > 0)
        {
            var first = items[0];
            if (mode == Page.Pack && packTarget.Length == 0)
            {
                string name = first.DirectoryItem ? first.Name : Path.GetFileNameWithoutExtension(first.Name);
                if (string.IsNullOrWhiteSpace(name)) name = "새 압축 파일";
                packTarget = AvailableName(Path.Combine(first.Folder, name), Extension);
            }
            if (mode == Page.Batch && batchTarget.Length == 0) batchTarget = first.Folder;
            list.AddRange(items);
        }
        Navigate(mode);
    }

    // Keep the actual input path. Opening a stray .z02 must never silently
    // open an unrelated ordinary .zip that happens to have the same stem.
    internal static string[] GroupVolumes(IEnumerable<string> paths)
    {
        return paths.GroupBy(VolumeNames.First, StringComparer.OrdinalIgnoreCase)
            .Select(set => set.OrderByDescending(VolumeNames.Ordinal).First()).ToArray();
    }
    private void Remove(object sender, RoutedEventArgs e)
    {
        var selection = new HashSet<FileRow>(Files.SelectedItems.Cast<FileRow>());
        Items.RemoveAll(selection.Contains);
        if (Items.Count == 0) Clear(sender, e);
        else Navigate(page);
    }
    private void Clear(object sender, RoutedEventArgs e)
    {
        if (page == Page.Pack) { packFiles.Clear(); packTarget = ""; Encrypt.IsChecked = false; }
        if (page == Page.Batch) { batchFiles.Clear(); batchTarget = ""; }
        Navigate(page);
    }

    private string[] PickFiles(bool archives, string title)
    {
        var picker = new OpenFileDialog { Title = title, Multiselect = true, CheckFileExists = true,
            Filter = archives ? Desktop.Filter : "모든 파일|*.*" };
        return picker.ShowDialog(this) == true ? picker.FileNames : Array.Empty<string>();
    }
    private void OpenZone(object sender, MouseButtonEventArgs e) => ChooseArchives(sender, e);
    private async void ChooseArchives(object sender, RoutedEventArgs e)
    {
        string[] paths = GroupVolumes(PickFiles(true, "압축 파일 열기"));
        if (paths.Length == 1) await Browse(paths[0]);
        else if (paths.Length > 1) Guard(() => { batchFiles.Clear(); batchTarget = ""; AddInputs(Page.Batch, paths); });
    }
    private void ChooseBatch(object sender, RoutedEventArgs e) => Navigate(Page.Batch);
    private void AddFiles(object sender, RoutedEventArgs e)
    {
        var paths = PickFiles(page == Page.Batch, page == Page.Batch ? "압축 파일 추가" : "압축할 파일 추가");
        if (paths.Length > 0) Guard(() => AddInputs(page, paths));
    }
    private void AddFolder(object sender, RoutedEventArgs e) => Guard(() =>
    {
        string? dir = Desktop.PickFolder(this, "압축할 폴더 추가");
        if (dir != null) AddInputs(Page.Pack, new[] { dir });
    });

    private void DragFiles(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        e.Handled = true;
        e.Effects = operation == null ? DragDropEffects.Copy : DragDropEffects.None;
        DragLayer.Visibility = VisibleWhen(operation == null);
        DropHint.Text = page == Page.Pack ? "압축 목록에 추가" : page == Page.Batch ? "풀 목록에 추가" : "여기에 놓아 파일 열기 또는 압축하기";
    }
    private void LeaveFiles(object sender, DragEventArgs e) => DragLayer.Visibility = Visibility.Collapsed;
    private async void DropFiles(object sender, DragEventArgs e)
    {
        DragLayer.Visibility = Visibility.Collapsed;
        if (operation != null || e.Data.GetData(DataFormats.FileDrop) is not string[] paths) return;
        e.Handled = true;
        if (page is Page.Pack or Page.Batch) Guard(() => AddInputs(page, paths));
        else await AcceptArgs(paths);
    }

    internal async Task AcceptArgs(string[] args)
    {
        if (args.Length == 0) return;
        string action = args[0].StartsWith("--", StringComparison.Ordinal) ? args[0] : "";
        try
        {
            string[] paths = args.Skip(action == "" ? 0 : 1).Select(Path.GetFullPath).ToArray();
            if (paths.Length == 0) return;
            if (action == "--pack" || (action == "" && paths.Any(f => !Desktop.IsArchive(f) || Directory.Exists(f))))
            {
                AddInputs(Page.Pack, paths);
                return;
            }
            paths = GroupVolumes(paths);
            if (action == "--test") { await BatchJob(paths, true); return; }
            if (action == "--extract")
            {
                AddInputs(Page.Batch, paths);
                await BatchJob(paths, false);
                return;
            }
            if (paths.Length == 1) await Browse(paths[0]);
            else AddInputs(Page.Batch, paths);
        }
        catch (Exception ex) { ShowError(ex); }
    }

    private void Shortcut(object sender, KeyEventArgs e)
    {
        if (operation != null)
        {
            if (e.Key == Key.Escape) { Cancel(); e.Handled = true; }
            return;
        }
        if (Keyboard.Modifiers == ModifierKeys.Control)
        {
            switch (e.Key)
            {
                case Key.O: ChooseArchives(sender, e); break;
                case Key.N: ToPack(sender, e); break;
                case Key.F when page == Page.Browse: Query.Focus(); Query.SelectAll(); break;
                case Key.Enter when Work.IsVisible && StartButton.IsEnabled: RunJob(sender, e); break;
                default: return;
            }
        }
        else if (Keyboard.Modifiers == ModifierKeys.None)
        {
            switch (e.Key)
            {
                case Key.F1: Help(sender, e); break;
                case Key.Delete when page is Page.Pack or Page.Batch && Files.IsKeyboardFocusWithin: Remove(sender, e); break;
                case Key.Enter when page == Page.Browse && Files.IsKeyboardFocusWithin && PreviewButton.IsEnabled: Preview(sender, e); break;
                case Key.Escape when page == Page.Browse && Query.Text.Length != 0: Query.Clear(); break;
                case Key.Escape when page == Page.Browse && Files.SelectedItems.Count > 0: Files.UnselectAll(); break;
                default: return;
            }
        }
        else return;
        e.Handled = true;
    }
}
