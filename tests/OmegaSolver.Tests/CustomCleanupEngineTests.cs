using System.Collections.Concurrent;
using OmegaSolver.Core;
using OmegaSolver.Features;
using OmegaSolver.Modules.Cleanup;
using OmegaSolver.Modules.Toolbox;
using Xunit;

namespace OmegaSolver.Tests;

public class CustomCleanupEngineTests
{
    [Theory]
    [InlineData(true, "DNS, SFC y DISM")]
    [InlineData(false, "DNS")]
    public void FullRepairReportsStepsNotStartedWhenTempCleanupCancels(bool repairDisk, string steps)
    {
        using var cts = new CancellationTokenSource();
        string? notice = null;
        var cancelled = Assert.ThrowsAny<OperationCanceledException>(() =>
            RepairOps.RunFullRepairTempStep(token =>
            {
                cts.Cancel();
                token.ThrowIfCancellationRequested();
            }, repairDisk, cts.Token, message => notice = message));

        Assert.Equal(cts.Token, cancelled.CancellationToken);
        Assert.Equal($"[WARN] Reparacion completa cancelada durante Temporales. Pasos no iniciados: {steps}.", notice);
    }

    [Theory]
    [InlineData(true, "incompleta")]
    [InlineData(false, "completada")]
    public void AutoCleanSummaryReflectsErrors(bool hadErrors, string status)
    {
        Assert.Equal($"[AUTOCLEAN] Autolimpieza {status}: 2 ruta(s), 1 MB liberados",
            AutoClean.FormatSummary(2, 1, hadErrors));
    }

    [Theory]
    [InlineData(300, 50)]
    [InlineData(250, 0)]
    public async Task CleanupPropagatesCancellationFromProgress(int fileCount, int remaining)
    {
        using var fixture = new TestDirectory();
        using var cts = new CancellationTokenSource();
        for (int i = 0; i < fileCount; i++)
            File.WriteAllText(Path.Combine(fixture.Path, $"file-{i}.txt"), "fixture");

        var progress = new InlineProgress(cts.Cancel);
        var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            CleanupEngine.RunAsync([new(fixture.Path, "fixture", false)], progress, cts.Token));

