using OmegaSolver.Core;
using OmegaSolver.Modules.Cleanup;
using Xunit;

namespace OmegaSolver.Tests;

public class CustomCleanupEngineTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OmegaPrefixIsOnlyExcludedForBuiltInTargets(bool custom)
    {
        using var fixture = new TestDirectory();
        string path = Directory.CreateDirectory(Path.Combine(fixture.Path, "Omega-build")).FullName;
        string file = Path.Combine(path, "test.txt");
        File.WriteAllText(file, "fixture");
        var target = custom
            ? CleanupTargets.Build(new Settings { CustomCleanPaths = [path] }, deep: false)
                .Single(entry => entry.Path == path)
            : new CleanupTarget(path, path, false);

        var report = await CleanupEngine.RunAsync([target], null, CancellationToken.None);

        Assert.Empty(report.Errors);
        Assert.Equal(!custom, File.Exists(file));
        Assert.Equal(custom ? 1 : 0, report.FilesDeleted);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CustomCleanupPreventsRenamingTheRootOrItsParent(bool renameParent)
    {
        using var fixture = new TestDirectory();
        string parent = Directory.CreateDirectory(Path.Combine(fixture.Path, "parent")).FullName;
        string path = Directory.CreateDirectory(Path.Combine(parent, "custom")).FullName;
        File.WriteAllText(Path.Combine(path, "test.txt"), "fixture");
        var target = CleanupTargets.Build(new Settings { CustomCleanPaths = [path] }, deep: false)
            .Single(entry => entry.Path == path);
        string moveSource = renameParent ? parent : path;
        string moveDestination = moveSource + "-moved";
        Exception? renameError = null;

        var report = await CleanupEngine.RunAsync([target],
            new InlineProgress(() => renameError = Record.Exception(() => Directory.Move(moveSource, moveDestination))),
            CancellationToken.None);

        Assert.Empty(report.Errors);
        Assert.Equal(1, report.FilesDeleted);
        Assert.True(renameError is IOException or UnauthorizedAccessException);
        Directory.Move(moveSource, moveDestination);
    }

    private sealed class InlineProgress(Action action) : IProgress<string>
    {
        public void Report(string value) => action();
    }

    [Theory]
    [InlineData("portable.flag", true)]
    [InlineData("OmegaSolver.dll", true)]
    [InlineData(@"OmegaSolver-data\settings.json", true)]
    [InlineData(@"..\portable-neighbor\test.txt", false)]
    public void PortableInstallProtectionUsesTheDirectoryBoundary(string relativePath, bool expected)
    {
        using var fixture = new TestDirectory();
        string installDir = Path.Combine(fixture.Path, "portable-app");
        string stateDir = Path.Combine(installDir, "OmegaSolver-data");
        string path = Path.GetFullPath(Path.Combine(installDir, relativePath));

        Assert.Equal(expected, CleanupEngine.IsProtectedCustomPath(path, stateDir, installDir));
    }

    [Fact]
    public void PortableInstallDirectoryCanBeADriveRoot()
    {
        string installDir = Path.GetPathRoot(Path.GetTempPath())!;
        string stateDir = Path.Combine(installDir, "OmegaSolver-data");
        string path = Path.Combine(installDir, "portable.flag");

        Assert.True(CleanupEngine.IsProtectedCustomPath(path, stateDir, installDir));
        Assert.False(CleanupEngine.IsProtectedCustomPath(path, stateDir, null));
    }

    private sealed class TestDirectory : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("cleanup-engine-test-").FullName;

        public void Dispose() => Directory.Delete(Path, recursive: true);
    }
}
