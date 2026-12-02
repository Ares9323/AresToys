using System.IO;
using System.Text.RegularExpressions;
using System.Windows.Automation;
using AresToys.App.Services.NewPlus;

namespace AresToys.App.Services.Shell;

/// <summary>Reads the active tab of an Explorer window through UI Automation, for the tab
/// <c>Shell.Application</c> does not list. After the Windows shell restarts, a folder window that runs in a process
/// of its own can keep tabs that are missing from that list (run 3090): <see cref="ExplorerWindows"/> then cannot read
/// them, and this is its fallback. The folder comes from the address bar's breadcrumb (it shows the active tab), the
/// names from the items view inside the topmost tab window; every name is checked against the file system, so a
/// misread gives nothing rather than a wrong file. Run on an STA thread; every failure gives null or an empty list.</summary>
internal static partial class ExplorerTabAutomation
{
    private const string BridgeClass = "Microsoft.UI.Content.DesktopChildSiteBridge";
    private const string BreadcrumbBarId = "PART_BreadcrumbBar";
    private const string CrumbClass = "FileExplorerExtensions.BreadcrumbBarItemControl";
    private const string ItemsViewClass = "UIItemsView";
    private const string ItemClass = "UIItem";

    // A drive crumb: "Data - Samsung 980Pro 2TB (D:)", "Local Disk (C:)".
    [GeneratedRegex(@"\(([A-Za-z]):\)\s*$")]
    private static partial Regex DriveCrumb();

    /// <summary>The folder the active tab of <paramref name="root"/> shows, or null when it is no file system folder
    /// (This PC, Home, a search) or the breadcrumb cannot be read.</summary>
    internal static string? ReadFolder(IntPtr root)
    {
        try
        {
            var tab = ExplorerWindows.TopmostTab(root);
            var bridge = ExplorerWindows.ChildOfClass(root, BridgeClass);
            if (tab == IntPtr.Zero || bridge == IntPtr.Zero) return null;

            var bar = AutomationElement.FromHandle(bridge).FindFirst(TreeScope.Descendants,
                new PropertyCondition(AutomationElement.AutomationIdProperty, BreadcrumbBarId));
            if (bar is null) return null;

            var crumbs = new List<string>();
            foreach (AutomationElement crumb in bar.FindAll(TreeScope.Descendants,
                         new PropertyCondition(AutomationElement.ClassNameProperty, CrumbClass)))
            {
                if (crumb.Current.IsOffscreen) continue; // the overflow button while nothing overflows
                var name = crumb.Current.Name;
                if (!string.IsNullOrEmpty(name)) crumbs.Add(name);
            }

            // The breadcrumb is shared by the window's tabs: it must end in the name the active tab shows.
            if (crumbs.Count == 0 || !string.Equals(crumbs[^1], WindowText(tab), StringComparison.Ordinal)) return null;
            return ResolveCrumbs(crumbs, NewPlusExplorer.KnownFolderNames, Directory.Exists);
        }
        catch (Exception ex) when (ex is ElementNotAvailableException or InvalidOperationException or ArgumentException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>The path the breadcrumb <paramref name="crumbs"/> stands for: from the last drive crumb on, else from the
    /// first known folder that resolves (<see cref="NewPlusFolderShortcut.ResolveAddress"/>). Null when nothing
    /// resolves to an existing folder.</summary>
    internal static string? ResolveCrumbs(IReadOnlyList<string> crumbs,
        Func<IReadOnlyList<(string Name, string Path)>> knownFolders, Func<string, bool> exists)
    {
        for (var i = crumbs.Count - 1; i >= 0; i--)
        {
            var drive = DriveCrumb().Match(crumbs[i]);
            if (!drive.Success) continue;
            var path = Path.Combine([drive.Groups[1].Value.ToUpperInvariant() + @":\", .. crumbs.Skip(i + 1)]);
            return exists(path) ? path : null;
        }

        return NewPlusFolderShortcut.ResolveAddress("Address: " + string.Join('\\', crumbs), knownFolders, exists);
    }

    /// <summary>The selected items of the active tab of <paramref name="root"/>, files and folders, in selection order.
    /// Empty when the tab cannot be read or nothing is selected.</summary>
    internal static IReadOnlyList<string> ReadSelection(IntPtr root)
    {
        try
        {
            if (ReadFolder(root) is not { } folder || ItemsView(root) is not { } view) return [];
            if (!view.TryGetCurrentPattern(SelectionPattern.Pattern, out var pattern)) return [];
            var names = ((SelectionPattern)pattern).Current.GetSelection().Select(e => e.Current.Name);
            return Resolve(folder, names, filesOnly: false);
        }
        catch (Exception ex) when (ex is ElementNotAvailableException or InvalidOperationException or ArgumentException or IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>The files of the active tab of <paramref name="root"/> in the order shown (folders left out), or null
    /// when the tab cannot be read.</summary>
    internal static IReadOnlyList<string>? ReadItems(IntPtr root)
    {
        try
        {
            if (ReadFolder(root) is not { } folder || ItemsView(root) is not { } view) return null;
            var names = view.FindAll(TreeScope.Descendants,
                    new PropertyCondition(AutomationElement.ClassNameProperty, ItemClass))
                .Cast<AutomationElement>().Select(e => e.Current.Name);
            return Resolve(folder, names, filesOnly: true);
        }
        catch (Exception ex) when (ex is ElementNotAvailableException or InvalidOperationException or ArgumentException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static AutomationElement? ItemsView(IntPtr root)
    {
        var tab = ExplorerWindows.TopmostTab(root);
        if (tab == IntPtr.Zero) return null;
        return AutomationElement.FromHandle(tab).FindFirst(TreeScope.Descendants,
            new PropertyCondition(AutomationElement.ClassNameProperty, ItemsViewClass));
    }

    // The view shows names, without the extension when Explorer hides known ones: a name is taken as it is when it
    // exists, else as the one file whose name without extension it is. Ambiguous or missing names are left out.
    private static List<string> Resolve(string folder, IEnumerable<string> names, bool filesOnly)
    {
        Dictionary<string, List<string>>? byStem = null;
        var result = new List<string>();
        foreach (var name in names)
        {
            if (string.IsNullOrEmpty(name) || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) continue;
            var exact = Path.Combine(folder, name);
            if (File.Exists(exact) || (!filesOnly && Directory.Exists(exact)))
            {
                result.Add(exact);
                continue;
            }

            byStem ??= Directory.EnumerateFiles(folder)
                .GroupBy(Path.GetFileNameWithoutExtension, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key!, g => g.ToList(), StringComparer.OrdinalIgnoreCase);
            if (byStem.TryGetValue(name, out var matches) && matches.Count == 1) result.Add(matches[0]);
        }
        return result;
    }

    private static string WindowText(IntPtr hwnd)
    {
        var buffer = new char[512];
        var length = GetWindowTextW(hwnd, buffer, buffer.Length);
        return length > 0 ? new string(buffer, 0, length) : string.Empty;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern int GetWindowTextW(IntPtr hwnd, [System.Runtime.InteropServices.Out] char[] text, int max);
}
