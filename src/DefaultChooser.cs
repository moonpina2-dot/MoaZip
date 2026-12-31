using System;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Automation;

namespace MoaZip;

// Navigate only on our own foreground Windows Settings page. The app list,
// user's selection and confirmation stay entirely under Windows' control.
internal static class DefaultChooser
{
    private const string Prefix = "SystemSettings_DefaultApps_App_User_모아집";
    private const string ListId = "SystemSettings_DefaultApps_DefaultApplicationAssociations_ListView";
    private const string Assigned = "DefaultAssociation_ButtonEntityItem", Empty = "ChooseDefault_ButtonEntityItem";

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out int pid);

    internal static bool Matches(string id, string label, string extension) =>
        (string.Equals(id, Prefix + extension + Assigned, StringComparison.OrdinalIgnoreCase) ||
         string.Equals(id, Prefix + extension + Empty, StringComparison.OrdinalIgnoreCase)) &&
        (label.Equals(extension, StringComparison.OrdinalIgnoreCase) ||
         label.StartsWith(extension + ",", StringComparison.OrdinalIgnoreCase));

    private static PropertyCondition ById(string id) => new(AutomationElement.AutomationIdProperty, id);

    private static bool IsSettings(int pid, bool frame = false)
    {
        using var process = Process.GetProcessById(pid);
        return process.ProcessName.Equals("SystemSettings", StringComparison.OrdinalIgnoreCase) ||
            frame && process.ProcessName.Equals("ApplicationFrameHost", StringComparison.OrdinalIgnoreCase);
    }

    // Settings virtualizes its extension list. Rows may not exist in UIA
    // until the scroll viewer is close to them. Scroll only if the list
    // contains identifiable MoaZip rows, then look up the exact ID again.
    private static bool ScrollNear(AutomationElement root, AutomationElement list, int index, string[] sorted,
        IntPtr window, CancellationToken token)
    {
        var rows = list.FindAll(TreeScope.Descendants,
            new PropertyCondition(AutomationElement.ClassNameProperty, "Button"));
        int first = sorted.Length, last = -1;
        foreach (AutomationElement button in rows)
        {
            if (button.Current.AutomationId != "EntityItemButton" || button.Current.IsOffscreen) continue;
            var parent = TreeWalker.ControlViewWalker.GetParent(button);
            if (parent == null) continue;
            string label = button.Current.Name;
            string name = label.Split(',')[0];
            if (!Matches(parent.Current.AutomationId, label, name)) continue;
            int at = Array.BinarySearch(sorted, name, StringComparer.OrdinalIgnoreCase);
            if (at < 0) continue;
            first = Math.Min(at, first);
            last = Math.Max(at, last);
        }
        if (last < 0) return false;
        var viewer = root.FindFirst(TreeScope.Descendants, ById("ItemsControlScrollViewer")) ?? list;
        if (!viewer.TryGetCurrentPattern(ScrollPattern.Pattern, out var pattern)) return false;
        var scroll = (ScrollPattern)pattern;
        if (!scroll.Current.VerticallyScrollable) return false;
        // Settings can revise the scroll range as rows are realized. A
        // previous request may have landed hundreds of rows away. Re-anchor
        // on actual visible MoaZip rows before the next attempt.
        double ideal = 100.0 * (index + 0.5) / sorted.Length;
        double current = scroll.Current.VerticalScrollPercent;
        double adjustment = 100.0 * (index - (first + last) / 2.0) / sorted.Length;
        double target = Math.Abs(current - ideal) > 4 ? ideal : current + adjustment;
        if (token.IsCancellationRequested || GetForegroundWindow() != window) return false;
        scroll.SetScrollPercent(ScrollPattern.NoScroll, Math.Min(100, Math.Max(0, target)));
        return true;
    }

    internal static Task<bool> OpenAsync(string extension, CancellationToken token, bool onlyBandizip) => Task.Run(async () =>
    {
        string[] sorted = Associations.ForCurrentUser().Formats().OrderBy(s => s, StringComparer.OrdinalIgnoreCase).ToArray();
        int index = Array.BinarySearch(sorted, extension, StringComparer.OrdinalIgnoreCase);
        if (index < 0)
        {
            if (!Desktop.CanAssociate(extension)) return false;
            index = Math.Min(~index, sorted.Length - 1);
        }
        var clock = Stopwatch.StartNew();
        int attempts = 0;
        while (clock.ElapsedMilliseconds < 6500 && !token.IsCancellationRequested)
        {
            await Task.Delay(250, token).ConfigureAwait(false);
            try
            {
                var window = GetForegroundWindow();
                if (window == IntPtr.Zero || GetWindowThreadProcessId(window, out int pid) == 0 || !IsSettings(pid, true))
                    continue;
                var root = AutomationElement.FromHandle(window);
                var page = root.FindFirst(TreeScope.Descendants, ById(ListId));
                if (page == null || !IsSettings(page.Current.ProcessId)) continue;
                var row = page.FindFirst(TreeScope.Descendants,
                    new OrCondition(ById(Prefix + extension + Assigned), ById(Prefix + extension + Empty)));
                if (row == null)
                {
                    if (attempts < 8 && ScrollNear(root, page, index, sorted, window, token)) ++attempts;
                    continue;
                }
                if (!Matches(row.Current.AutomationId, row.Current.Name, extension)) continue;
                var button = row.FindFirst(TreeScope.Descendants, ById("EntityItemButton"));
                if (button == null || button.Current.ControlType != ControlType.Button || !button.Current.IsEnabled ||
                    !Matches(row.Current.AutomationId, button.Current.Name, extension)) continue;
                if (token.IsCancellationRequested || window != GetForegroundWindow()) return false;
                if (button.Current.IsOffscreen)
                {
                    if (attempts++ < 8 && button.TryGetCurrentPattern(ScrollItemPattern.Pattern, out var scroll))
                        ((ScrollItemPattern)scroll).ScrollIntoView();
                    else if (attempts <= 8) ScrollNear(root, page, index, sorted, window, token);
                    continue;
                }
                if (button.TryGetCurrentPattern(InvokePattern.Pattern, out var action) &&
                    (!onlyBandizip || Associations.EffectiveDefault(extension) == DefaultApp.Bandizip) &&
                    GetForegroundWindow() == window && !token.IsCancellationRequested &&
                    Matches(row.Current.AutomationId, button.Current.Name, extension))
                {
                    ((InvokePattern)action).Invoke();
                    return true;
                }
            }
            catch (ElementNotAvailableException) { /* A virtualized row was replaced. */ }
            catch (Exception ex) when (ex is SystemException or ElementNotEnabledException) { return false; }
        }
        return false;
    });
}
