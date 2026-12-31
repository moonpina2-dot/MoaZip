using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using MoaZip;

internal static class AssociationTests
{
    private static void Check(bool condition, string label)
    {
        if (!condition) throw new InvalidOperationException(label);
        Console.WriteLine("PASS  " + label);
    }

    public static async Task Run(MainWindow owner, string temp, string snapshots)
    {
        // This key is not connected to HKCU\Software\Classes, Explorer or Windows Settings.
        string sandbox = @"Software\MoaZip.Tests." + Guid.NewGuid().ToString("N");
        try
        {
            using var root = Registry.CurrentUser.CreateSubKey(sandbox);
            await Verify(owner, root, temp, snapshots);
        }
        finally { Registry.CurrentUser.DeleteSubKeyTree(sandbox, false); }
    }

    private static async Task Verify(MainWindow owner, RegistryKey root, string temp, string snapshots)
    {
        const string registered = @"Software\RegisteredApplications";
        const string capabilities = @"Software\MoaZip\Capabilities";
        const string handler = @"Software\Classes\MoaZip.Archive";
        const string command = handler + @"\shell\open\command";
        const string menuBase = @"Software\Classes\SystemFileAssociations\";
        const string moaMenu = menuBase + @".moa\shell\MoaZip.Open\command";
        const string zipMenu = menuBase + @".zip\shell\MoaZip.Extract\command";
        const string zip = @"Software\Classes\.zip";
        const string userChoice = @"Software\Microsoft\Windows\CurrentVersion\Explorer\FileExts\.zip\UserChoice";
        const string general = "ms-settings:defaultapps";
        string deepLink = general + "?registeredAppUser=" + Uri.EscapeDataString("모아집");
        string Read(string key, string name = "")
        {
            using var item = root.OpenSubKey(key);
            return item?.GetValue(name) as string;
        }
        using (var item = root.CreateSubKey(userChoice)) item.SetValue("ProgId", "Other.Zip");
        using (var item = root.CreateSubKey(zip)) item.SetValue("", "Other.Zip");
        using (var item = root.CreateSubKey(zip + @"\OpenWithProgids")) item.SetValue("Other.Zip", "");
        using (var item = root.CreateSubKey(registered)) item.SetValue("Other", "Existing");
        bool Preserved() => Read(zip) == "Other.Zip" && Read(userChoice, "ProgId") == "Other.Zip" &&
            Read(zip + @"\OpenWithProgids", "Other.Zip") == "" && Read(registered, "Other") == "Existing";

        var launches = new List<string>();
        var pickers = new List<string>();
        int notifications = 0;
        string exe = Desktop.Executable;
        string[] bandizip = { ".7z", ".rar", ".tar", ".tgz", ".bz2", ".xz", ".gz", ".zst" };
        var owners = bandizip.ToDictionary(ext => ext, _ => DefaultApp.Bandizip);
        owners[".zip"] = DefaultApp.MoaZip;
        owners[".unrelated"] = DefaultApp.Bandizip; // Unsupported even though Bandizip owns it.
        var apps = new Associations(root, exe, () => notifications++, launches.Add, true,
            ext => owners.TryGetValue(ext, out var app) ? app : DefaultApp.Other,
            (ext, token) => { pickers.Add(ext); return Task.FromResult(true); });
        var dialog = owner.SettingsDialog(apps, false, enabled => Desktop.SetMenu(root, enabled));
        dialog.WindowStartupLocation = WindowStartupLocation.Manual;
        dialog.ShowActivated = dialog.ShowInTaskbar = false;
        dialog.Left = -5000;
        dialog.Top = -2000;
        dialog.Show();
        try
        {
            await dialog.Dispatcher.InvokeAsync(dialog.UpdateLayout, DispatcherPriority.ApplicationIdle);
            T Control<T>(string name) where T : FrameworkElement => (T)LogicalTreeHelper.FindLogicalNode(dialog, name);
            var open = Control<Button>("OpenDefaultApps");
            var remove = Control<Button>("RemoveRegistration");
            var status = Control<TextBlock>("RegistrationStatus");
            var explorer = Control<CheckBox>("ExplorerMenu");
            var guide = Control<Button>("StartGuide");
            var stop = Control<Button>("StopGuide");
            var refresh = Control<Button>("RefreshOwners");
            var pin = Control<CheckBox>("PinGuide");
            var choices = Control<WrapPanel>("BandizipFormats");
            var count = Control<TextBlock>("GuideStatus");
            Check(Associations.Classify("Bandizip.7z") == DefaultApp.Bandizip &&
                  Associations.Classify(@"Applications\BANDIZIP.exe") == DefaultApp.Bandizip &&
                  Associations.Classify(@"C:\Tools\Bandizip.exe") == DefaultApp.Bandizip &&
                  Associations.Classify(@"Applications\MoaZip.exe") == DefaultApp.MoaZip &&
                  Associations.Classify("MoaZip.Archive") == DefaultApp.MoaZip &&
                  Associations.Classify("BandizipBackup.exe") == DefaultApp.Other,
                  "Recognize Windows default handlers by ProgID and program name");
            Check(open.IsVisible && !remove.IsVisible && status.Text == "미등록" && Read(moaMenu) == null &&
                  apps.State == Registration.Missing && launches.Count == 0 && notifications == 0, "Settings start without side effects");
            Check(choices.Children.Count == bandizip.Length && choices.Children.OfType<CheckBox>()
                .All(c => bandizip.Contains((string)c.Content) && c.IsChecked == true),
                "Preselect supported Bandizip extensions only");
            if (snapshots != null)
            {
                var body = (Border)dialog.Content;
                var bmp = new RenderTargetBitmap((int)body.ActualWidth, (int)body.ActualHeight, 96, 96, PixelFormats.Pbgra32);
                bmp.Render(body);
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(bmp));
                using var file = File.Create(Path.Combine(snapshots, "settings.png"));
                encoder.Save(file);
            }

            var rar = choices.Children.OfType<CheckBox>().Single(c => (string)c.Content == ".rar");
            rar.IsChecked = false;
            rar.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            pin.IsChecked = true;
            pin.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(pin.IsVisible && dialog.Topmost && guide.Content.ToString().Contains("7개"),
                "Pin the selected formats before opening Windows Settings");
            guide.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            dialog.UpdateLayout();
            Check(apps.State == Registration.Current && status.Text == "후보 등록됨" && remove.IsVisible &&
                  launches.Single() == deepLink && notifications == 1 && Read(moaMenu) == null &&
                  Read(registered, "모아집") == capabilities && Read(capabilities, "ApplicationName") == "모아집" &&
                  !string.IsNullOrWhiteSpace(Read(capabilities, "ApplicationDescription")) &&
                  Read(command) == $"\"{exe}\" --open \"%1\"" && Preserved(), "Register candidate and open per-user settings");
            Check(Desktop.IsArchive("example.MOA") && Desktop.Extensions.All(ext =>
                Read(capabilities + @"\FileAssociations", ext) == "MoaZip.Archive" &&
                Read(@"Software\Classes\" + ext + @"\OpenWithProgids", "MoaZip.Archive") == ""),
                "All archive types offered without replacing defaults");
            Check(stop.IsVisible && choices.Children.Count == 7 && count.Text.Contains("반디집 7개") &&
                choices.Children.OfType<TextBlock>().All(c => !c.Text.Contains(".rar")), "Track chosen file types only");
            Check(pickers.SequenceEqual(new[] { ".7z" }), "Only the first pending extension is opened");
            const string group = "SystemSettings_DefaultApps_App_User_모아집.7zDefaultAssociation_ButtonEntityItem";
            Check(DefaultChooser.Matches(group, ".7z, 반디집", ".7z") &&
                !DefaultChooser.Matches(group, ".7zip, 반디집", ".7z") &&
                !DefaultChooser.Matches(group.Replace("모아집", "Other"), ".7z, 반디집", ".7z"),
                "Only match MoaZip settings and the exact extension row");
            owners[".7z"] = DefaultApp.MoaZip;
            owners[".tgz"] = DefaultApp.Other;
            refresh.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(count.Text.Contains("모아집 1개") && count.Text.Contains("반디집 5개") &&
                  count.Text.Contains("기타 1개") && launches.Count == 1 && Preserved(),
                  "Progress reflects verified effective defaults, not the launch count");
            Check(pickers.SequenceEqual(new[] { ".7z", ".bz2" }), "Advance once the selected default changes");
            stop.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            dialog.UpdateLayout();
            Check(!stop.IsVisible && !dialog.Topmost && choices.Children.Count == 6 && notifications == 1 &&
                  launches.Count == 1 && Preserved(), "Cancel guide without changing defaults or reopening Settings");
            foreach (var ext in bandizip) owners[ext] = DefaultApp.MoaZip;
            refresh.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(choices.Children.Count == 0 && !guide.IsVisible && open.IsVisible, "No migration action when all handlers changed");
            explorer.IsChecked = true;
            explorer.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            open.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(Read(moaMenu) == $"\"{exe}\" --open \"%1\"" && Read(zipMenu) == $"\"{exe}\" --extract \"%1\"" &&
                  notifications == 1 && launches.Count == 2 && launches[1] == deepLink, "Independent menu and repeat settings launch");

            string movedExe = Path.Combine(temp, "다른 위치", "MoaZip.exe");
            Directory.CreateDirectory(Path.GetDirectoryName(movedExe));
            File.Copy(exe, movedExe);
            var moved = new Associations(root, movedExe, () => notifications++, launches.Add, false);
            Check(moved.State == Registration.Outdated, "Detect stale registration after moving app");
            moved.RegisterAndOpen();
            Check(Read(command) == $"\"{movedExe}\" --open \"%1\"" && launches.Last() == general &&
                  notifications == 2 && moved.State == Registration.Current && Preserved(), "Repair path and use older Windows settings");
            var retry = new Associations(root, movedExe, () => notifications++, uri =>
            {
                launches.Add(uri);
                if (uri == deepLink) throw new Win32Exception();
            }, true);
            retry.RegisterAndOpen();
            Check(launches[launches.Count - 2] == deepLink && launches.Last() == general &&
                  !Associations.HasAppPage(19045, 9999) && !Associations.HasAppPage(22000, 1816) &&
                  Associations.HasAppPage(22000, 1817) && Associations.HasAppPage(22621, 1555) &&
                  Associations.HasAppPage(26100, 0), "Default Apps URI fallback and supported Windows builds");

            var blocked = new Associations(root, movedExe, () => notifications++, _ => throw new Win32Exception(), false);
            bool guided = false;
            try { blocked.RegisterAndOpen(); }
            catch (IOException error) { guided = error.Message.Contains("기본 앱"); }
            Check(guided && moved.State == Registration.Current && Preserved(), "Settings unavailable leaves registration intact");

            remove.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(apps.State == Registration.Missing && Read(registered, "모아집") == null && Read(command) == null &&
                  status.Text == "미등록" && Preserved() && Read(moaMenu) != null && notifications == 3, "Remove only MoaZip registration");
            explorer.IsChecked = false;
            explorer.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(Read(moaMenu) == null && Read(zipMenu) == null && Preserved(), "Remove context menu independently");
            if (Desktop.RetiredExtensions.FirstOrDefault() is string old)
            {
                const string formats = capabilities + @"\FileAssociations";
                var candidates = @"Software\Classes\" + old + @"\OpenWithProgids";
                moved.RegisterAndOpen();
                using (var item = root.CreateSubKey(formats)) item.SetValue(old, "MoaZip.Archive");
                using (var item = root.CreateSubKey(candidates))
                {
                    item.SetValue("MoaZip.Archive", "");
                    item.SetValue("Other.Handler", "");
                }
                Check(moved.State == Registration.Outdated, "Recognize retired archive candidates");
                moved.RegisterAndOpen();
                Check(moved.State == Registration.Current && Read(formats, old) == null &&
                      Read(candidates, "MoaZip.Archive") == null && Read(candidates, "Other.Handler") == "" &&
                      Preserved(), "Clean up only MoaZip's retired candidates when updating");
                moved.Remove();
            }
        }
        finally { dialog.Close(); }
    }
}
