using System.IO;
using System.Text.RegularExpressions;
using OmegaSolver.Core;

namespace OmegaSolver.Modules.Cleanup;

public sealed class CleanupReport
{
    public long BytesFreed { get; set; }
    public int FilesDeleted { get; set; }
    public int FilesSkipped { get; set; }
    public int DirectoriesDeleted { get; set; }
    public bool Cancelled { get; set; }
    public List<string> Targets { get; } = new();
    public List<string> Errors { get; } = new();
}

public static partial class CleanupEngine
{
    private static readonly HashSet<string> PortableFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        "portable.flag",
        "OmegaSolver.dll",
        "OmegaSolver.deps.json",
        "OmegaSolver.runtimeconfig.json",
        "System.Management.dll",
        @"runtimes\win\lib\net10.0\System.Management.dll"
    };

    private static readonly Regex InnoUninstallerFile = new(
        @"\Aunins[0-9]{3}\.(?:exe|dat|msg)\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // Se recorre a mano: con RecurseSubdirectories .NET puede entrar en
    // junctions y borrar fuera de la carpeta objetivo.
    private static readonly EnumerationOptions FlatEnumeration = new()
    {
        RecurseSubdirectories = false,
        IgnoreInaccessible = false,
        AttributesToSkip = 0,          // incluye ocultos y de sistema (UTF-16 logs, etc.)
        ReturnSpecialDirectories = false,
        MatchType = MatchType.Simple
    };

    public static Task<CleanupReport> RunAsync(
        IEnumerable<CleanupTarget> targets,
        IProgress<string>? progress,
        CancellationToken cancellationToken) =>
        RunAsync(targets, progress, IsProtectedCustomPath, cancellationToken);

    internal static Task<CleanupReport> RunAsync(
        IEnumerable<CleanupTarget> targets,
        IProgress<string>? progress,
        CancellationToken cancellationToken,
        CleanupReport report) =>
        RunAsync(targets, progress, IsProtectedCustomPath, cancellationToken, report);

    internal static async Task<CleanupReport> RunAsync(
        IEnumerable<CleanupTarget> targets,
        IProgress<string>? progress,
        Func<string, bool> protectedCustomPath,
        CancellationToken cancellationToken,
        CleanupReport? report = null)
    {
        report ??= new CleanupReport();

        foreach (CleanupTarget target in targets)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await Task.Run(() => CleanTarget(target, report, progress, protectedCustomPath, cancellationToken), cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                RecordFailure("CleanTarget", ex, report);
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        return report;
    }

    public static Task<(long Bytes, int Files)> MeasureAsync(
        IEnumerable<CleanupTarget> targets,
        CancellationToken cancellationToken)
    {
        return Task.Run(() =>
        {
            long bytes = 0;
            int files = 0;

            foreach (CleanupTarget target in targets)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var directory = new DirectoryInfo(target.Path);
                if (!directory.Exists) continue;

                var allDirs = new List<DirectoryInfo>();
                void ReportFailure(string operation, Exception ex) =>
                    RecordFailure(operation, ex, measuring: true);
                foreach (FileInfo file in EnumerateFiles(directory, allDirs,
                             target.IsCustom ? IsProtectedCustomPath : null, ReportFailure, cancellationToken))
                {
                    try
                    {
                        bytes += file.Length;
                        files++;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        ReportFailure("MeasureFile", ex);
                    }
                }
            }

            return (bytes, files);
        }, cancellationToken);
    }

    public static bool FlushDns() => NativeMethods.FlushDns();

    public static bool EmptyRecycleBin() => NativeMethods.EmptyRecycleBin();

    private static void CleanTarget(
        CleanupTarget target,
        CleanupReport report,
        IProgress<string>? progress,
        Func<string, bool> protectedCustomPath,
        CancellationToken cancellationToken)
    {
        using var directoryLease = target.IsCustom ? CleanupTargets.LockCustomDirectory(target.Path) : null;
        if (target.IsCustom && directoryLease is null)
        {
            report.Errors.Add("Limpieza incompleta: no se pudo confirmar y proteger la ruta personalizada.");
            return;
        }

        var directory = new DirectoryInfo(target.Path);
        if (!directory.Exists) return;

        report.Targets.Add(target.Label);
        var allDirs = new List<DirectoryInfo>();
        int processed = 0;
        void ReportFailure(string operation, Exception ex) => RecordFailure(operation, ex, report);

        foreach (FileInfo file in EnumerateFiles(directory, allDirs,
                     target.IsCustom ? protectedCustomPath : null, ReportFailure, cancellationToken))
        {
            if (TryDeleteFile(file, out long length))
            {
                report.FilesDeleted++;
                report.BytesFreed += length;
            }
            else
            {
                report.FilesSkipped++;
            }

            processed++;
            if (processed % 250 == 0)
                progress?.Report($"{target.Label}: {report.FilesDeleted} archivos, {Humanize.Bytes(report.BytesFreed)}...");
        }

        // De lo mas profundo hacia arriba; solo se borran si quedaron vacios.
        foreach (DirectoryInfo subdirectory in allDirs
                     .OrderByDescending(d => d.FullName.Count(c => c == '\\')))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                if (!subdirectory.Exists) continue;
                if (subdirectory.EnumerateFileSystemInfos().Any()) continue;
                subdirectory.Delete(recursive: false);
                report.DirectoriesDeleted++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                ReportFailure("RemoveEmptyDirectory", ex);
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        progress?.Report($"{target.Label}: {report.FilesDeleted} archivos, {Humanize.Bytes(report.BytesFreed)}.");
    }

    private static IEnumerable<FileInfo> EnumerateFiles(
        DirectoryInfo root,
        List<DirectoryInfo> allDirectories,
        Func<string, bool>? protectedCustomPath,
        Action<string, Exception> reportFailure,
        CancellationToken cancellationToken)
    {
        var stack = new Stack<DirectoryInfo>();
        stack.Push(root);

        while (stack.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            DirectoryInfo current = stack.Pop();

            FileSystemInfo[] entries;
            try { entries = current.GetFileSystemInfos("*", FlatEnumeration); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                reportFailure("EnumerateDirectory", ex);
                continue;
            }
            if (current != root) allDirectories.Add(current);

            foreach (FileSystemInfo entry in entries)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (Protected(entry.FullName, protectedCustomPath, reportFailure)) continue;

                FileInfo? file = null;
                DirectoryInfo? subdirectory = null;
                try
                {
                    if ((entry.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                    file = entry as FileInfo;
                    if (file is null) subdirectory = entry as DirectoryInfo;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    reportFailure("ReadEntryAttributes", ex);
                    continue;
                }

                if (subdirectory is not null)
                {
                    stack.Push(subdirectory);
                }
                else if (file is not null)
                {
                    yield return file;
                }
            }
        }
    }

    private static bool TryDeleteFile(FileInfo file, out long length)
    {
        length = 0;
        for (int attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                length = file.Length;
                if ((file.Attributes & FileAttributes.ReadOnly) != 0)
                    file.Attributes &= ~FileAttributes.ReadOnly;
                file.Delete();
                return true;
            }
            catch (IOException)
            {
                if (attempt == 1) return false;
                Thread.Sleep(40);
            }
            catch (UnauthorizedAccessException)
            {
                return false;
            }
        }

        return false;
    }

    private static bool Protected(string path, Func<string, bool>? protectedCustomPath,
        Action<string, Exception>? reportFailure = null)
    {
        try
        {
            if (protectedCustomPath is not null) return protectedCustomPath(path);

            string normalized = path.ToLowerInvariant();
            string temp = Path.GetTempPath().TrimEnd('\\').ToLowerInvariant();

            // La publicacion de archivo unico extrae el runtime aqui; borrarlo
            // mientras la app corre la dejaria sin ficheros.
            if (normalized.StartsWith(temp + "\\.net", StringComparison.Ordinal)) return true;
            if (normalized.Contains("\\.net\\", StringComparison.Ordinal)) return true;
            if (normalized.Contains("\\omegasolver", StringComparison.Ordinal)) return true;
            if (normalized.Contains("\\omega-", StringComparison.Ordinal)) return true;
            return false;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            reportFailure?.Invoke("CheckProtectedPath", ex);
            return true;
        }
    }

    private static void RecordFailure(string operation, Exception ex, CleanupReport? report = null, bool measuring = false)
    {
        string diagnostic = $"[Cleanup] operation={operation} exception={ex.GetType().Name} code=0x{ex.HResult:X8}";
        string message = (measuring ? "Medicion incompleta: " : "Limpieza incompleta: ") + diagnostic;
        if (report is not null)
            report.Errors.Add(message);
        else
            Log.Write(message);
    }

    private static bool IsProtectedCustomPath(string path) =>
        IsProtectedCustomPath(path, AppPaths.StateDir, AppPaths.IsPortable ? AppInfo.ExePath : null);

    internal static bool IsProtectedCustomPath(string path, string stateDir, string? portableExePath)
    {
        if (CleanupTargets.IsWithin(path, stateDir) ||
            CleanupTargets.IsWithin(path, Path.Combine(Path.GetTempPath(), ".net")))
            return true;

        string? portableDir = Path.GetDirectoryName(portableExePath);
        if (string.IsNullOrEmpty(portableDir)) return false;

        string relativePath = Path.GetRelativePath(portableDir, path);
        return string.Equals(relativePath, Path.GetFileName(portableExePath), StringComparison.OrdinalIgnoreCase) ||
            PortableFiles.Contains(relativePath) || InnoUninstallerFile.IsMatch(relativePath);
    }
}
