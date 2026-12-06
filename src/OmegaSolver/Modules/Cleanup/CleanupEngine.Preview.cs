using System.IO;
using System.Text.Json;
using OmegaSolver.Core;

namespace OmegaSolver.Modules.Cleanup;

internal sealed record CleanupCandidate(CleanupTarget Target, string Path, CleanupPreviewAccess.Identity Identity,
    CleanupPreviewAccess.DirectoryIdentity DirectoryIdentity);
internal sealed record CleanupExclusion(string Path, string Reason);
internal sealed record CleanupPlan(IReadOnlyList<CleanupCandidate> Files, IReadOnlyList<CleanupExclusion> Exclusions);
internal sealed record CleanupDeletion(CleanupTarget Target, int Count, long Bytes);
internal sealed record CleanupApplyResult(IReadOnlyList<CleanupDeletion> Locations, IReadOnlyList<CleanupExclusion> Skipped)
{
    internal int Deleted => Locations.Sum(location => location.Count);
}

public static partial class CleanupEngine
{
    private static readonly EnumerationOptions PreviewEnumeration = new() { AttributesToSkip = 0 };

    internal static Task<CleanupPlan> AnalyzeLocalAsync(CancellationToken token) =>
        AnalyzeLocalAsync(Settings.FilePath, token);

    internal static Task<CleanupPlan> AnalyzeLocalAsync(string settingsPath, CancellationToken token,
        Func<string, uint>? driveType = null) => Task.Run(() =>
    {
        var exclusions = new List<CleanupExclusion>();
        void Exclude(string path, string reason) => exclusions.Add(new(path, reason));
        var settings = new Settings();
        using (var parent = CleanupPreviewAccess.LockDirectory(Path.GetDirectoryName(settingsPath)!, out string directoryReason,
            allowRemovable: true, driveType: driveType))
        {
            if (parent is not null)
            {
                try
                {
                    using var file = CleanupPreviewAccess.OpenSettings(settingsPath);
                    if (CleanupPreviewAccess.TryReadSettingsAttributes(file, out string reason))
                    {
                        using var stream = new FileStream(file, FileAccess.Read);
                        settings = Settings.ReadForCleanupPreview(stream);
                    }
                    else if (reason != "CleanupPreview_OmitMissing") Exclude(settingsPath, reason);
                }
                catch (Exception ex) when (IsPreviewAccessError(ex) || ex is JsonException)
                {
                    Exclude(settingsPath, "CleanupPreview_OmitInaccessible");
                }
            }
            else if (directoryReason != "CleanupPreview_OmitMissing") Exclude(settingsPath, directoryReason);
        }
        token.ThrowIfCancellationRequested();
        var targets = CleanupTargets.Build(settings, deep: false, Exclude);
        return AnalyzeLocal(targets, token, exclusions);
    }, token);

