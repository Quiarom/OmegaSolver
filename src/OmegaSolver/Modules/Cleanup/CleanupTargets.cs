using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using OmegaSolver.Core;

namespace OmegaSolver.Modules.Cleanup;

public sealed record CleanupTarget(string Path, string Label, bool DeepOnly)
{
    internal bool IsCustom { get; init; }
}

public static class CleanupTargets
{
    public static List<CleanupTarget> Build(Settings settings, bool deep) => Build(settings, deep, null);

    internal static List<CleanupTarget> Build(Settings settings, bool deep, Action<string, string>? excluded)
    {
        var targets = new List<CleanupTarget>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        IDisposable? OpenForPreview(string path)
        {
            try
            {
                var lease = CleanupPreviewAccess.LockDirectory(path, out string reason);
                if (lease is null) excluded?.Invoke(path, reason);
                return lease;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                excluded?.Invoke(path, "CleanupPreview_OmitInaccessible");
                return null;
            }
        }

        void Add(string path, string label, bool deepOnly)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(path)) return;
                string full = Path.GetFullPath(path);
                using var lease = excluded is null ? null : OpenForPreview(full);
                if (excluded is null ? !Directory.Exists(path) : lease is null) return;
                if (!seen.Add(full.TrimEnd('\\'))) return;
                targets.Add(new CleanupTarget(full, label, deepOnly));
            }
            catch
            {
                // Una ruta inaccesible simplemente no se agrega.
            }
        }

        Add(Path.GetTempPath(), "Temporales del usuario", false);
        Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Temp"),
            "Temporales del sistema", false);

        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        Func<string, IDisposable?>? open = excluded is null ? null : OpenForPreview;
        AddBrowserCaches(local, @"Microsoft\Edge\User Data", "Edge", Add, open);
        AddBrowserCaches(local, @"Google\Chrome\User Data", "Chrome", Add, open);
        AddFirefoxCaches(local, Add, open);

        if (deep)
        {
            string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            Add(Path.Combine(windows, "Prefetch"), "Prefetch", true);
            Add(Path.Combine(windows, @"SoftwareDistribution\Download"), "Descargas de Windows Update", true);
            Add(Path.Combine(windows, @"Logs\CBS"), "Registros de CBS antiguos", true);
        }

        foreach (string custom in settings.CustomCleanPaths ?? [])
        {
            using var lease = excluded is null ? null : OpenForPreview(custom?.Trim().Trim('"') ?? "");
            if (excluded is not null && lease is null) continue;
            if (TryGetSafeCustomPath(custom, out string full))
                targets.Add(new CleanupTarget(full, "Ruta personalizada: " + custom, deep) { IsCustom = true });
            else
                excluded?.Invoke(custom ?? "", "CleanupPreview_OmitProtected");
        }

        return targets;
    }

    /// <summary>
    /// Solo carpetas de cache de cada perfil de Chromium. NUNCA se toca el perfil
    /// completo: ahi viven marcadores, historial y contrasenas.
    /// </summary>
    private static void AddBrowserCaches(string local, string userDataRelative, string browser,
        Action<string, string, bool> add, Func<string, IDisposable?>? open)
    {
        string userData = Path.Combine(local, userDataRelative);
        string[] caches = { "Cache", "Code Cache", "GPUCache" };
        string[] skipProfiles = { "System Profile", "Guest Profile", "Snapshots", "Crashpad", "ShaderCache" };

        try
        {
            using var lease = open?.Invoke(userData);
            if (open is null ? !Directory.Exists(userData) : lease is null) return;

            bool found = false;
            foreach (string profilePath in Directory.EnumerateDirectories(userData))
            {
                string profile = Path.GetFileName(profilePath);
                if (skipProfiles.Contains(profile, StringComparer.OrdinalIgnoreCase)) continue;

                foreach (string cache in caches)
                {
                    string path = Path.Combine(profilePath, cache);
                    if (open is null && !Directory.Exists(path)) continue;
                    add(path, $"Cache de {browser} ({profile}/{cache})", false);
                    found = true;
                }
            }

            if (!found)
            {
                // Estructura antigua o perfil unico.
                foreach (string cache in caches)
                    add(Path.Combine(userData, "Default", cache), $"Cache de {browser} (Default/{cache})", false);
            }
        }
        catch
        {
            // Si el navegador no esta o la ruta es rara, no se agrega nada.
        }
    }

    /// <summary>
    /// Solo las carpetas de cache de cada perfil de Firefox; el perfil completo
    /// contiene bookmarks, logins y sesiones.
    /// </summary>
    private static void AddFirefoxCaches(string local, Action<string, string, bool> add, Func<string, IDisposable?>? open)
    {
        string profiles = Path.Combine(local, @"Mozilla\Firefox\Profiles");
        string[] caches = { "cache2", "startupCache", "thumbnails", "shader-cache", "OfflineCache" };

        try
        {
            using var lease = open?.Invoke(profiles);
            if (open is null ? !Directory.Exists(profiles) : lease is null) return;
            foreach (string profilePath in Directory.EnumerateDirectories(profiles))
            {
                string profile = Path.GetFileName(profilePath);
                foreach (string cache in caches)
                {
                    string path = Path.Combine(profilePath, cache);
                    if (open is not null || Directory.Exists(path))
                        add(path, $"Cache de Firefox ({profile}/{cache})", false);
                }
            }
        }
        catch
        {
            // Firefox no instalado o perfiles ilegibles.
        }
    }

    public static bool IsSafeCustomPath(string? path) => TryGetSafeCustomPath(path, out _);

    internal static bool TryGetSafeCustomPath(string? path, out string fullPath)
    {
        fullPath = string.Empty;
        if (string.IsNullOrWhiteSpace(path)) return false;

        string full;
        try
        {
            string input = path.Trim().Trim('"');
            if (!Path.IsPathFullyQualified(input) || Path.GetPathRoot(input)?.Length != 3)
                return false;

            full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(input));
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException)
        {
            return false;
        }

        if (SystemTools.IsDriveRoot(full) || !Directory.Exists(full) || !IsCanonicalDirectory(full))
            return false;

        string[] protectedTrees =
        {
            Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86)
        };

        string[] blocked =
        [
            .. protectedTrees,
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            Environment.GetFolderPath(Environment.SpecialFolder.Desktop),
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),
            Environment.GetFolderPath(Environment.SpecialFolder.MyMusic),
            Environment.GetFolderPath(Environment.SpecialFolder.MyVideos),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads"),
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData)
        ];

        if (blocked.Any(candidate => IsWithin(candidate, full)) ||
            protectedTrees.Any(candidate => IsWithin(full, candidate)))
            return false;

        fullPath = full;
        return true;
    }

    internal static bool IsWithin(string path, string parent)
    {
        if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(parent)) return false;
        path = Path.TrimEndingDirectorySeparator(path);
        parent = Path.TrimEndingDirectorySeparator(parent);
        return string.Equals(path, parent, StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith(parent + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsCanonicalDirectory(string path)
    {
        using var handle = OpenDirectory(path, 0, FileShare.ReadWrite | FileShare.Delete);
        return IsCanonicalDirectory(path, handle);
    }

    internal static IDisposable? LockCustomDirectory(string path)
    {
        const uint FileListDirectory = 0x00000001;
        var ancestors = new Stack<string>();
        for (var directory = new DirectoryInfo(path); directory.Parent is { } parent; directory = parent)
            ancestors.Push(directory.FullName);

        var lease = new DirectoryLease();
        bool locked = false;
        try
        {
            foreach (string ancestor in ancestors)
            {
                var handle = OpenDirectory(ancestor, FileListDirectory, FileShare.Read);
                lease.Handles.Push(handle);
                if (!IsCanonicalDirectory(ancestor, handle)) return null;
            }

            locked = ancestors.Count > 0;
            return locked ? lease : null;
        }
        finally
        {
            if (!locked) lease.Dispose();
        }
    }

    private sealed class DirectoryLease : IDisposable
    {
        public Stack<SafeFileHandle> Handles { get; } = new();

        public void Dispose()
        {
            while (Handles.TryPop(out var handle))
                handle.Dispose();
        }
    }

    private static SafeFileHandle OpenDirectory(string path, uint access, FileShare shareMode)
    {
        const uint FileFlagBackupSemantics = 0x02000000;
        return CreateFileW(@"\\?\" + path, access, shareMode, 0, FileMode.Open, FileFlagBackupSemantics, 0);
    }

    private static bool IsCanonicalDirectory(string path, SafeFileHandle handle)
    {
        string expected = @"\\?\" + path;
        if (handle.IsInvalid) return false;

        var resolved = new StringBuilder(expected.Length + 1);
        uint length = GetFinalPathNameByHandleW(handle, resolved, (uint)resolved.Capacity, 0);
        return length == expected.Length &&
            string.Equals(resolved.ToString(), expected, StringComparison.OrdinalIgnoreCase);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern SafeFileHandle CreateFileW(string fileName, uint access, FileShare shareMode,
        nint securityAttributes, FileMode creationDisposition, uint flags, nint template);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle, StringBuilder path,
        uint pathLength, uint flags);
}
