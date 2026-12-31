using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;

[assembly: InternalsVisibleTo("MoaZip.UI")]

namespace MoaZip;

internal enum Registration { Missing, Current, Outdated }
internal enum DefaultApp { Other, Bandizip, MoaZip }

// Register a candidate for this user. Windows alone chooses which app opens a file.
// The registry root and shell callbacks are injectable for isolated Windows tests.
internal sealed class Associations(RegistryKey user, string executable, Action notify,
    Action<string> launch, bool supportsAppPage, Func<string, DefaultApp>? resolve = null,
    Func<string, CancellationToken, bool, Task<bool>>? navigate = null)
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
        SupportsAppPage(), EffectiveDefault, DefaultChooser.OpenAsync);

    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int AssocQueryStringW(uint flags, uint kind, string extension, string? verb,
        StringBuilder value, ref uint length);

    // Query Windows' effective association, which can differ from the class
    // registered directly on an extension. Do not infer ownership from candidates.
    internal static DefaultApp EffectiveDefault(string extension)
    {
        string Query(uint kind)
        {
            var buffer = new StringBuilder(512);
            uint length = (uint)buffer.Capacity;
            int hr = AssocQueryStringW(0, kind, extension, null, buffer, ref length);
            if (hr != 0 && length > buffer.Capacity && length <= 32768)
            {
                buffer.EnsureCapacity((int)length);
                hr = AssocQueryStringW(0, kind, extension, null, buffer, ref length);
            }
            return hr == 0 ? buffer.ToString() : "";
        }
        var owner = Classify(Query(20)); // ASSOCSTR_PROGID
        return owner != DefaultApp.Other ? owner : Classify(Query(2)); // ASSOCSTR_EXECUTABLE
    }

    internal static DefaultApp Classify(string value)
    {
        const StringComparison comparison = StringComparison.OrdinalIgnoreCase;
        if (value.StartsWith("Bandizip.", comparison) || value.EndsWith(@"\Bandizip.exe", comparison))
            return DefaultApp.Bandizip;
        if (value.Equals(ProgId, comparison) || value.EndsWith(@"\MoaZip.exe", comparison) ||
            value.Equals("MoaZip.exe", comparison))
            return DefaultApp.MoaZip;
        return DefaultApp.Other;
    }

    public DefaultApp Owner(string extension) => resolve?.Invoke(extension) ?? DefaultApp.Other;

    // Advertise the common set up front and retain individually requested
    // extensions such as .z100 without populating Settings with thousands of rows.
    internal IEnumerable<string> Formats()
    {
        using var types = user.OpenSubKey(Capabilities + @"\FileAssociations");
        return Desktop.Extensions.Concat((types?.GetValueNames() ?? Array.Empty<string>())
            .Where(Core.VolumeNames.VolumeExtension)).Distinct(StringComparer.OrdinalIgnoreCase);
    }

    internal Task<bool> OpenChooser(string extension, CancellationToken token, bool onlyBandizip = true) =>
        supportsAppPage && navigate != null && Desktop.CanAssociate(extension) &&
            !token.IsCancellationRequested && (!onlyBandizip || Owner(extension) == DefaultApp.Bandizip)
            ? navigate(extension, token, onlyBandizip) : Task.FromResult(false);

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

    private IEnumerable<(string Key, string Name, string Value)> Entries(string? extra = null)
    {
        string icon = $"\"{executable}\",0";
        yield return (Handler, "", "모아집 압축 파일");
        yield return (Handler, "FriendlyTypeName", "모아집 압축 파일");
        yield return (Handler + @"\Application", "ApplicationName", Name);
        yield return (Handler + @"\Application", "ApplicationIcon", icon);
        yield return (Handler + @"\Application", "ApplicationDescription", "압축 파일을 열고 내용을 확인하거나 압축을 풉니다.");
        yield return (Handler + @"\DefaultIcon", "", icon);
        yield return (Handler + @"\shell\open\command", "", $"\"{executable}\" --open \"%1\"");
        yield return (Capabilities, "ApplicationName", Name);
        yield return (Capabilities, "ApplicationDescription", "압축 파일을 열고 내용을 확인하거나 압축을 풉니다.");
        yield return (Capabilities, "ApplicationIcon", icon);
        var formats = Formats();
        if (extra != null) formats = formats.Union(new[] { extra }, StringComparer.OrdinalIgnoreCase);
        foreach (string ext in formats)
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
            foreach (var ext in Desktop.RetiredExtensions)
                if (Read(Capabilities + @"\FileAssociations", ext) != null ||
                    Read(Classes + ext + @"\OpenWithProgids", ProgId) != null)
                    return Registration.Outdated;
            return complete ? Registration.Current : found ? Registration.Outdated : Registration.Missing;
        }
    }

    private bool NameInUse() => Read(Registered, Name) is object path &&
        !string.Equals(path as string, Capabilities, StringComparison.OrdinalIgnoreCase);

    public void RegisterAndOpen(string? extension = null)
    {
        if (extension != null && !Desktop.CanAssociate(extension)) throw new IOException("지원하는 확장자를 입력해 주세요.");
        if (!File.Exists(executable)) throw new FileNotFoundException("모아집 실행 파일이 이동되었습니다. 새 위치에서 다시 실행해 주세요.");
        if (NameInUse()) throw new IOException("다른 프로그램이 같은 이름으로 등록되어 있습니다. Windows 기본 앱 설정을 확인해 주세요.");
        var state = State;
        if (state != Registration.Current || (extension != null && !Formats().Contains(extension, StringComparer.OrdinalIgnoreCase)))
        {
            try
            {
                foreach (var entry in Entries(extension))
                {
                    using var key = user.CreateSubKey(entry.Key);
                    key.SetValue(entry.Name, entry.Value, RegistryValueKind.String);
                }
                // Upgrade an older installation's own advertised formats only.
                using var formats = user.OpenSubKey(Capabilities + @"\FileAssociations", true);
                foreach (var ext in Desktop.RetiredExtensions)
                {
                    formats?.DeleteValue(ext, false);
                    RemoveCandidate(ext);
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
        foreach (var ext in Formats().Concat(Desktop.RetiredExtensions)) RemoveCandidate(ext);
        user.DeleteSubKeyTree(Capabilities, false);
        user.DeleteSubKeyTree(Handler, false);
        notify();
    }

    private void RemoveCandidate(string extension)
    {
        // Keep the extension's default value and all other handlers intact.
        string key = Classes + extension + @"\OpenWithProgids";
        if (Read(key, ProgId) == null) return;
        using var choices = user.OpenSubKey(key, true);
        choices?.DeleteValue(ProgId, false);
    }
}
