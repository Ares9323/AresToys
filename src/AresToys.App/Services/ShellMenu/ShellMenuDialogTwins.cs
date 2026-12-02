using System.IO;
using Microsoft.Win32;

namespace AresToys.App.Services.ShellMenu;

/// <summary>
/// The classic twins of the packaged menu entries, for menus built outside Explorer. A Save or Open dialog builds its
/// right-click menu inside its own process, where a packaged verb never loads, and the classic original is hidden by
/// <c>ProgrammaticAccessOnly</c> while the packages are registered (gotchas#packaged-verbs-explorer-only). So next to
/// each hidden verb goes a twin key, <c>&lt;verb&gt;.Dialogs</c>, whose ExplorerCommandHandler is a CLSID of
/// AresToys.ShellMenu.dll registered in HKCU as an in-process server. The DLL reads the original verb key as the
/// packaged entry does, and hides the twin inside Explorer, where the package already shows it.
/// <para>In-process hosts never unload the DLL (DllCanUnloadNow says no), so the twins load a copy in a folder named
/// after the build (<see cref="DllFolder"/>): the one in the install folder stays free for updates. A copy no CLSID
/// points at any more is deleted once no process holds it.</para>
/// </summary>
public static class ShellMenuDialogTwins
{
    private const string ClassesRoot = @"Software\Classes";
    private const string TwinSuffix = ".Dialogs";
    private const string DllName = "AresToys.ShellMenu.dll";

    /// <summary>One twin: the original verb key under HKCU\Software\Classes and the classic CLSID the DLL maps to the
    /// same entry (Exports.cs in AresToys.ShellMenu, or the ClassicClsid values of ShellMenuVerbs). A twin that is not
    /// <paramref name="Wanted"/> is removed even while the others show: its original is not hidden.</summary>
    public sealed record Twin(string VerbPath, Guid Clsid, bool Wanted = true);

    private static string ClassicFolder => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AresToys", "ShellMenu", "Classic");

    /// <summary>Writes the twin of each verb in <paramref name="twins"/> whose original exists, with its CLSID, while
    /// <paramref name="show"/>; removes them all otherwise. Best effort, never throws.</summary>
    public static void Sync(bool show, IReadOnlyList<Twin> twins)
    {
        string? dll = null;
        if (show)
        {
            try { dll = CurrentDll(); }
            catch { /* no copy: no twins, as if the option were off */ }
        }

        var used = new HashSet<Guid>();
        foreach (var twin in twins)
        {
            try
            {
                if (dll is not null && twin.Wanted && WriteTwin(twin)) used.Add(twin.Clsid);
                else RemoveTwin(twin);
            }
            catch { /* a verb we cannot touch keeps its state */ }
        }

        foreach (var clsid in twins.Select(t => t.Clsid).Distinct())
        {
            try
            {
                if (dll is not null && used.Contains(clsid)) RegisterClsid(clsid, dll);
                else UnregisterClsid(clsid);
            }
            catch { /* idem */ }
        }

        PruneDlls(dll);
    }

    /// <summary>Removes <paramref name="twins"/> and their CLSIDs, leaving the DLL copy to the next <see cref="Sync"/>
    /// (other twins may still load it). For verbs whose record goes away. Best effort, never throws.</summary>
    public static void Remove(IReadOnlyList<Twin> twins)
    {
        foreach (var twin in twins)
        {
            try
            {
                RemoveTwin(twin);
                UnregisterClsid(twin.Clsid);
            }
            catch { /* a verb we cannot touch keeps its state */ }
        }
    }

    // The twin of one verb, when its original exists: ExplorerCommandHandler, and the original's Position (New sits
    // at the top). True when written.
    private static bool WriteTwin(Twin twin)
    {
        object? position;
        using (var original = Registry.CurrentUser.OpenSubKey($@"{ClassesRoot}\{twin.VerbPath}"))
        {
            if (original is null)
            {
                RemoveTwin(twin);
                return false;
            }

            position = original.GetValue("Position");
        }

        using var key = Registry.CurrentUser.CreateSubKey(TwinPath(twin));
        key.SetValue("ExplorerCommandHandler", twin.Clsid.ToString("B").ToUpperInvariant());
        if (position is string text && !string.IsNullOrEmpty(text)) key.SetValue("Position", text);
        else key.DeleteValue("Position", throwOnMissingValue: false);
        return true;
    }

    private static void RemoveTwin(Twin twin)
    {
        // The path always ends in ".Dialogs" under a verb of ours: never a key we did not write.
        Registry.CurrentUser.DeleteSubKeyTree(TwinPath(twin), throwOnMissingSubKey: false);
    }

    private static string TwinPath(Twin twin) => $@"{ClassesRoot}\{twin.VerbPath}{TwinSuffix}";

    private static string ClsidPath(Guid clsid) => $@"{ClassesRoot}\CLSID\{clsid.ToString("B").ToUpperInvariant()}";

    private static void RegisterClsid(Guid clsid, string dll)
    {
        using var server = Registry.CurrentUser.CreateSubKey($@"{ClsidPath(clsid)}\InprocServer32");
        if (!string.Equals(server.GetValue(null) as string, dll, StringComparison.OrdinalIgnoreCase)) server.SetValue(null, dll);
        server.SetValue("ThreadingModel", "Apartment");
    }

    private static void UnregisterClsid(Guid clsid)
    {
        // A CLSID of our own, from the fixed list in the owner: never another app's.
        Registry.CurrentUser.DeleteSubKeyTree(ClsidPath(clsid), throwOnMissingSubKey: false);
    }

    /// <summary>The copy of the install folder's DLL the twins load, made when missing. Its folder is named after the
    /// source file's size and time, so each build gets its own and a held one is never overwritten.</summary>
    private static string CurrentDll()
    {
        var source = new FileInfo(Path.Combine(AppContext.BaseDirectory, DllName));
        if (!source.Exists) throw new FileNotFoundException(source.FullName);
        var folder = Path.Combine(ClassicFolder, DllFolder(source));
        var target = new FileInfo(Path.Combine(folder, DllName));
        if (!target.Exists || target.Length != source.Length)
        {
            Directory.CreateDirectory(folder);
            var temp = target.FullName + ".tmp";
            source.CopyTo(temp, overwrite: true);
            File.Move(temp, target.FullName, overwrite: true);
        }

        return target.FullName;
    }

    private static string DllFolder(FileInfo source) => $"{source.LastWriteTimeUtc.Ticks:x}-{source.Length:x}";

    // Deletes every copy but the current one (none while the twins are off); a copy a dialog still holds stays until a
    // later pass. Only our own files: the DLL and an unfinished copy of it, then the folder when it is empty.
    private static void PruneDlls(string? keep)
    {
        try
        {
            if (!Directory.Exists(ClassicFolder)) return;
            var keepFolder = keep is null ? null : Path.GetDirectoryName(keep);
            foreach (var folder in Directory.EnumerateDirectories(ClassicFolder))
            {
                if (string.Equals(folder, keepFolder, StringComparison.OrdinalIgnoreCase)) continue;
                try
                {
                    File.Delete(Path.Combine(folder, DllName));
                    File.Delete(Path.Combine(folder, DllName + ".tmp"));
                    Directory.Delete(folder);
                }
                catch { /* held by a running dialog */ }
            }
        }
        catch { /* best effort */ }
    }
}
