using System.IO;
using System.Security.AccessControl;
using AresToys.App.Services.ShellMenu;
using Xunit;

namespace AresToys.App.Tests;

public class PackageFolderAccessTests
{
    private const string FamilyName = "AresToys.ContextMenu_vd0mttwhgqrh2";

    // The SID Windows wrote on this machine's ExternalLocation for AresToys.ContextMenu (run 3128, finding 3133).
    private const string ContextMenuSid = "S-1-15-3-1082253238-1027292156-3967222800-3245567733-1151034044-1705376197-340178233";

    [Fact]
    public void Restore_AddsThePackageEntriesOnce_AndKeepsTheInheritedOnes()
    {
        var folder = Path.Combine(Path.GetTempPath(), "AresToysAclTest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "child.txt"), "x");
        try
        {
            var before = Sddl(folder);

            Assert.True(PackageFolderAccess.Restore(folder, FamilyName));
            var after = Sddl(folder);
            Assert.Contains($"(A;OICI;FR;;;{ContextMenuSid})", after);
            Assert.Contains($"WIN://SYSAPPID Contains \"{FamilyName}\"", after);
            // The inherited entries stay, after the new ones.
            var firstInherited = before.IndexOf("ID;", StringComparison.Ordinal);
            Assert.True(firstInherited > 0);
            Assert.True(after.IndexOf(ContextMenuSid, StringComparison.Ordinal) < after.IndexOf("ID;", StringComparison.Ordinal));
            // A file inside gets them by inheritance.
            Assert.Contains(ContextMenuSid, new FileInfo(Path.Combine(folder, "child.txt"))
                .GetAccessControl(AccessControlSections.Access).GetSecurityDescriptorSddlForm(AccessControlSections.Access));

            Assert.False(PackageFolderAccess.Restore(folder, FamilyName));
            Assert.Equal(after, Sddl(folder));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void Restore_MissingFolder_DoesNothing() =>
        Assert.False(PackageFolderAccess.Restore(Path.Combine(Path.GetTempPath(), "AresToysAclTest-missing-" + Guid.NewGuid()), FamilyName));

    private static string Sddl(string folder) =>
        new DirectoryInfo(folder).GetAccessControl(AccessControlSections.Access).GetSecurityDescriptorSddlForm(AccessControlSections.Access);
}
