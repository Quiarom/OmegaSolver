using OmegaSolver.Modules.Cleanup;
using Xunit;

namespace OmegaSolver.Tests;

public class CustomCleanupPathTests
{
    [Fact]
    public void RejectsProtectedFoldersAndTheirAncestors()
    {
        string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);

        Assert.False(CleanupTargets.IsSafeCustomPath(Path.GetPathRoot(windows)));
        Assert.False(CleanupTargets.IsSafeCustomPath($" \"{windows.ToUpperInvariant()}\\\" "));
        Assert.False(CleanupTargets.IsSafeCustomPath(Path.Combine(windows, "System32", "..")));
        Assert.False(CleanupTargets.IsSafeCustomPath(Path.Combine(windows, "System32")));
        Assert.False(CleanupTargets.IsSafeCustomPath(profile));
        Assert.False(CleanupTargets.IsSafeCustomPath(programFiles));
        Assert.False(CleanupTargets.IsSafeCustomPath(Directory.GetParent(profile)!.FullName));
    }

    [Fact]
    public void RejectsProgramFilesSubfolders()
    {
        string common = Environment.GetFolderPath(Environment.SpecialFolder.CommonProgramFiles);
        Assert.True(Directory.Exists(common));
        Assert.False(CleanupTargets.IsSafeCustomPath(common));
    }

    [Fact]
    public void RejectsRelativePaths()
    {
        Assert.True(Directory.Exists("."));
        Assert.False(CleanupTargets.IsSafeCustomPath("."));
    }

    [Fact]
    public void RejectsFileSystemAliases()
    {
        using var temp = new TestDirectory();
        string target = Directory.CreateDirectory(Path.Combine(temp.Path, "target")).FullName;
        Directory.CreateDirectory(Path.Combine(target, "child"));
        string link = Path.Combine(temp.Path, "link");
        Directory.CreateSymbolicLink(link, target);

        try
        {
            Assert.False(CleanupTargets.IsSafeCustomPath(link));
            Assert.False(CleanupTargets.IsSafeCustomPath(Path.Combine(link, "child")));
            Assert.False(CleanupTargets.IsSafeCustomPath(@"\\?\" + target));
        }
        finally
        {
            Directory.Delete(link);
        }
    }

    [Fact]
    public void KeepsOrdinaryCustomFolders()
    {
        using var temp = new TestDirectory();
        string child = Directory.CreateDirectory(Path.Combine(temp.Path, "child")).FullName;

        Assert.True(CleanupTargets.IsSafeCustomPath($" \"{child}\\..\\\" "));
        Assert.False(CleanupTargets.IsSafeCustomPath(Path.Combine(temp.Path, "missing")));
    }

    private sealed class TestDirectory : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("cleanup-test-").FullName;

        public void Dispose() => Directory.Delete(Path, recursive: true);
    }
}
