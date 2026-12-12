using OmegaSolver.Modules.Cleanup;
using OmegaSolver.Modules.Toolbox;
using Xunit;

namespace OmegaSolver.Tests;

public class CleanupPreviewTests
{
    [Fact]
    public void AnalyzeLeavesTreeUnchangedAndReportsProtectedAndRemotePaths()
    {
        using var fixture = new Fixture();
        string path = fixture.Write("temp.bin");
        File.SetAttributes(path, FileAttributes.ReadOnly);
        string protectedPath = fixture.Write(@".net\keep.bin");
        var before = Directory.GetFileSystemEntries(fixture.Root, "*", SearchOption.AllDirectories).Order().ToArray();
        DateTime written = File.GetLastWriteTimeUtc(path);
        const string remote = @"\\example.invalid\share\cache";
        const string device = @"\\?\UNC\example.invalid\share\cache";
        try
        {
            var plan = CleanupEngine.AnalyzeLocal([fixture.Target, new(remote, "", false), new(device, "", false)],
                CancellationToken.None);
            var candidate = Assert.Single(plan.Files);
            Assert.Equal(path, candidate.Path);
            Assert.Equal(4, candidate.Identity.Length);
            Assert.Contains(plan.Exclusions, x => x.Path == Path.GetDirectoryName(protectedPath) &&
                x.Reason == "CleanupPreview_OmitProtected");
            Assert.Contains(plan.Exclusions, x => x.Path == remote && x.Reason == "CleanupPreview_OmitNotLocal");
            Assert.Contains(plan.Exclusions, x => x.Path == device && x.Reason == "CleanupPreview_OmitNotLocal");
            Assert.Equal(before, Directory.GetFileSystemEntries(fixture.Root, "*", SearchOption.AllDirectories).Order());
            Assert.Equal("data", File.ReadAllText(path));
            Assert.Equal("data", File.ReadAllText(protectedPath));
            Assert.Equal(written, File.GetLastWriteTimeUtc(path));
            Assert.Equal(FileAttributes.ReadOnly, File.GetAttributes(path) & FileAttributes.ReadOnly);
        }
        finally { File.SetAttributes(path, FileAttributes.Normal); }
    }

    [Fact]
    public void AnalyzeDoesNotCountSameDirectoryTwiceWithTrailingSeparator()
    {
        using var fixture = new Fixture();
        string path = fixture.Write("cache.bin");
        var targetWithSeparator = fixture.Target with { Path = fixture.Root + Path.DirectorySeparatorChar };

        var plan = CleanupEngine.AnalyzeLocal([targetWithSeparator, fixture.Target], CancellationToken.None);

        Assert.Equal(path, Assert.Single(plan.Files).Path);
    }

    [Fact]
    public async Task AnalyzeReadsRemovablePortableSettingsForCustomPaths()
    {
        using var fixture = new Fixture(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            "cleanup-preview-" + Guid.NewGuid().ToString("N")));
        string candidate = fixture.Write(@"custom\nested\candidate.bin");
        string settings = fixture.Write(@"portable\settings.json");
        string custom = Path.GetDirectoryName(Path.GetDirectoryName(candidate))!;
        string json = System.Text.Json.JsonSerializer.Serialize(new { CustomCleanPaths = new[] { custom } });
        File.WriteAllText(settings, json);
        DateTime written = File.GetLastWriteTimeUtc(settings);

        var plan = await CleanupEngine.AnalyzeLocalAsync(settings, CancellationToken.None, _ => 2);

