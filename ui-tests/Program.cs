using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using MoaZip;
using MoaZip.Core;

// Drive the built WPF window, not a separate mock of its event handlers.
// Pass a directory if PNG snapshots of the window are useful during development.
internal static class Program
{
    private static MainWindow window;
    private static string snapshots;
    private static T Element<T>(string name)
    {
        if (window.FindName(name) is T element) return element;
        foreach (string panel in new[] { "Work", "History", "Busy" })
        {
            var page = (Grid)window.FindName(panel);
            if (page.Children.Count != 0 && ((FrameworkElement)page.Children[0]).FindName(name) is T item)
                return item;
        }
        throw new InvalidOperationException("Missing control " + name);
    }

    private static void Check(bool success, string message)
    {
        if (!success) throw new InvalidOperationException(message);
        Console.WriteLine("PASS  " + message);
    }

    private static void Click(string name)
    {
        var button = Element<Button>(name);
        if (!button.IsEnabled || !button.IsVisible) throw new InvalidOperationException($"Inactive button {name} enabled={button.IsEnabled} visible={button.IsVisible}");
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }

    private static async Task WaitForJob()
    {
        var timer = Stopwatch.StartNew();
        while (Element<Grid>("Busy").IsVisible)
        {
            if (timer.Elapsed.TotalSeconds > 30) throw new TimeoutException();
            await Task.Delay(25);
        }
        await window.Dispatcher.InvokeAsync(() => window.UpdateLayout(), DispatcherPriority.ApplicationIdle);
    }

