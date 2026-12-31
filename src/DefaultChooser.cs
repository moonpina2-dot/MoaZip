using System;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Automation;

namespace MoaZip;

// Best-effort navigation only. Open an extension row on MoaZip's own Windows
// Settings page. The Windows app list and its confirmation are user-controlled.
internal static class DefaultChooser
{
    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr window, uint flags);

    internal static bool Matches(string id, string label, string extension) =>
        string.Equals(id, "SystemSettings_DefaultApps_App_User_모아집" + extension +
            "DefaultAssociation_ButtonEntityItem", StringComparison.OrdinalIgnoreCase) &&
        (label.Equals(extension, StringComparison.OrdinalIgnoreCase) ||
         label.StartsWith(extension + ",", StringComparison.OrdinalIgnoreCase));

    internal static Task<bool> OpenAsync(string extension, CancellationToken token) => Task.Run(async () =>
    {
        if (!Desktop.Extensions.Contains(extension)) return false;
        var clock = Stopwatch.StartNew();
        while (clock.ElapsedMilliseconds < 4500 && !token.IsCancellationRequested)
        {
            await Task.Delay(350).ConfigureAwait(false);
            if (token.IsCancellationRequested) return false;
            try
            {
                var foreground = GetForegroundWindow();
                if (foreground == IntPtr.Zero) continue;
                foreach (var settings in Process.GetProcessesByName("SystemSettings"))
                using (settings)
                {
                    var window = settings.MainWindowHandle;
                    if (window == IntPtr.Zero || (window != foreground && GetAncestor(window, 2) != foreground)) continue;
                    var root = AutomationElement.FromHandle(window);
                    var row = root.FindFirst(TreeScope.Descendants, new PropertyCondition(
                        AutomationElement.AutomationIdProperty,
                        "SystemSettings_DefaultApps_App_User_모아집" + extension + "DefaultAssociation_ButtonEntityItem"));
                    if (row == null || !Matches(row.Current.AutomationId, row.Current.Name, extension)) continue;
                    var button = row.FindFirst(TreeScope.Descendants,
                        new PropertyCondition(AutomationElement.AutomationIdProperty, "EntityItemButton"));
                    if (button == null || button.Current.ControlType != ControlType.Button ||
                        !Matches(row.Current.AutomationId, button.Current.Name, extension) || !button.Current.IsEnabled) continue;
                    if (button.Current.IsOffscreen && button.TryGetCurrentPattern(ScrollItemPattern.Pattern, out var scroll))
                    {
                        ((ScrollItemPattern)scroll).ScrollIntoView();
                        continue;
                    }
                    if (!button.Current.IsOffscreen && button.TryGetCurrentPattern(InvokePattern.Pattern, out var action) &&
                        Associations.EffectiveDefault(extension) == DefaultApp.Bandizip &&
                        GetForegroundWindow() == foreground && !token.IsCancellationRequested)
                    {
                        ((InvokePattern)action).Invoke();
                        return true;
                    }
                }
            }
            // A different Settings UI or an unavailable provider leaves the
            // normal per-app page open. Never substitute a coordinate click.
            catch (Exception ex) when (ex is SystemException || ex is ElementNotAvailableException ||
                ex is ElementNotEnabledException) { return false; }
        }
        return false;
    });
}