        Assert.Equal(cts.Token, cancelled.CancellationToken);
        Assert.Equal(remaining, Directory.GetFiles(fixture.Path).Length);
    }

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

    [Fact]
    public async Task InterruptedCleanupLogsWarningFromTheSameTarget()
    {
        using var fixture = new TestDirectory();
        using var deadline = new CancellationTokenSource();
        File.WriteAllText(Path.Combine(fixture.Path, "first.bin"), "fixture");
        File.WriteAllText(Path.Combine(fixture.Path, "second.bin"), "fixture");
        var target = new CleanupTarget(fixture.Path, "fixture", false) { IsCustom = true };
        var errors = new List<string>();
        var emitted = new ConcurrentQueue<string>();
        const string diagnostic = "operation=CheckProtectedPath exception=IOException code=0x8004A121";
        int checkedEntries = 0;

        void OnLogLine(string line)
        {
            if (line.Contains(diagnostic, StringComparison.Ordinal)) emitted.Enqueue(line);
        }

        Log.Line += OnLogLine;
        try
        {
            var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                CleanupOps.CollectCleanupWarningsAsync(errors, report =>
                    CleanupEngine.RunAsync([target], null, _ =>
                    {
                        if (++checkedEntries == 1)
                            throw new IOException(fixture.Path, unchecked((int)0x8004A121));
                        deadline.Cancel();
                        return true;
                    }, deadline.Token, report)));

            Assert.Equal(deadline.Token, cancelled.CancellationToken);
            Assert.Empty(emitted);
            CleanupOps.LogCleanupErrors(errors);
            string logged = Assert.Single(emitted);
            Assert.Contains(diagnostic, logged);
            Assert.DoesNotContain(fixture.Path, logged);
        }
        finally
        {
            Log.Line -= OnLogLine;
        }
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
    [InlineData(@"cache\System.Management.dll", false)]
    [InlineData(@"runtimes\win\lib\net10.0\System.Management.dll", true)]
    [InlineData(@"runtimes\another-tool.dll", false)]
    [InlineData("unins000.exe", true)]
    [InlineData("UNINS271.DAT", true)]
    [InlineData("unins999.msg", true)]
    [InlineData("unins00.exe", false)]
    [InlineData("unins0000.exe", false)]
    [InlineData("unins00x.exe", false)]
    [InlineData("unins٠٠٠.exe", false)]
    [InlineData("unins000.exe.bak", false)]
    [InlineData("unins000.log", false)]
    [InlineData(@"cache\unins000.exe", false)]
    public void PortableInstallProtectionUsesExactAppPaths(string relativePath, bool expected)
    {
        using var fixture = new TestDirectory();
        string installDir = Path.Combine(fixture.Path, "portable-app");
        string stateDir = Path.Combine(installDir, "OmegaSolver-data");
        string path = Path.GetFullPath(Path.Combine(installDir, relativePath));

        string exePath = Path.Combine(installDir, "OmegaSolver.exe");
        Assert.Equal(expected, CleanupEngine.IsProtectedCustomPath(path, stateDir, exePath));
    }

    [Fact]
    public void PortableInstallDirectoryCanBeADriveRoot()
    {
        string installDir = Path.GetPathRoot(Path.GetTempPath())!;
        string stateDir = Path.Combine(installDir, "OmegaSolver-data");
        string path = Path.Combine(installDir, "portable.flag");
        string exePath = Path.Combine(installDir, "OmegaSolver.exe");

        Assert.True(CleanupEngine.IsProtectedCustomPath(path, stateDir, exePath));
        Assert.False(CleanupEngine.IsProtectedCustomPath(path, stateDir, null));
        Assert.True(CleanupEngine.IsProtectedCustomPath(Path.Combine(stateDir, "settings.json"), stateDir, exePath));
        Assert.False(CleanupEngine.IsProtectedCustomPath(Path.Combine(installDir, "OtherTool", "cache.bin"), stateDir, exePath));
    }

    [Fact]
    public async Task PortableCleanupDeletesSiblingCacheAndKeepsAppFiles()
    {
        using var fixture = new TestDirectory();
        string installDir = Directory.CreateDirectory(Path.Combine(fixture.Path, "shared")).FullName;
        string stateDir = Directory.CreateDirectory(Path.Combine(installDir, "OmegaSolver-data")).FullName;
        string cacheDir = Directory.CreateDirectory(Path.Combine(installDir, "other-tool-cache")).FullName;
        string exePath = Path.Combine(installDir, "renamed.exe");
        string flag = Path.Combine(installDir, "portable.flag");
        string settings = Path.Combine(stateDir, "settings.json");
        string cache = Path.Combine(cacheDir, "cache.bin");
        foreach (string file in new[] { exePath, flag, settings, cache })
            File.WriteAllText(file, "fixture");
        var target = CleanupTargets.Build(new Settings { CustomCleanPaths = [fixture.Path] }, deep: false)
            .Single(entry => entry.Path == fixture.Path);

        var report = await CleanupEngine.RunAsync([target], null,
            path => CleanupEngine.IsProtectedCustomPath(path, stateDir, exePath), CancellationToken.None);

        Assert.Empty(report.Errors);
        Assert.Equal(1, report.FilesDeleted);
        Assert.False(Directory.Exists(cacheDir));
        Assert.True(File.Exists(exePath));
        Assert.True(File.Exists(flag));
        Assert.True(File.Exists(settings));
    }

    private sealed class TestDirectory : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("cleanup-engine-test-").FullName;

        public void Dispose() => Directory.Delete(Path, recursive: true);
    }
}