        Assert.Contains(plan.Files, file => file.Path == candidate && file.Target.IsCustom);
        Assert.Equal(written, File.GetLastWriteTimeUtc(settings));
        Assert.Equal(json, File.ReadAllText(settings));
    }

    [Fact]
    public async Task ApplyDeletesOnlyUnchangedCandidatesAndReportsChanges()
    {
        using var fixture = new Fixture();
        string unchanged = fixture.Write("unchanged.bin");
        File.SetAttributes(unchanged, FileAttributes.ReadOnly);
        string replaced = fixture.Write("replaced.bin");
        DateTime created = File.GetCreationTimeUtc(replaced);
        DateTime written = File.GetLastWriteTimeUtc(replaced);
        string moved = Path.Combine(fixture.Root, "original-moved.bin");
        string missing = fixture.Write("missing.bin");
        string modified = fixture.Write("modified.bin");
        var plan = CleanupEngine.AnalyzeLocal([fixture.Target], CancellationToken.None);
        Assert.Equal(4, plan.Files.Count);
        File.Move(replaced, moved);
        fixture.Write("replaced.bin");
        File.SetCreationTimeUtc(replaced, created);
        File.SetLastWriteTimeUtc(replaced, written);
        File.Delete(missing);
        File.WriteAllText(modified, "edited");
        string newFile = fixture.Write("new.bin");

        var result = await CleanupEngine.ApplyPreviewAsync(plan);

        Assert.False(File.Exists(unchanged));
        Assert.Equal(1, result.Deleted);
        Assert.Equal(3, result.Skipped.Count);
        Assert.Contains(result.Skipped, x => x.Path == missing && x.Reason == "CleanupPreview_OmitMissing");
        foreach (string changed in new[] { replaced, modified })
            Assert.Contains(result.Skipped, x => x.Path == changed && x.Reason == "CleanupPreview_OmitChanged");
        Assert.Equal("data", File.ReadAllText(newFile));
        Assert.Equal("data", File.ReadAllText(replaced));
        Assert.Equal("data", File.ReadAllText(moved));
    }

    [Fact]
    public async Task ApplyDoesNotTraverseAReplacementDirectoryLink()
    {
        using var fixture = new Fixture();
        string candidate = fixture.Write(@"cache\file.bin");
        string outside = fixture.Write(@"outside\file.bin");
        string cache = Path.GetDirectoryName(candidate)!;
        var plan = CleanupEngine.AnalyzeLocal([new CleanupTarget(cache, "", false)], CancellationToken.None);
        Assert.Single(plan.Files);
        Directory.Move(cache, cache + "-original");
        Directory.CreateSymbolicLink(cache, Path.GetDirectoryName(outside)!);

        var result = await CleanupEngine.ApplyPreviewAsync(plan);

        Assert.Equal(0, result.Deleted);
        Assert.Equal(new CleanupExclusion(candidate, "CleanupPreview_OmitLink"), Assert.Single(result.Skipped));
        Assert.Equal("data", File.ReadAllText(outside));
    }

    [Fact]
    public async Task OneClickApplyRunsDescribedStepsEvenWithoutFileCandidates()
    {
        using var fixture = new Fixture();
        var calls = new List<string>();
        var plan = CleanupEngine.AnalyzeLocal([fixture.Target], CancellationToken.None);
        Assert.Empty(plan.Files);
        Assert.Empty(calls);

        var result = await CleanupOps.ApplyOneClickPreviewAsync(plan,
            () => calls.Add("stop"),
            () => { calls.Add("prefetch"); return Task.FromResult<(bool, CleanItem?)>((true, null)); },
            () => { calls.Add("dns"); return false; },
            () => { calls.Add("bin"); return true; },
            () => calls.Add("restore"));

        Assert.Equal(new[] { "stop", "prefetch", "dns", "bin", "restore" }, calls);
        Assert.Equal("CleanupPreview_StepDns", Assert.Single(result.FailedSteps));
        Assert.Equal(0, result.Files.Deleted);
    }

    [Fact]
    public async Task OneClickApplyReportPersistsOnlySuccessfulDeletions()
    {
        using var fixture = new Fixture();
        string removed = fixture.Write(@"custom\private\removed.bin");
        string changed = fixture.Write(@"custom\other\changed.bin");
        string custom = Path.Combine(fixture.Root, "custom");
        string extra = Path.Combine(fixture.Root, "additional-browser-profile");
        fixture.Write(@"additional-browser-profile\cache.bin");
        var plan = CleanupEngine.AnalyzeLocal(
            [new CleanupTarget(custom, custom, false) { IsCustom = true }, new CleanupTarget(extra, extra, false)],
            CancellationToken.None);
        File.AppendAllText(changed, "changed");

        var result = await CleanupOps.ApplyOneClickPreviewAsync(plan,
            () => { }, () => Task.FromResult<(bool, CleanItem?)>((true, null)), () => true, () => false, () => { });
        string report = CleanupReportWindow.Save(result.Report, "One click", DateTime.Now, TimeSpan.Zero,
            Path.Combine(fixture.Root, "reports"));
        using var json = System.Text.Json.JsonDocument.Parse(File.ReadAllText(report));

        Assert.Equal(2, json.RootElement.GetProperty("TotalFiles").GetInt32());
        var paths = json.RootElement.GetProperty("Items").EnumerateArray()
            .Select(row => row.GetProperty("Path").GetString()).ToArray();
        Assert.Contains(custom, paths);
        Assert.DoesNotContain(Path.GetDirectoryName(removed), paths);
        Assert.DoesNotContain(extra, paths);
        Assert.False(File.Exists(removed));
        Assert.True(File.Exists(changed));
    }

    [Fact]
    public async Task OneClickApplyReportTotalsSmallTargetsBeforeRounding()
    {
        using var fixture = new Fixture();
        var targets = Enumerable.Range(0, 50).Select(i =>
        {
            string relative = Path.Combine($"custom-{i}", "cache.bin");
            string path = fixture.Write(relative);
            File.WriteAllBytes(path, new byte[4096]);
            return new CleanupTarget(Path.GetDirectoryName(path)!, "", false) { IsCustom = true };
        }).ToArray();
        var plan = CleanupEngine.AnalyzeLocal(targets, CancellationToken.None);

        var result = await CleanupOps.ApplyOneClickPreviewAsync(plan,
            () => { }, () => Task.FromResult<(bool, CleanItem?)>((true, null)), () => true, () => false, () => { });
        string report = CleanupReportWindow.Save(result.Report, "One click", DateTime.Now, TimeSpan.Zero,
            Path.Combine(fixture.Root, "reports"));
        using var json = System.Text.Json.JsonDocument.Parse(File.ReadAllText(report));

        Assert.Equal(50, json.RootElement.GetProperty("TotalFiles").GetInt32());
        Assert.Equal(0.20, json.RootElement.GetProperty("TotalMB").GetDouble());
    }

    [Fact]
    public async Task OneClickApplyDeadlineStopsDeletionsAndRestoresServices()
    {
        using var fixture = new Fixture();
        using var deadline = new CancellationTokenSource();
        string candidate = fixture.Write("unchanged.bin");
        var plan = CleanupEngine.AnalyzeLocal([fixture.Target], CancellationToken.None);
        var calls = new List<string>();

        var result = await CleanupOps.ApplyOneClickPreviewAsync(plan,
            () => { calls.Add("stop"); deadline.Cancel(); },
            () => { calls.Add("prefetch"); return Task.FromResult<(bool, CleanItem?)>((true, null)); },
            () => { calls.Add("dns"); return true; },
            () => { calls.Add("recycle"); return true; },
            () => calls.Add("restore"),
            deadline.Token);

        Assert.True(File.Exists(candidate));
        Assert.Equal(new[] { "stop", "restore" }, calls);
        Assert.True(result.TimedOut);
    }

    [Fact]
    public async Task OneClickApplyDeadlineReportsFilesDeletedBeforeTimeout()
    {
        using var fixture = new Fixture();
        using var deadline = new CancellationTokenSource();
        string untouched = fixture.Write("custom/custom.bin");
        var custom = new CleanupTarget(Path.GetDirectoryName(untouched)!, "custom", false) { IsCustom = true };
        string standard = fixture.Write("standard/standard.bin");
        var plan = CleanupEngine.AnalyzeLocal([new CleanupTarget(Path.GetDirectoryName(standard)!, "", false), custom],
            CancellationToken.None);
        var calls = new List<string>();

        var result = await CleanupOps.ApplyOneClickPreviewAsync(plan,
            () => calls.Add("stop"),
            () => { calls.Add("prefetch"); deadline.Cancel(); return Task.FromResult<(bool, CleanItem?)>((true, null)); },
            () => { calls.Add("dns"); return true; },
            () => { calls.Add("recycle"); return true; },
            () => calls.Add("restore"),
            deadline.Token);

        string report = CleanupReportWindow.Save(result.Report, "One click", DateTime.Now, TimeSpan.Zero,
            Path.Combine(fixture.Root, "reports"));
        using var json = System.Text.Json.JsonDocument.Parse(File.ReadAllText(report));
        Assert.True(result.TimedOut);
        Assert.Equal(1, json.RootElement.GetProperty("TotalFiles").GetInt32());
        Assert.Equal(new[] { "stop", "prefetch", "restore" }, calls);
        Assert.False(File.Exists(standard));
        Assert.True(File.Exists(untouched));
    }

    [Fact]
    public async Task OneClickDeadlinePreservesPartialPrefetchTotalsAndRestoresServices()
    {
        using var fixture = new Fixture();
        using var deadline = new CancellationTokenSource();
        for (int i = 0; i < 300; i++) fixture.Write($"{i}.bin");
        var calls = new List<string>();

        var result = await CleanupOps.ApplyOneClickPreviewAsync(new CleanupPlan([], []),
            () => calls.Add("stop"),
            () => CleanupOps.CleanPrefetchAsync(fixture.Target, new CancelOnProgress(deadline), deadline.Token),
            () => { calls.Add("dns"); return true; },
            () => { calls.Add("recycle"); return true; },
            () => calls.Add("restore"),
            deadline.Token);

        Assert.True(result.TimedOut);
        Assert.Equal(["stop", "restore"], calls);
        Assert.Contains("CleanupPreview_StepPrefetch", result.FailedSteps);
        var item = Assert.Single(result.Report);
        Assert.Equal(250, item.Files);
        Assert.Equal(1000 / 1048576d, item.MB);
        Assert.Equal(50, Directory.GetFiles(fixture.Root).Length);
    }

    private sealed class CancelOnProgress(CancellationTokenSource deadline) : IProgress<string>
    {
        public void Report(string _) => deadline.Cancel();
    }

    [Fact]
    public async Task OneClickApplyRestoresServicesWhenDescribedStepThrows()
    {
        var plan = new CleanupPlan([], []);
        bool restored = false;

        await Assert.ThrowsAsync<IOException>(() => CleanupOps.ApplyOneClickPreviewAsync(plan,
            () => { }, () => throw new IOException(), () => true, () => true, () => restored = true));

        Assert.True(restored);
    }

    private sealed class Fixture : IDisposable
    {
        public Fixture(string? root = null) =>
            Root = (root is null ? Directory.CreateTempSubdirectory("cleanup-preview-") : Directory.CreateDirectory(root)).FullName;

        public string Root { get; }
        public CleanupTarget Target => new(Root, Root, false);

        public string Write(string relativePath)
        {
            string path = Path.Combine(Root, relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "data");
            return path;
        }

        public void Dispose()
        {
            foreach (string path in Directory.EnumerateFiles(Root, "*", new EnumerationOptions
            {
                RecurseSubdirectories = true,
                AttributesToSkip = FileAttributes.ReparsePoint
            })) File.SetAttributes(path, FileAttributes.Normal);
            Directory.Delete(Root, recursive: true);
        }
    }
}
