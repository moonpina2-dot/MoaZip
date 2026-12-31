using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.Win32;

[assembly: InternalsVisibleTo("MoaZip.UI")]

namespace MoaZip;

internal enum Registration { Missing, Current, Outdated }

// Register a candidate for this user. Windows alone chooses which app opens a file.
// The registry root and shell callbacks are injectable for isolated Windows tests.
internal sealed class Associations(RegistryKey user, string executable, Action notify,
    Action<string> launch, bool supportsAppPage)
{
    private const string Name = "모아집";
    private const string Registered = @"Software\RegisteredApplications";
    private const string Capabilities = @"Software\MoaZip\Capabilities";
    private const string ProgId = "MoaZip.Archive";
    private const string Classes = @"Software\Classes\";
    private const string Handler = Classes + ProgId;
    private const string Settings = "ms-settings:defaultapps";

    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern void SHChangeNotify(int change, uint flags, IntPtr item1, IntPtr item2);

    public static Associations ForCurrentUser() => new(Registry.CurrentUser, Desktop.Executable,
        () => SHChangeNotify(0x08000000, 0, IntPtr.Zero, IntPtr.Zero), // SHCNE_ASSOCCHANGED, SHCNF_IDLIST
        uri => Process.Start(new ProcessStartInfo(uri) { UseShellExecute = true })?.Dispose(),
        SupportsAppPage());

    private static bool SupportsAppPage()
    {
        // Framework apps without an OS compatibility manifest can report Windows 8.
        try
        {
            using var os = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
            int.TryParse(os?.GetValue("CurrentBuildNumber") as string, out int build);
            return HasAppPage(build, os?.GetValue("UBR") as int? ?? 0);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            return false;
        }
    }

    // Windows 11 21H2 and 22H2 gained the per-app link in the April 2023 update.
    internal static bool HasAppPage(int build, int revision) =>
        build > 22621 || (build == 22621 && revision >= 1555) || (build == 22000 && revision >= 1817);

    private IEnumerable<(string Key, string Name, string Value)> Entries()
    {
        string icon = $"\"{executable}\",0";
        yield return (Handler, "", "모아집 압축 파일");
        yield return (Handler + @"\DefaultIcon", "", icon);
        yield return (Handler + @"\shell\open\command", "", $"\"{executable}\" --open \"%1\"");
        yield return (Capabilities, "ApplicationName", Name);
        yield return (Capabilities, "ApplicationDescription", "압축 파일을 열고 내용을 확인하거나 압축을 풉니다.");
        yield return (Capabilities, "ApplicationIcon", icon);
        foreach (string ext in Desktop.Extensions)
        {
            yield return (Capabilities + @"\FileAssociations", ext, ProgId);
            yield return (Classes + ext + @"\OpenWithProgids", ProgId, "");
        }
        // Publish the app only after its handler and capabilities exist.
        yield return (Registered, Name, Capabilities);
    }

    private object? Read(string path, string name)
    {
        using var key = user.OpenSubKey(path);
        return key?.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
    }

    public Registration State
    {
        get
        {
            bool found = false, complete = true;
            foreach (var entry in Entries())
            {
                object? value = Read(entry.Key, entry.Name);
                bool matches = string.Equals(value as string, entry.Value, StringComparison.OrdinalIgnoreCase);
                if (value != null && (entry.Key != Registered || matches)) found = true;
                if (!matches) complete = false;
            }
            return complete ? Registration.Current : found ? Registration.Outdated : Registration.Missing;
        }
    }

    private bool NameInUse() => Read(Registered, Name) is object path &&
        !string.Equals(path as string, Capabilities, StringComparison.OrdinalIgnoreCase);

    public void RegisterAndOpen()
    {
        if (!File.Exists(executable)) throw new FileNotFoundException("모아집 실행 파일이 이동되었습니다. 새 위치에서 다시 실행해 주세요.");
        if (NameInUse()) throw new IOException("다른 프로그램이 같은 이름으로 등록되어 있습니다. Windows 기본 앱 설정을 확인해 주세요.");
        var state = State;
        if (state != Registration.Current)
        {
            try
            {
                foreach (var entry in Entries())
                {
                    using var key = user.CreateSubKey(entry.Key);
                    key.SetValue(entry.Name, entry.Value, RegistryValueKind.String);
                }
            }
            catch
            {
                // An interrupted first registration must not leave a partly
                // populated Open With list. Never discard an older registration.
                if (state == Registration.Missing)
                {
                    try { Remove(); } catch (Exception) { /* Preserve the original write error. */ }
                }
                throw;
            }
            notify();
        }

        // Older systems only support the general page. A failed deep link can
        // also fall back there without asking the user to register a second time.
        if (supportsAppPage)
        {
            try { launch(Settings + "?registeredAppUser=" + Uri.EscapeDataString(Name)); return; }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException) { }
        }
        try { launch(Settings); }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            throw new IOException("등록은 완료했습니다. Windows 설정에서 ‘앱 → 기본 앱’을 열어 모아집을 선택해 주세요.", ex);
        }
    }

    public void Remove()
    {
        if (!NameInUse())
        {
            using var apps = user.OpenSubKey(Registered, true);
            apps?.DeleteValue(Name, false);
        }
        foreach (var ext in Desktop.Extensions)
        {
            // Keep the extension's default value and all other handlers intact.
            string key = Classes + ext + @"\OpenWithProgids";
            if (Read(key, ProgId) == null) continue;
            using var choices = user.OpenSubKey(key, true);
            choices?.DeleteValue(ProgId, false);
        }
        user.DeleteSubKeyTree(Capabilities, false);
        user.DeleteSubKeyTree(Handler, false);
        notify();
    }
}
