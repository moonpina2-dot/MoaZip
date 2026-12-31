using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using MoaZip;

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

    private static async Task CheckPreview(bool image)
    {
        bool rendered = false;
        var inspect = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
        inspect.Tick += (_, _) =>
        {
            var dialog = window.OwnedWindows.Cast<Window>().FirstOrDefault();
            if (dialog == null || !dialog.IsLoaded) return;
            var content = ((Border)dialog.Content).Child;
            rendered = image ? content is Image { Source: BitmapImage { PixelWidth: 8 } } :
                content is TextBox { IsReadOnly: true, Text: "서울에서 출발" };
            inspect.Stop();
            dialog.Close();
        };
        inspect.Start();
        try
        {
            Click("PreviewButton");
            await WaitForJob();
            Check(rendered, image ? "Image preview" : "Text preview");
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
    }

    [STAThread]
    private static int Main(string[] args)
    {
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
