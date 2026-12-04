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

    private sealed class TestDirectory : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("cleanup-engine-test-").FullName;

        public void Dispose() => Directory.Delete(Path, recursive: true);
    }
}
