using System.Security.AccessControl;
using System.Security.Principal;
using OmegaSolver.Features;
using Xunit;

namespace OmegaSolver.Tests;

public class OfficeWorkspaceTests
{
    [Fact]
    public void UsesFreshWorkspaceForEveryRun()
    {
        using var first = OfficeWorkspace.Create();
        string secondPath;
        using (var second = OfficeWorkspace.Create())
        {
            secondPath = second.DirectoryPath;
            Assert.NotEqual(first.DirectoryPath, secondPath);
            Assert.Empty(Directory.EnumerateFileSystemEntries(secondPath));
        }

        Assert.False(Directory.Exists(secondPath));
    }

    [Fact]
    public void UsesAnAdminOnlyWorkspaceUnderProgramFiles()
    {
        using var workspace = OfficeWorkspace.Create();
        var directory = new DirectoryInfo(workspace.DirectoryPath);
        Assert.Equal(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), directory.Parent?.FullName);
        Assert.False(directory.Attributes.HasFlag(FileAttributes.ReparsePoint));

        var security = directory.GetAccessControl();
        var admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        Assert.Equal(admins, security.GetOwner(typeof(SecurityIdentifier)));
        Assert.True(security.AreAccessRulesProtected);
        var rules = security.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>();
        Assert.Collection(rules.OrderBy(rule => rule.IdentityReference.Value, StringComparer.Ordinal),
            rule => AssertFullControl(rule, system),
            rule => AssertFullControl(rule, admins));
    }

    private static void AssertFullControl(FileSystemAccessRule rule, SecurityIdentifier sid)
    {
        Assert.Equal(sid, rule.IdentityReference);
        Assert.Equal(AccessControlType.Allow, rule.AccessControlType);
        Assert.Equal(FileSystemRights.FullControl, rule.FileSystemRights);
        Assert.Equal(InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, rule.InheritanceFlags);
        Assert.Equal(PropagationFlags.None, rule.PropagationFlags);
    }
}