    private static async Task View(string name)
    {
        await WaitForJob();
        if (snapshots == null) return;
        var panel = Element<Grid>("FrameRoot");
        var bmp = new RenderTargetBitmap((int)panel.ActualWidth, (int)panel.ActualHeight, 96, 96, PixelFormats.Pbgra32);
        bmp.Render(panel);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bmp));
        using var file = File.Create(Path.Combine(snapshots, name + ".png"));
        encoder.Save(file);
    }

    private static Task Send(params string[] paths) =>
        (Task)typeof(MainWindow).GetMethod("AcceptArgs", BindingFlags.NonPublic | BindingFlags.Instance)
            .Invoke(window, new object[] { paths });

    private static async Task CheckPreview(bool image, bool checkEncoding = false)
    {
        bool rendered = false;
        var inspect = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
        inspect.Tick += (_, _) =>
        {
            var dialog = window.OwnedWindows.Cast<Window>().FirstOrDefault();
            if (dialog == null || !dialog.IsLoaded) return;
            var content = ((Border)dialog.Content).Child;
            rendered = image ? content is Image { Source: BitmapImage { PixelWidth: 8 } } :
                LogicalTreeHelper.FindLogicalNode(content, "PreviewText") is TextBox { IsReadOnly: true, Text: "서울에서 출발" };
            if (rendered && checkEncoding)
            {
                var picker = (ComboBox)LogicalTreeHelper.FindLogicalNode(content, "TextEncoding");
                var text = (TextBox)LogicalTreeHelper.FindLogicalNode(content, "PreviewText");
                picker.SelectedIndex = 1;
                rendered = text.Text.Length == 0;
                picker.SelectedIndex = 2;
                rendered &= text.Text == "서울에서 출발";
            }
            inspect.Stop();
            dialog.Close();
        };
        inspect.Start();
        try
        {
            Click("PreviewButton");
            await WaitForJob();
            Check(rendered, image ? "Image preview" : checkEncoding ? "CP949 text preview and encoding recovery" : "Text preview");
        }
        finally { inspect.Stop(); }
    }

    private static async Task Run(string root)
    {
        await View("home");
        await AssociationTests.Run(window, root, snapshots);
        window.Width = window.MinWidth;
        window.Height = window.MinHeight;
        await View("small");
        Check(Element<Grid>("Work").Children.Count == 0, "Home defers the file list and pack settings");
        Check(Element<Grid>("History").Children.Count == 0 && Element<Grid>("Busy").Children.Count == 0,
            "Home defers history and progress UI");
        Click("PackTab");
        await WaitForJob();
        await View("empty");
        Check(!Element<Button>("StartButton").IsEnabled, "Disabled for empty list");
        var folder = Directory.CreateDirectory(Path.Combine(root, "여행 자료")).FullName;
        string notes = Path.Combine(folder, "일정표.txt");
        File.WriteAllText(notes, "서울에서 출발");
        File.WriteAllBytes(Path.Combine(folder, "녹음.mp3"), new byte[268956]);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(BitmapSource.Create(8, 8, 96, 96, PixelFormats.Bgra32, null, new byte[256], 32)));
        using (var png = File.Create(Path.Combine(folder, "풍경.png"))) encoder.Save(png);
        var extra = Path.Combine(root, "안내문.pdf");
        File.WriteAllBytes(extra, new byte[142536]);
        await Send("--pack", folder, extra);
        await View("pack-small");
        window.Width = 960;
        window.Height = 650;
        await View("pack");
        string archive = Element<TextBox>("Destination").Text;
        Click("StartButton");
        await WaitForJob();
        Check(File.Exists(archive), "Pack from mixed sources");
        Click("ResultButton");
        await WaitForJob();
        // Keep the local Windows profile path out of the published documentation.
        if (snapshots != null) Element<TextBox>("Destination").Text = @"D:\자료\여행";
        await View("browse");
        var files = Element<DataGrid>("Files");
        Check(files.Items.Count == 5 && files.SelectedItems.Count == 0, "Browse without implicit selection");
        string destination = Path.Combine(root, "풀기");
        Element<TextBox>("Destination").Text = destination;
        Element<TextBox>("Query").Text = "일정";
        await Task.Delay(260);
        await View("search");
        Check(files.Items.Count == 1 && files.SelectedItems.Count == 0, "Korean search");
        files.SelectedIndex = 0;
        Check(Element<Button>("PreviewButton").IsEnabled, "Text preview enabled");
        await CheckPreview(false);
        Click("StartButton");
        await WaitForJob();
        var extracted = Directory.GetFiles(destination, "*", SearchOption.AllDirectories);
        Check(extracted.Length == 1 && File.ReadAllText(extracted[0]) == File.ReadAllText(notes), "Selection extraction");
        Element<TextBox>("Query").Text = ".png";
        await Task.Delay(260);
        files.SelectedIndex = 0;
        await CheckPreview(true);
        Click("HistoryTab");
        await View("history");
        Check(Element<ListBox>("LogList").Items.Count == 2, "Session history");
        Click("PackTab");
        await WaitForJob();
        var format = Element<ComboBox>("Format");
        var level = Element<ComboBox>("Level");
        var encrypt = Element<CheckBox>("Encrypt");
        format.SelectedIndex = 1;
        Check(level.Text == "초고속" && encrypt.IsEnabled, "7Z defaults to Turbo");
        encrypt.IsChecked = true;
        Check(level.Text == "표준" && !Element<ComboBoxItem>("TurboOption").IsEnabled &&
            !Element<ComboBoxItem>("MoaOption").IsEnabled, "Encryption keeps compatible choices");
        encrypt.IsChecked = false;
        format.SelectedIndex = 2;
        Check(!encrypt.IsEnabled && level.Text == "초고속" &&
            Element<TextBox>("Destination").Text.EndsWith(".moa"), "MOA destination and options");
        format.SelectedIndex = 0;
        Check(encrypt.IsEnabled && level.Text == "표준", "ZIP restores standard compression");
        format.SelectedIndex = 1;
        Element<ComboBox>("Volumes").SelectedIndex = 1;
        Check(files.Items.Count == 2, "No stale search on switching views");
        var split = Path.ChangeExtension(archive, ".7z") + ".001";
        Element<TextBox>("Destination").Text = Path.ChangeExtension(archive, ".7z");
        Click("StartButton");
        await WaitForJob();
        Check(File.Exists(split), "7Z volume creation");
        await Send("--test", archive, split);
        Check(Element<ListBox>("LogList").Items.Count == 5, "Batch test history");
        Check(Element<TextBlock>("Status").Text.Contains("2개 완료"), "Batch integrity");
        Click("PackTab");
        await WaitForJob();
        format.SelectedIndex = 2;
        level.SelectedIndex = 3;
        Element<ComboBox>("Volumes").SelectedIndex = 0;
        string moa = Path.ChangeExtension(archive, ".moa");
        Element<TextBox>("Destination").Text = moa;
        Click("StartButton");
        await WaitForJob();
        Check(File.Exists(moa), "MOA maximum compression from WPF");
        Click("ResultButton");
        await WaitForJob();
        Check(files.Items.Count == 5 && Element<TextBlock>("Summary").Text.StartsWith("MOA"), "MOA browse");
        Element<TextBox>("Query").Text = "일정";
        await Task.Delay(260);
        files.SelectedIndex = 0;
        await CheckPreview(false);
        await CheckParts(root);
        await CheckTransientLock(root);
    }

    private static async Task CheckTransientLock(string root)
    {
        string file = Path.Combine(root, "잠시 사용 중.tmp"), target = file + ".done";
        File.WriteAllText(file, "모아집");
        using (var held = File.OpenRead(file))
        {
            Task moved = Task.Run(() => MoaZip.Core.Native.MoveFresh(file, target, default));
            await Task.Delay(100);
            held.Dispose();
            await moved;
        }
        Check(!File.Exists(file) && File.ReadAllText(target) == "모아집", "Retry a temporary Windows file sharing conflict");
        File.WriteAllText(file, "새 결과");
        using (var held = File.OpenRead(file))
        using (var cancel = new System.Threading.CancellationTokenSource(60))
        {
            bool cancelled = false;
            try { await Task.Run(() => MoaZip.Core.Native.MoveFresh(file, file + ".cancel", cancel.Token)); }
            catch (OperationCanceledException) { cancelled = true; }
            Check(cancelled && File.Exists(file) && !File.Exists(file + ".cancel"), "Cancel while waiting for a locked file");
        }
        try { MoaZip.Core.Native.MoveFresh(file, target, default); }
        catch (IOException) { }
        Check(File.ReadAllText(target) == "모아집" && File.ReadAllText(file) == "새 결과", "Never replace an existing target on retry");
    }

    private static async Task CheckParts(string root)
    {
        const string greeting = "모아집 한글 📁\r\n서로 다른 줄";
        foreach (int page in new[] { 65001, 1200, 1201, 12000, 12001 })
        {
            var codec = Encoding.GetEncoding(page);
            var original = codec.GetPreamble().Concat(codec.GetBytes(greeting)).ToArray();
            Check(ArchiveText.Preview(original, 0).Value == greeting, "Recognize Unicode BOM " + page);
        }
        string broken = Encoding.GetEncoding(1252).GetString(Encoding.UTF8.GetBytes("모아집"));
        byte[] mixed = Encoding.UTF8.GetBytes("정상 한글\n" + broken + ".zip");
        Check(ArchiveText.Preview(mixed, 0).Value.EndsWith(broken + ".zip") &&
            ArchiveText.Preview(mixed, ArchiveText.RepairUtf8).Value == "정상 한글\n모아집.zip" &&
            ArchiveText.Restore("깨짐 �.txt") == "깨짐 �.txt", "Opt-in reversible UTF-8 name and preview recovery");
        string emoji = Encoding.GetEncoding(28591).GetString(Encoding.UTF8.GetBytes("📦"));
        Check(ArchiveText.Restore($"폴더 📂/문서_{broken}_정상{emoji} �.txt") == "폴더 📂/문서_모아집_정상📦 �.txt" &&
            ArchiveText.Restore("문서 \u00ed\u00a0\u0080.txt") == "문서 \u00ed\u00a0\u0080.txt",
            "Repair mixed names without changing valid Hangul, emoji or missing bytes");
        var format = Element<ComboBox>("Format");
        var files = Element<DataGrid>("Files");
        var style = Element<ComboBox>("ZipVolumeStyle");
        var encoding = Element<ComboBox>("NameEncoding");
        Click("PackTab");
        await WaitForJob();
        format.SelectedIndex = 3;
        Check(!Element<CheckBox>("Encrypt").IsEnabled && Element<TextBox>("Destination").Text.EndsWith(".egg"),
            "EGG pack controls");
        string egg = Path.Combine(root, "묶음.egg");
        Element<TextBox>("Destination").Text = egg;
        Click("StartButton");
        await WaitForJob();
        Check(File.Exists(egg), "EGG creation from WPF");
        Click("ResultButton");
        await WaitForJob();
        Check(files.Items.Count == 5 && encoding.IsVisible &&
            Element<TextBlock>("Summary").Text.StartsWith("EGG"), "EGG browsing and encoding picker");

        Click("PackTab");
        await WaitForJob();
        format.SelectedIndex = 0;
        var volumes = Element<ComboBox>("Volumes");
        volumes.SelectedIndex = 1;
        Check(style.IsVisible && style.SelectedIndex == 0, "Default ZIP split style");
        ((ComboBoxItem)volumes.SelectedItem).Tag = "1"; // Use 1 MiB parts in this test.
        string large = Path.Combine(root, "분할 파일.bin");
        using (var file = File.Create(large)) file.SetLength(2300000);
        await Send("--pack", large);
        Element<ComboBox>("Level").SelectedIndex = 0;
        string zip = Path.Combine(root, "큰 파일.zip");
        string z01 = Path.ChangeExtension(zip, "z01"), z02 = Path.ChangeExtension(zip, "z02");
        Element<TextBox>("Destination").Text = zip;
        int count = files.Items.Count;
        Click("StartButton");
        await WaitForJob();
        Check(File.Exists(zip) && File.Exists(z01) && File.Exists(z02), "Create .z01, .z02 and .zip from WPF");
        await Send("--open", z02, zip, z01);
        Check(files.Items.Count == count + 3 && Element<TextBlock>("Summary").Text.StartsWith("ZIP"),
            "Open multiple ZIP pieces as a single archive");
        await Send("--test", z02, z01, egg, zip);
        Check(Element<TextBlock>("Status").Text.Contains("2개 완료"), "Test each volume set only once");
        Check(MainWindow.GroupVolumes(new[] { z02 }).Single() == z02 &&
              MainWindow.GroupVolumes(new[] { zip, z01, z02 }).Single() == z02,
            "Verify the highest selected part, even if a ZIP with the same stem exists");
        await Send(z02, large);
        Check(files.Items.Cast<FileRow>().Any(f => f.FullName == z02) &&
              !files.Items.Cast<FileRow>().Any(f => f.FullName == zip),
            "Keep actual split pieces when packing a mix of documents and archive parts");
        await Send("--pack", z01, z02, zip);
        Check(new[] { z01, z02, zip }.All(path => files.Items.Cast<FileRow>().Any(f => f.FullName == path)),
            "Keep explicitly packed parts separate");

        string japanese = Path.Combine(root, "문자.zip");
        byte[] bytes = Encoding.GetEncoding(949).GetBytes("서울에서 출발");
        using (var writer = new ZipArchive(File.Create(japanese), ZipArchiveMode.Create, false, Encoding.GetEncoding(932)))
        using (var stream = writer.CreateEntry("日本語.txt").Open()) stream.Write(bytes, 0, bytes.Length);
        await Send("--open", japanese);
        encoding.SelectedIndex = 3;
        await WaitForJob();
        Check(files.Items.Count == 1 && ((FileRow)files.Items[0]).Name == "日本語.txt", "Reload ZIP with Shift-JIS filenames");
        files.SelectedIndex = 0;
        await CheckPreview(false, true);
        string output = Path.Combine(root, "문자 결과");
        Element<TextBox>("Destination").Text = output;
        Click("StartButton");
        await WaitForJob();
        Check(File.ReadAllBytes(Path.Combine(output, "日本語.txt")).SequenceEqual(bytes), "Extract with the selected encoding");
        await Send("--open", egg);
        Check(encoding.SelectedIndex == 0, "Reset manual filename encoding on opening a different archive");
    }

    [STAThread]
    private static int Main(string[] args)
    {
        Console.OutputEncoding = new System.Text.UTF8Encoding(false);
        AppContext.SetSwitch("Switch.System.Windows.Media.ShouldRenderEvenWhenNoDisplayDevicesAreAvailable", true);
        AppContext.SetSwitch("Switch.System.Windows.Media.ShouldNotRenderInNonInteractiveWindowStation", false);
        RenderOptions.ProcessRenderMode = System.Windows.Interop.RenderMode.SoftwareOnly;
        var root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "MoaZipUI-" + Guid.NewGuid().ToString("N")));
        try
        {
            if (args.Length > 0) snapshots = Directory.CreateDirectory(args[0]).FullName;
            int exitCode = 0;
            if (Application.ResourceAssembly == null) Application.ResourceAssembly = typeof(App).Assembly;
            var app = new App();
            app.InitializeComponent();
            window = new MainWindow
            {
                ShowInTaskbar = false, ShowActivated = false,
                WindowStartupLocation = WindowStartupLocation.Manual, Left = -5000, Top = -2000
            };
            window.Show();
            window.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(async () =>
            {
                try { await Run(root.FullName); }
                catch (Exception ex) { Console.Error.WriteLine(ex); exitCode = 1; }
                finally { window.Close(); Dispatcher.ExitAllFrames(); }
            }));
            Dispatcher.Run();
            return exitCode;
        }
        finally { root.Delete(true); }
    }
}
