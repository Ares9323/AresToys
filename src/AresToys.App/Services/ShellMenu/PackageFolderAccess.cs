using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;

namespace AresToys.App.Services.ShellMenu;

/// <summary>
/// The read rights Windows gives a sparse package on its ExternalLocation when the package is registered. Without them
/// the package's COM server (AresToys.ShellMenu.dll, loaded by dllhost with the package identity) fails with
/// E_ACCESSDENIED and Explorer silently drops every entry of that package. Velopack replaces the install folder on each
/// update, so the folder of AresToys.ContextMenu and AresToys.NewPlus comes back with inherited rights only; this puts
/// the package entries back. No admin rights needed: the user owns the folder.
/// </summary>
internal static class PackageFolderAccess
{
    // Seen on the ExternalLocation of every registered package (gotchas#package-folder-acl): the same capability SID
    // whatever the package.
    private const string CommonCapability =
        "S-1-15-3-1024-3635283841-2530182609-996808640-1887759898-3848208603-3313616867-983405619-2501854204";

    /// <summary>Gives <paramref name="folder"/> the package entries of <paramref name="familyName"/> when it lacks
    /// them. True when it changed the folder. Throws on a folder it cannot read or write.</summary>
    public static bool Restore(string folder, string familyName)
    {
        if (!Directory.Exists(folder)) return false;
        var packageSid = PackageCapabilitySid(familyName);
        var info = new DirectoryInfo(folder);
        var security = info.GetAccessControl(AccessControlSections.Access);
        var sddl = security.GetSecurityDescriptorSddlForm(AccessControlSections.Access);
        if (sddl.Contains($"(A;OICI;FR;;;{packageSid})", StringComparison.OrdinalIgnoreCase)) return false;

        // The entries as the registration writes them, before the inherited ones (canonical order).
        var entries = "(A;OICI;FR;;;RC)(A;OICIIO;GA;;;SY)(A;;FA;;;SY)(A;OICI;FR;;;BU)"
            + $"(XA;OICI;FR;;;BU;(WIN://SYSAPPID Contains \"{familyName}\"))"
            + $"(A;OICI;FR;;;{packageSid})(A;OICIIO;GR;;;{CommonCapability})(A;;FR;;;{CommonCapability})";
        security.SetSecurityDescriptorSddlForm(InsertBeforeInherited(sddl, entries), AccessControlSections.Access);
        info.SetAccessControl(security);
        return true;
    }

    /// <summary>The DACL in <paramref name="sddl"/> ("D:flags(ace)...") with <paramref name="entries"/> after its
    /// explicit entries and before the first inherited one (flag ID).</summary>
    private static string InsertBeforeInherited(string sddl, string entries)
    {
        var dacl = sddl.IndexOf("D:", StringComparison.Ordinal);
        if (dacl < 0) return sddl + "D:" + entries;
        var at = sddl.IndexOf('(', dacl);
        while (at >= 0)
        {
            var flagsStart = sddl.IndexOf(';', at) + 1;
            var flagsEnd = sddl.IndexOf(';', flagsStart);
            if (flagsStart <= 0 || flagsEnd < 0) break;
            var flags = sddl[flagsStart..flagsEnd];
            if (Enumerable.Range(0, flags.Length / 2).Any(i => flags.Substring(i * 2, 2) == "ID")) break;
            at = NextAce(sddl, at);
        }

        return at < 0 ? sddl + entries : sddl.Insert(at, entries);
    }

    /// <summary>The start of the entry after the one at <paramref name="start"/>, or -1. A conditional entry holds
    /// parentheses of its own, so this counts them.</summary>
    private static int NextAce(string sddl, int start)
    {
        var depth = 0;
        for (var i = start; i < sddl.Length; i++)
        {
            if (sddl[i] == '(') depth++;
            else if (sddl[i] == ')' && --depth == 0)
            {
                return i + 1 < sddl.Length && sddl[i + 1] == '(' ? i + 1 : -1;
            }
        }

        return -1;
    }

    /// <summary>The package's own capability SID: its app container SID (derived from the family name) with
    /// authority 3 instead of 2.</summary>
    private static string PackageCapabilitySid(string familyName)
    {
        var hr = DeriveAppContainerSidFromAppContainerName(familyName, out var sid);
        if (hr < 0) Marshal.ThrowExceptionForHR(hr);
        try
        {
            if (!ConvertSidToStringSidW(sid, out var text)) throw new System.ComponentModel.Win32Exception();
            try
            {
                var value = Marshal.PtrToStringUni(text)!;
                const string AppContainer = "S-1-15-2-";
                return value.StartsWith(AppContainer, StringComparison.Ordinal) ? "S-1-15-3-" + value[AppContainer.Length..] : value;
            }
            finally
            {
                LocalFree(text);
            }
        }
        finally
        {
            FreeSid(sid);
        }
    }

    [DllImport("userenv.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int DeriveAppContainerSidFromAppContainerName(string appContainerName, out nint sid);

    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ConvertSidToStringSidW(nint sid, out nint stringSid);

    [DllImport("advapi32.dll", ExactSpelling = true)]
    private static extern nint FreeSid(nint sid);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern nint LocalFree(nint memory);
}