    internal static CleanupPlan AnalyzeLocal(IEnumerable<CleanupTarget> targets, CancellationToken token,
        List<CleanupExclusion>? exclusions = null)
    {
        var files = new List<CleanupCandidate>();
        exclusions ??= new List<CleanupExclusion>();
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var target in targets)
        {
            var pending = new Stack<string>();
            pending.Push(target.Path);
            while (pending.TryPop(out string? directory))
            {
                token.ThrowIfCancellationRequested();
                using var lease = CleanupPreviewAccess.LockDirectory(directory, out string directoryReason);
                if (lease is null)
                {
                    exclusions.Add(new(directory, directoryReason));
                    continue;
                }
                if (IsPreviewProtected(Path.TrimEndingDirectorySeparator(directory) + Path.DirectorySeparatorChar, target) ||
                    (target.IsCustom && directory == target.Path && !CleanupTargets.IsSafeCustomPath(directory)))
                {
                    exclusions.Add(new(directory, "CleanupPreview_OmitProtected"));
                    continue;
                }
                if (!visited.Add(Path.TrimEndingDirectorySeparator(directory))) continue;
                if (!lease.TryReadIdentity(out var directoryIdentity))
                {
                    exclusions.Add(new(directory, "CleanupPreview_OmitInaccessible"));
                    continue;
                }

                try
                {
                    foreach (var entry in new DirectoryInfo(directory).EnumerateFileSystemInfos("*", PreviewEnumeration))
                    {
                        token.ThrowIfCancellationRequested();
                        try
                        {
                            if (IsPreviewProtected(entry is DirectoryInfo
                                    ? entry.FullName + Path.DirectorySeparatorChar : entry.FullName, target))
                                exclusions.Add(new(entry.FullName, "CleanupPreview_OmitProtected"));
                            else if (CleanupPreviewAccess.IsUnsafe(entry.Attributes))
                                exclusions.Add(new(entry.FullName, "CleanupPreview_OmitLink"));
                            else if (entry is DirectoryInfo)
                                pending.Push(entry.FullName);
                            else
                            {
                                using var handle = CleanupPreviewAccess.OpenFile(entry.FullName, forDeletion: false);
                                if (CleanupPreviewAccess.TryReadIdentity(handle, out var identity, out string reason))
                                    files.Add(new(target, entry.FullName, identity, directoryIdentity));
                                else exclusions.Add(new(entry.FullName, reason));
                            }
                        }
                        catch (Exception ex) when (IsPreviewAccessError(ex))
                        {
                            exclusions.Add(new(entry.FullName, "CleanupPreview_OmitInaccessible"));
                        }
                    }
                }
                catch (Exception ex) when (IsPreviewAccessError(ex))
                {
                    exclusions.Add(new(directory, "CleanupPreview_OmitInaccessible"));
                }
            }
        }
        return new(files.AsReadOnly(), exclusions.AsReadOnly());
    }

    internal static Task<CleanupApplyResult> ApplyPreviewAsync(CleanupPlan plan,
        CancellationToken token = default) => Task.Run(() =>
    {
        var skipped = new List<CleanupExclusion>();
        var locations = new List<CleanupDeletion>();
        if (token.IsCancellationRequested) return new CleanupApplyResult([], []);
        foreach (var group in plan.Files.GroupBy(file => (file.Target, Directory: Path.GetDirectoryName(file.Path)!)))
        {
            if (token.IsCancellationRequested) break;
            var (target, directory) = group.Key;
            using var lease = CleanupPreviewAccess.LockDirectory(directory, out string directoryReason);
            bool validTarget = lease is not null && CleanupTargets.IsWithin(directory, target.Path) &&
                !IsPreviewProtected(Path.TrimEndingDirectorySeparator(directory) + Path.DirectorySeparatorChar, target) &&
                (!target.IsCustom || CleanupTargets.IsSafeCustomPath(target.Path));
            CleanupPreviewAccess.DirectoryIdentity directoryIdentity = default;
            bool verifiedDirectory = validTarget && lease!.TryReadIdentity(out directoryIdentity);
            int deleted = 0;
            long bytes = 0;
            foreach (var candidate in group)
            {
                if (token.IsCancellationRequested) break;
                if (!validTarget || IsPreviewProtected(candidate.Path, target))
                {
                    skipped.Add(new(candidate.Path, lease is null ? directoryReason : "CleanupPreview_OmitProtected"));
                    continue;
                }
                if (!verifiedDirectory || directoryIdentity != candidate.DirectoryIdentity)
                {
                    skipped.Add(new(candidate.Path, verifiedDirectory
                        ? "CleanupPreview_OmitChanged" : "CleanupPreview_OmitInaccessible"));
                    continue;
                }

                using var handle = CleanupPreviewAccess.OpenFile(candidate.Path, forDeletion: true);
                bool verifiedFile = CleanupPreviewAccess.TryReadIdentity(handle, out var identity, out string reason);
                if (token.IsCancellationRequested) break;
                if (!verifiedFile)
                    skipped.Add(new(candidate.Path, reason));
                else if (identity != candidate.Identity)
                    skipped.Add(new(candidate.Path, "CleanupPreview_OmitChanged"));
                else if (CleanupPreviewAccess.DeleteFile(handle))
                {
                    deleted++;
                    bytes += identity.Length;
                }
                else skipped.Add(new(candidate.Path, "CleanupPreview_OmitDelete"));
            }
            if (deleted > 0) locations.Add(new(target, deleted, bytes));
        }
        return new CleanupApplyResult(locations.AsReadOnly(), skipped.AsReadOnly());
    });

    private static bool IsPreviewProtected(string path, CleanupTarget target) =>
        Protected(path, target.IsCustom ? IsProtectedCustomPath : null) || IsProtectedCustomPath(path);

    private static bool IsPreviewAccessError(Exception error) =>
        error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException;
}
