using System.Globalization;
using OmegaSolver.Core;

namespace OmegaSolver.Services;

/// <summary>
/// Limpieza real de macOS: port de CleanupEngine/CleanupTargets de la V5 Windows.
/// Recorrido manual a mano (nunca RecurseSubdirectories: puede entrar en enlaces
/// y borrar fuera de la carpeta objetivo), try/catch por archivo, bytes contados
/// ANTES de borrar y las carpetas de navegador NUNCA enteras (solo Cache/*).
/// Los destinos que piden elevacion (/Library/Caches, /private/var/log) se borran
/// con un comando fijo via osascript admin, sin script ni lista en disco.
/// </summary>
public static class MacCleanup
{
    private const string SystemCacheRoot = "/Library/Caches";
    private const string SystemLogRoot = "/private/var/log";

    private enum CleanMode { UserCache, SystemCache, UserLog, SystemLog, Trash }

    private sealed record CleanTarget(string Label, string Path, CleanMode Mode, bool DeepOnly);

    // ------------------------------------------------------------------ API

    /// <summary>Purga de memoria inactiva (equivalente a "vaciar standby" de Windows).</summary>
    public static async Task<OpResult> PurgeMemoryAsync(IProgress<string>? progress = null, CancellationToken ct = default)
    {
        OmegaLog.Write("[MacCleanup] PurgeMemoryAsync inicio");
        try
        {
            var r = await MacShell.RunElevatedAsync("purge", progress, ct, 300_000).ConfigureAwait(false);
            if (r.Success)
            {
                OmegaLog.Write("[MacCleanup] PurgeMemoryAsync fin: ok");
                return new OpResult(true, MacLoc.L("Run_Ok"));
            }
            OmegaLog.Write($"[MacCleanup] PurgeMemoryAsync fin: fallo ({r.ExitCode}) {r.Output.Trim()}");
            return new OpResult(false, string.Format(MacLoc.L("Run_Fail"), r.ExitCode), r.Output.Trim());
        }
        catch (Exception ex)
        {
            OmegaLog.Exception("MacCleanup.PurgeMemoryAsync", ex);
            return new OpResult(false, ex.Message);
        }
    }

    /// <summary>Flush de DNS (dscacheutil) + reinicio de mDNSResponder con elevacion.</summary>
    public static async Task<OpResult> FlushDnsAsync(IProgress<string>? progress = null, CancellationToken ct = default)
    {
        OmegaLog.Write("[MacCleanup] FlushDnsAsync inicio");
        var flush = await RunDnsStepAsync("dscacheutil",
            () => MacShell.RunAsync("/usr/bin/dscacheutil -flushcache", progress, ct, 30_000, logStandardError: false), ct).ConfigureAwait(false);
        var kick = await RunDnsStepAsync("mDNSResponder", async () =>
        {
            var elevated = await MacShell.RunElevatedAsync(DnsSignalCommand, progress, ct, 60_000, logStandardError: false).ConfigureAwait(false);
            var signal = ReadDnsSignalResult(elevated);
            if (!string.IsNullOrWhiteSpace(signal.Output)) progress?.Report(signal.Output.Trim());
            return signal;
        }, ct).ConfigureAwait(false);
        return SummarizeDns(flush, kick);
    }

    private const string DnsExitMarker = "OMEGA_DNS_EXIT ";
    private const string DnsSignalCommand = "/usr/bin/killall -HUP mDNSResponder 2>&1; printf '\\n" + DnsExitMarker + "%s\\n' \"$?\"";

    private static ShellResult ReadDnsSignalResult(ShellResult elevated)
    {
        if (!elevated.Success) return elevated;
        string output = elevated.Output.TrimEnd();
        int marker = output.LastIndexOf('\n') + 1;
        if (output.AsSpan(marker).StartsWith(DnsExitMarker, StringComparison.Ordinal) &&
            int.TryParse(output.AsSpan(marker + DnsExitMarker.Length), NumberStyles.None, CultureInfo.InvariantCulture, out int exitCode))
            return elevated with { ExitCode = exitCode, Output = output[..marker].TrimEnd() };
        return elevated with { ExitCode = -1, Output = SvcUtil.L3(
            "No se confirmó el resultado de mDNSResponder.", "mDNSResponder's result was not confirmed.",
            "O resultado do mDNSResponder não foi confirmado.") + "\n" + output };
    }

    private static async Task<ShellResult> RunDnsStepAsync(string name, Func<Task<ShellResult>> run, CancellationToken ct)
    {
        ShellResult result;
        try
        {
            ct.ThrowIfCancellationRequested();
            result = await run().ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            result = new ShellResult(-1, ex.Message, TimeSpan.Zero);
        }
        OmegaLog.Write($"[MacCleanup] {DescribeDnsStep(name, result)}");
        return result;
    }

    private static string DescribeDnsStep(string name, ShellResult result)
    {
        string status = result.Success ? $"{MacLoc.L("Run_Ok")} ({result.ExitCode})" : string.Format(MacLoc.L("Run_Fail"), result.ExitCode);
        return $"{name}: {status}";
    }

    private static OpResult SummarizeDns(ShellResult flush, ShellResult kick)
    {
        string detail = DescribeDnsStep("dscacheutil", flush) + "\n" + DescribeDnsStep("mDNSResponder", kick);
        return new OpResult(flush.Success && kick.Success, SvcUtil.L3("Caché DNS", "DNS cache", "Cache DNS"), detail)
        {
            Partial = flush.Success != kick.Success
        };
    }

    public static async Task<OpResult> ResetNetworkAsync(IProgress<string>? progress = null, CancellationToken ct = default)
    {
        OmegaLog.Write("[MacCleanup] ResetNetworkAsync inicio");
        try
        {
            // Solo informativo: lista de servicios de red (la beta NO toca ifconfig).
            var services = await MacShell.RunAsync("networksetup -listallnetworkservices", null, ct, 15_000).ConfigureAwait(false);
            OmegaLog.Write("[MacCleanup] Servicios de red detectados:\n" + services.Output.Trim());

            var dns = await FlushDnsAsync(progress, ct).ConfigureAwait(false);
            if (!dns.Ok) return dns;

            // Renovacion DHCP de en0 sin elevacion; si falla, reintento elevado.
            var dhcp = await MacShell.RunAsync("ipconfig set en0 DHCP", progress, ct, 60_000).ConfigureAwait(false);
            if (!dhcp.Success)
            {
                OmegaLog.Write($"[MacCleanup] ipconfig set en0 DHCP fallo ({dhcp.ExitCode}); reintento elevado");
                dhcp = await MacShell.RunElevatedAsync("ipconfig set en0 DHCP", progress, ct, 120_000).ConfigureAwait(false);
            }

            bool ok = dhcp.Success;
            OmegaLog.Write($"[MacCleanup] ResetNetworkAsync fin: ok={ok}");
            return ok
                ? new OpResult(true, MacLoc.L("Run_Ok"), services.Output.Trim())
                : new OpResult(false, string.Format(MacLoc.L("Run_Fail"), dhcp.ExitCode), dhcp.Output.Trim());
        }
        catch (Exception ex)
        {
            OmegaLog.Exception("MacCleanup.ResetNetworkAsync", ex);
            return new OpResult(false, ex.Message);
        }
    }

    /// <summary>~/.Trash: medicion y vaciado con conteo real.</summary>
    public static Task<(int Files, long Bytes)> MeasureTrashAsync()
    {
        return Task.Run(() =>
        {
            try
            {
                string trash = Path.Combine(MacPaths.Home, ".Trash");
                var (files, bytes, _) = MeasureTree(trash, pruneRoots: null, CancellationToken.None);
                OmegaLog.Write($"[MacCleanup] MeasureTrashAsync: {files} archivos, {SvcUtil.Bytes(bytes)}");
                return (files, bytes);
            }
            catch (Exception ex)
            {
                OmegaLog.Exception("MacCleanup.MeasureTrashAsync", ex);
                return (0, 0L);
            }
        });
    }

    public static async Task<OpResult> EmptyTrashAsync(IProgress<string>? progress = null, CancellationToken ct = default)
    {
        OmegaLog.Write("[MacCleanup] EmptyTrashAsync inicio");
        try
        {
            string trash = Path.Combine(MacPaths.Home, ".Trash");
            if (!Directory.Exists(trash))
                return new OpResult(true, MacLoc.L("Beta_Revert_Empty"));

            var (files, bytes, skipped) = DeleteTreeContents(trash, pruneRoots: null, progress, ct,
                SvcUtil.L3("Papelera", "Trash", "Lixeira"));
            OmegaLog.Write($"[MacCleanup] EmptyTrashAsync fin: {files} archivos, {SvcUtil.Bytes(bytes)} (saltados {skipped})");
            return new OpResult(true, string.Format(MacLoc.L("Beta_Cleanup_Report"), files, SvcUtil.Bytes(bytes)));
        }
        catch (Exception ex)
        {
            OmegaLog.Exception("MacCleanup.EmptyTrashAsync", ex);
            return new OpResult(false, ex.Message);
        }
    }

    /// <summary>Limpieza real con reporte: caches de usuario/sistema, logs, papelera, navegadores, Xcode.</summary>
    public static async Task<OpResult> CleanAsync(bool deep, bool includeTrash,
        IProgress<string>? progress = null, CancellationToken ct = default, bool includeCaches = true, bool includeLogs = true)
    {
        OmegaLog.Write($"[MacCleanup] CleanAsync inicio (deep={deep}, trash={includeTrash})");
        var items = new List<CleanItem>();
        long totalBytes = 0;
        bool incomplete = false;
        bool confirmed = false;

        void ReportError(string label, string reason)
        {
            incomplete = true;
            OmegaLog.Write($"[X] {label}: {reason}");
        }

        void ReportException(string label, Exception error)
        {
            string reason = error switch
            {
                UnauthorizedAccessException => SvcUtil.L3("Acceso denegado", "Access denied", "Acesso negado"),
                IOException => SvcUtil.L3("Error de E/S", "I/O error", "Erro de E/S"),
                _ => SvcUtil.L3("Error de limpieza", "Cleanup error", "Erro de limpeza")
            };
            ReportError(label, $"{reason} ({error.GetType().Name}, 0x{error.HResult:X8})");
        }

        bool Includes(CleanMode mode) => mode switch
        {
            CleanMode.UserLog or CleanMode.SystemLog => includeLogs,
            CleanMode.UserCache or CleanMode.SystemCache => includeCaches,
            _ => true
        };

        try
        {
            var prunedRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var targets = BuildTargets(deep, includeTrash, prunedRoots, Includes, ReportException);

            foreach (var target in targets)
            {
                ct.ThrowIfCancellationRequested();
                progress?.Report(target.Label + "...");
                OmegaLog.Write($"[MacCleanup] Destino: {target.Label} -> {target.Path}");

                int files, errors = 0;
                long bytes;

                try
                {
                    switch (target.Mode)
                    {
                        case CleanMode.SystemCache:
                        case CleanMode.SystemLog:
                            var elevated = await ElevatedDeleteAsync(target.Mode, target.Label, progress, ct).ConfigureAwait(false);
                            if (elevated is null)
                            {
                                ReportError(target.Label, SvcUtil.L3("resultado no confirmado", "result not confirmed", "resultado não confirmado"));
                                continue;
                            }
                            (files, bytes, errors) = elevated.Value;
                            if (errors > 0)
                                ReportError(target.Label, $"{SvcUtil.L3("entradas rechazadas", "entries refused", "entradas recusadas")}: {errors}");
                            break;

                        default: // Destinos de usuario: borrado en proceso (sin elevacion)
                            (files, bytes, _) = DeleteTreeContents(target.Path, PruneSetFor(target.Path, prunedRoots),
                                progress, ct, target.Label, ex =>
                                {
                                    errors++;
                                    ReportException(target.Label, ex);
                                });
                            break;
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    ReportException(target.Label, ex);
                    continue;
                }

                confirmed |= errors == 0 || files > 0;
                items.Add(new CleanItem(target.Label, files, bytes));
                totalBytes += bytes;
                progress?.Report($"{target.Label}: {files} {SvcUtil.Word("archivos", "files", "arquivos")}, {SvcUtil.Bytes(bytes)}.");
            }

            if (deep)
            {
                // La limpieza deep tambien vacia la cache DNS.
                var dns = await FlushDnsAsync(progress, ct).ConfigureAwait(false);
                confirmed |= dns.Ok || dns.Partial;
                if (!dns.Ok) ReportError(dns.Message, dns.Detail);
            }
        }
        catch (OperationCanceledException)
        {
            ReportError("MacCleanup", MacLoc.L("Run_Cancel"));
        }
        catch (Exception ex)
        {
            ReportException("MacCleanup", ex);
        }

        OmegaLog.Write($"[MacCleanup] CleanAsync fin: {items.Count} destinos, {SvcUtil.Bytes(totalBytes)} liberados, incomplete={incomplete}");
        return new OpResult(!incomplete,
            string.Format(MacLoc.L("Beta_Cleanup_Report"), items.Sum(i => (long)i.Files).ToString("N0"), SvcUtil.Bytes(totalBytes)))
        {
            Partial = incomplete && confirmed
        };
    }

    /// <summary>Vista previa de lo que se limpiaria (etiqueta, ruta, archivos, bytes).</summary>
    public static Task<List<CleanupPreviewItem>> PreviewAsync(bool deep, IProgress<string>? progress = null, CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            OmegaLog.Write($"[MacCleanup] PreviewAsync inicio (deep={deep})");
            var preview = new List<CleanupPreviewItem>();
            try
            {
                var prunedRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var target in BuildTargets(deep, includeTrash: true, prunedRoots))
                {
                    ct.ThrowIfCancellationRequested();
                    if (!Directory.Exists(target.Path)) continue;
                    progress?.Report(target.Label + "...");
                    int files = 0;
                    long bytes = 0;
                    try
                    {
                        if (target.Mode == CleanMode.SystemLog)
                        {
                            (files, bytes) = MeasureSystemLog(target.Path);
                        }
                        else
                        {
                            (files, bytes, _) = MeasureTree(target.Path, PruneSetFor(target.Path, prunedRoots), ct);
                        }
                    }
                    catch (Exception ex)
                    {
                        OmegaLog.Exception($"MacCleanup.PreviewAsync({target.Label})", ex);
                    }
                    preview.Add(new CleanupPreviewItem(target.Label, target.Path, files, bytes));
                }
                OmegaLog.Write($"[MacCleanup] PreviewAsync fin: {preview.Count} destinos");
                return preview;
            }
            catch (Exception ex)
            {
                OmegaLog.Exception("MacCleanup.PreviewAsync", ex);
                return preview;
            }
        }, ct);
    }

    // ------------------------------------------------------------- destinos

    private static List<CleanTarget> BuildTargets(bool deep, bool includeTrash, HashSet<string> prunedRoots,
        Func<CleanMode, bool>? includes = null, Action<string, Exception>? reportError = null)
    {
        var targets = new List<CleanTarget>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string home = MacPaths.Home;

        bool IsDirectory(string path)
        {
            if (reportError is null) return Directory.Exists(path);
            try { return (File.GetAttributes(path) & FileAttributes.Directory) != 0; }
            catch (FileNotFoundException) { return false; }
            catch (DirectoryNotFoundException) { return false; }
        }

        void Add(string path, string label, CleanMode mode, bool deepOnly)
        {
            if (includes is not null && (!includes(mode) || !deep && deepOnly)) return;
            try
            {
                if (string.IsNullOrWhiteSpace(path) || !IsDirectory(path)) return;
                string full = Path.GetFullPath(path).TrimEnd('/', '\\');
                if (full.Length < 4 || !seen.Add(full)) return; // nunca raices del sistema
                targets.Add(new CleanTarget(label, full, mode, deepOnly));
            }
            catch (Exception ex) { reportError?.Invoke(label, ex); }
        }

        // Navegadores primero: sus arboles completos quedan EXCLUIDOS del
        // barrido general de ~/Library/Caches para no tocar nunca perfiles.
        PruneRoot(prunedRoots, Path.Combine(home, "Library", "Caches", "Google"));
        PruneRoot(prunedRoots, Path.Combine(home, "Library", "Caches", "Google Chrome"));
        PruneRoot(prunedRoots, Path.Combine(home, "Library", "Caches", "Firefox"));
        PruneRoot(prunedRoots, Path.Combine(home, "Library", "Caches", "Microsoft Edge"));
        PruneRoot(prunedRoots, Path.Combine(home, "Library", "Caches", "Microsoft"));
        PruneRoot(prunedRoots, Path.Combine(home, "Library", "Caches", "com.apple.Safari"));
        PruneRoot(prunedRoots, Path.Combine(home, "Library", "Caches", "CocoaPods"));
        if (includes is null || includes(CleanMode.UserCache))
            AddBrowserCaches(Add, home, prunedRoots, IsDirectory, reportError);

        Add(Path.Combine(home, "Library", "Caches"),
            SvcUtil.L3("Cachés de usuario", "User caches", "Caches do usuário"),
            CleanMode.UserCache, deepOnly: false);

        Add(SystemCacheRoot,
            SvcUtil.L3("Cachés del sistema (requiere permiso)", "System caches (needs permission)", "Caches do sistema (requer permissão)"),
            CleanMode.SystemCache, deepOnly: false);

        Add(Path.Combine(home, "Library", "Logs"),
            SvcUtil.L3("Logs de usuario", "User logs", "Logs do usuário"),
            CleanMode.UserLog, deepOnly: false);

        Add(SystemLogRoot,
            SvcUtil.L3("Logs del sistema (antiguos, requiere permiso)", "System logs (old, needs permission)", "Logs do sistema (antigos, requer permissão)"),
            CleanMode.SystemLog, deepOnly: false);

        // Restos de desarrollo si existen. DerivedData solo en deep (puede
        // costar mucho recompilar); DeviceSupport y CocoaPods son caches puras.
        Add(Path.Combine(home, "Library", "Developer", "Xcode", "DerivedData"),
            "Xcode DerivedData", CleanMode.UserCache, deepOnly: true);
        Add(Path.Combine(home, "Library", "Developer", "Xcode", "iOS DeviceSupport"),
            "Xcode iOS DeviceSupport", CleanMode.UserCache, deepOnly: false);
        Add(Path.Combine(home, "Library", "Caches", "CocoaPods"),
            "CocoaPods", CleanMode.UserCache, deepOnly: false);

        if (includeTrash)
            Add(Path.Combine(home, ".Trash"),
                SvcUtil.L3("Papelera", "Trash", "Lixeira"),
                CleanMode.Trash, deepOnly: false);

        return deep ? targets : targets.Where(t => !t.DeepOnly).ToList();
    }

    private static void PruneRoot(HashSet<string> roots, string path)
    {
        try
        {
            if (Directory.Exists(path))
                roots.Add(Path.GetFullPath(path).TrimEnd('/', '\\'));
        }
        catch { }
    }

    /// <summary>
    /// Solo carpetas de cache de cada perfil. NUNCA se toca el perfil completo:
    /// ahi viven marcadores, historial, sesiones y contrasenas.
    /// </summary>
    private static void AddBrowserCaches(Action<string, string, CleanMode, bool> add, string home, HashSet<string> prunedRoots,
        Func<string, bool> isDirectory, Action<string, Exception>? reportError)
    {
        void AddCache(string path, string label, string browser)
        {
            try
            {
                if (!isDirectory(path)) return;
                add(path, label, CleanMode.UserCache, false);
                PruneRoot(prunedRoots, path);
            }
            catch (Exception ex) { reportError?.Invoke(browser, ex); }
        }

        void AddChromium(string userData, string name)
        {
            try
            {
                if (!isDirectory(userData)) return;
                string[] skipProfiles = { "System Profile", "Guest Profile", "Snapshots", "Crashpad", "ShaderCache", "GraphiteDriverCache" };
                string[] caches = { "Cache", "Code Cache", "GPUCache" };
                foreach (string profilePath in Directory.EnumerateDirectories(userData))
                {
                    string profile = Path.GetFileName(profilePath);
                    if (skipProfiles.Contains(profile)) continue;
                    foreach (string cache in caches)
                    {
                        string path = Path.Combine(profilePath, cache);
                        string label = SvcUtil.L3(
                            $"Cache de {name} ({profile}/{cache})",
                            $"{name} cache ({profile}/{cache})",
                            $"Cache do {name} ({profile}/{cache})");
                        AddCache(path, label, name);
                    }
                }
            }
            catch (Exception ex) { reportError?.Invoke(name, ex); }
        }

        // Chrome real en macOS: ~/Library/Caches/Google/Chrome. Se acepta tambien
        // la variante literal "Google Chrome" del spec si existiera.
        AddChromium(Path.Combine(home, "Library", "Caches", "Google", "Chrome"), "Chrome");
        AddChromium(Path.Combine(home, "Library", "Caches", "Google Chrome"), "Chrome");

        AddChromium(Path.Combine(home, "Library", "Caches", "Microsoft Edge"), "Edge");

        // Firefox: solo carpetas de cache por perfil.
        try
        {
            string profiles = Path.Combine(home, "Library", "Caches", "Firefox", "Profiles");
            string[] caches = { "cache2", "startupCache", "shader-cache", "thumbnails" };
            if (isDirectory(profiles))
            {
                foreach (string profilePath in Directory.EnumerateDirectories(profiles))
                {
                    string profile = Path.GetFileName(profilePath);
                    foreach (string cache in caches)
                    {
                        string path = Path.Combine(profilePath, cache);
                        string label = SvcUtil.L3(
                            $"Cache de Firefox ({profile}/{cache})",
                            $"Firefox cache ({profile}/{cache})",
                            $"Cache do Firefox ({profile}/{cache})");
                        AddCache(path, label, "Firefox");
                    }
                }
            }
        }
        catch (Exception ex) { reportError?.Invoke("Firefox", ex); }

        // Safari: SOLO fsCachedData (la carpeta contenedora se queda intacta).
        AddCache(Path.Combine(home, "Library", "Caches", "com.apple.Safari", "fsCachedData"),
            SvcUtil.L3("Cache de Safari (fsCachedData)", "Safari cache (fsCachedData)", "Cache do Safari (fsCachedData)"), "Safari");
    }

    private static bool IsUnderAnyRoot(string path, HashSet<string> roots)
    {
        foreach (string root in roots)
        {
            if (path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
                path.StartsWith(root + '/', StringComparison.OrdinalIgnoreCase) ||
                path.StartsWith(root + '\\', StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    /// <summary>
    /// El prune existe para que el barrido general de ~/Library/Caches no toque
    /// los arboles de navegadores/CocoaPods. Si el destino ES una de esas
    /// carpetas (o vive dentro), su propio arbol se limpia completo: prune null.
    /// </summary>
    private static HashSet<string>? PruneSetFor(string targetPath, HashSet<string> prunedRoots) =>
        prunedRoots.Contains(targetPath) || IsUnderAnyRoot(targetPath, prunedRoots) ? null : prunedRoots;

    // ------------------------------------------- borrado en proceso (port V5)

    /// <summary>
    /// Port exacto de CleanupEngine: recorrido manual con pila, sin seguir
    /// enlaces simbolicos, try/catch por archivo y bytes contados ANTES de borrar.
    /// Devuelve (archivos, bytes, saltados). La carpeta raiz y sus hijas directas
    /// se conservan (las apps esperan recrearlas).
    /// </summary>
    private static (int Files, long Bytes, int Skipped) DeleteTreeContents(
        string root, HashSet<string>? pruneRoots, IProgress<string>? progress, CancellationToken ct, string label,
        Action<Exception>? reportError = null)
    {
        int files = 0, skipped = 0;
        long bytes = 0;
        var dirs = new List<string>();
        var stack = new Stack<string>();
        stack.Push(root);
        int processed = 0;

        while (stack.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            string current = stack.Pop();
            if (pruneRoots is not null &&
                !string.Equals(current, root, StringComparison.OrdinalIgnoreCase) &&
                IsUnderAnyRoot(current, pruneRoots))
                continue;

            IEnumerator<FileSystemInfo> entries;
            try
            {
                var directory = new DirectoryInfo(current);
                if (directory.LinkTarget is not null) { skipped++; continue; }
                entries = directory.EnumerateFileSystemInfos().GetEnumerator();
            }
            catch (Exception ex) { reportError?.Invoke(ex); continue; }

            using (entries)
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    if (!entries.MoveNext()) break;
                }
                catch (Exception ex) when (reportError is not null && (ex is IOException or UnauthorizedAccessException))
                {
                    reportError(ex);
                    break;
                }

                var entry = entries.Current;
                string full = entry.FullName;
                if (Protected(full)) { skipped++; continue; }
                if (pruneRoots is not null && IsUnderAnyRoot(full, pruneRoots)) { skipped++; continue; }
                if (!full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal) &&
                    !full.StartsWith(root + '/', StringComparison.Ordinal))
                    continue; // nunca fuera del destino

                try
                {
                    // Enlaces simbolicos: no seguirlos nunca.
                    if (!string.IsNullOrEmpty(entry.LinkTarget)) { skipped++; continue; }
                    if (entry is DirectoryInfo)
                    {
                        dirs.Add(full);
                        stack.Push(full);
                        continue;
                    }
                }
                catch (Exception ex) when (reportError is not null && (ex is IOException or UnauthorizedAccessException))
                {
                    reportError(ex);
                    continue;
                }

                long size = 0;
                try { size = ((FileInfo)entry).Length; }
                catch (Exception ex) { reportError?.Invoke(ex); }
                try { entry.Delete(); files++; bytes += size; }
                catch (Exception ex) { skipped++; reportError?.Invoke(ex); }

                processed++;
                if (processed % 250 == 0)
                    progress?.Report($"{label}: {files} {SvcUtil.Word("archivos", "files", "arquivos")}, {SvcUtil.Bytes(bytes)}...");
            }
        }

        // De lo mas profundo hacia arriba; solo carpetas quedadas vacias.
        foreach (string dir in dirs.OrderByDescending(d => d.Count(c => c == '/' || c == '\\')))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var directory = new DirectoryInfo(dir);
                if (directory.LinkTarget is null && directory.Exists && !directory.EnumerateFileSystemInfos().Any())
                    directory.Delete(recursive: false);
            }
            catch (Exception ex) { reportError?.Invoke(ex); }
        }

        return (files, bytes, skipped);
    }

    private static (int Files, long Bytes, int Skipped) MeasureTree(string root, HashSet<string>? pruneRoots, CancellationToken ct)
    {
        int files = 0;
        long bytes = 0;
        var stack = new Stack<string>();
        stack.Push(root);

        while (stack.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            string current = stack.Pop();
            if (pruneRoots is not null &&
                !string.Equals(current, root, StringComparison.OrdinalIgnoreCase) &&
                IsUnderAnyRoot(current, pruneRoots))
                continue;

            IEnumerable<FileSystemInfo> entries;
            try
            {
                var directory = new DirectoryInfo(current);
                if (directory.LinkTarget is not null) continue;
                entries = directory.EnumerateFileSystemInfos();
            }
            catch { continue; }

            foreach (var entry in entries)
            {
                ct.ThrowIfCancellationRequested();
                string full;
                try { full = entry.FullName; } catch { continue; }
                if (Protected(full)) continue;
                if (pruneRoots is not null && IsUnderAnyRoot(full, pruneRoots)) continue;

                if (entry is DirectoryInfo dir)
                {
                    if (string.IsNullOrEmpty(dir.LinkTarget)) stack.Push(full);
                }
                else
                {
                    try { files++; bytes += ((FileInfo)entry).Length; } catch { }
                }
            }
        }
        return (files, bytes, 0);
    }

    /// <summary>Rutas que la beta NUNCA borra aunque esten dentro de un destino.</summary>
    private static bool Protected(string path)
    {
        try
        {
            string normalized = path.Replace('\\', '/').ToLowerInvariant();
            if (normalized.Contains("/omegasolver", StringComparison.Ordinal)) return true;
            if (normalized.Contains("/omega-", StringComparison.Ordinal)) return true;
            if (normalized.Contains("/.net/", StringComparison.Ordinal)) return true;
            return false;
        }
        catch { return true; }
    }

    // --------------------------------------- elevacion: /Library/Caches y logs

    private static (int Files, long Bytes) MeasureSystemLog(string root)
    {
        int files = 0;
        long bytes = 0;
        var limit = DateTime.UtcNow.AddDays(-7);
        var stack = new Stack<string>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            string current = stack.Pop();
            IEnumerable<FileSystemInfo> entries;
            try { entries = new DirectoryInfo(current).EnumerateFileSystemInfos(); }
            catch { continue; }

            foreach (var entry in entries)
            {
                if (entry is DirectoryInfo dir)
                {
                    if (string.IsNullOrEmpty(dir.LinkTarget)) stack.Push(entry.FullName);
                }
                else if (IsOldLogFile(entry.FullName, entry.LastWriteTimeUtc, limit))
                {
                    try { files++; bytes += ((FileInfo)entry).Length; } catch { }
                }
            }
        }
        return (files, bytes);
    }

    private static bool IsOldLogFile(string path, DateTime lastWriteUtc, DateTime limit) =>
        (path.EndsWith(".log", StringComparison.OrdinalIgnoreCase) ||
         path.EndsWith(".gz", StringComparison.OrdinalIgnoreCase)) && lastWriteUtc < limit;

    private static string BuildElevatedCleanupCommand(CleanMode mode)
    {
        var (root, action) = mode switch
        {
            CleanMode.SystemCache => (SystemCacheRoot, "cache"),
            CleanMode.SystemLog => (SystemLogRoot, "log"),
            _ => throw new ArgumentOutOfRangeException(nameof(mode))
        };
        return $"/usr/bin/env -i LC_ALL=C PATH=/usr/bin:/bin:/usr/sbin:/sbin /bin/zsh -f -c {MacShell.Quote(ElevatedCleanupScript)} omega-cleanup {MacShell.Quote(root)} {MacShell.Quote(action)}";
    }

    private const string ElevatedCleanupScript = """
        zmodload zsh/stat || exit 1
        setopt extendedglob
        root=$1
        action=$2
        integer files=0 bytes=0 skipped=0
        typeset -A busy rootInfo
        now=$(/bin/date +%s) || exit 1

        trusted() {
          local listing
          (( $2 == 0 )) || return 1
          if (( $3 & 8#022 )); then
            # The sticky cache root protects its root-owned children from replacement.
            [[ $action == cache && $1 == "$root" && $1 == /Library/Caches ]] &&
              (( $3 & 8#1000 )) || return 1
          fi
          # -e prints extended ACLs even when @ takes precedence over + in the mode column.
          listing=$(/bin/ls -Pldeq -- "$1") || return 1
          [[ $listing != *$'\n'* && ( ${listing[11]} == ' ' || ${listing[11]} == @ ) ]]
        }

        # Check each ancestor before resolving the next component.
        directory=/
        for component in / ${(s:/:)root}; do
          if [[ $component != / ]]; then
            directory="${directory%/}/$component"
          fi
          zstat -L -H rootInfo -- "$directory" &&
            (( (rootInfo[mode] & 8#170000) == 8#040000 )) &&
            trusted "$directory" "$rootInfo[uid]" "$rootInfo[mode]" || exit 1
        done
        device=$rootInfo[device]

        if [[ $action == cache ]]; then
          openFiles=$(/usr/sbin/lsof -nP -F0tDi 2>/dev/null) || exit 1
          currentType= currentDevice= currentInode=
          # lsof uses NUL between fields and LF between records. Flush the last record too.
          for field in "${(@0)openFiles}" $'\n'; do
            if [[ $field == $'\n'* ]]; then
              if [[ $currentType == REG ]]; then
                [[ $currentDevice == 0x[[:xdigit:]]## && $currentInode == [0-9]## ]] || exit 1
                busy[$((currentDevice & 0xffffffff)):$currentInode]=1
              fi
              currentType= currentDevice= currentInode=
              field=${field#$'\n'}
            fi
            case $field in
              t*) currentType=${field#t} ;;
              D*) currentDevice=${field#D} ;;
              i*) currentInode=${field#i} ;;
            esac
          done
        fi

        clean() {
          local entry lower
          local -A info
          local -a remaining
          for entry in "$1"/*(DN); do
            lower=${(L)entry}
            case $lower in
              */omegasolver*|*/omega-*|*/.net|*/.net/*) continue ;;
            esac
            if ! zstat -L -H info -- "$entry" || [[ $info[device] != $device ]]; then
              (( skipped++ ))
              continue
            fi
            case $(( info[mode] & 8#170000 )) in
              $(( 8#040000 )))
                if trusted "$entry" "$info[uid]" "$info[mode]"; then
                  clean "$entry"
                  if [[ $action == cache ]]; then
                    remaining=( "$entry"/*(DN) )
                    if (( ${#remaining} == 0 )) && ! /bin/rmdir -- "$entry" 2>/dev/null; then
                      (( skipped++ ))
                    fi
                  fi
                else
                  (( skipped++ ))
                fi
                ;;
              $(( 8#100000 )))
                if [[ $action == log ]]; then
                  [[ $lower == *.log || $lower == *.gz ]] || continue
                  (( info[mtime] < now - 7 * 86400 )) || continue
                elif [[ -n ${busy[$((info[device] & 0xffffffff)):$info[inode]]} ]]; then
                  continue
                fi
                if trusted "$entry" "$info[uid]" "$info[mode]" && /bin/rm -- "$entry" 2>/dev/null; then
                  (( files++, bytes += info[size] ))
                else
                  (( skipped++ ))
                fi
                ;;
              *) (( skipped++ )) ;;
            esac
          done
        }

        clean "$root"
        printf 'OMEGA %d %d %d\n' "$files" "$bytes" "$skipped"
        """;

    private static async Task<(int Files, long Bytes, int Skipped)?> ElevatedDeleteAsync(
        CleanMode mode, string label, IProgress<string>? progress, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        progress?.Report(label + ": " + SvcUtil.L3("solicitando permisos de administrador...", "requesting administrator permission...", "solicitando permissão de administrador..."));
        string root = mode == CleanMode.SystemCache ? SystemCacheRoot : SystemLogRoot;
        progress?.Report(label + " (" + root + "): " + SvcUtil.L3(
            "La limpieza puede borrar archivos que no aparecen en la vista previa.",
            "Cleanup may delete files not shown in the preview.",
            "A limpeza pode apagar arquivos que não aparecem na prévia."));
        var r = await MacShell.RunElevatedAsync(BuildElevatedCleanupCommand(mode), null, ct).ConfigureAwait(false);
        var fields = r.Output.Trim().Split(' ');
        if (r.Success && fields is ["OMEGA", var fileCount, var byteCount, var skippedCount] &&
            int.TryParse(fileCount, NumberStyles.None, CultureInfo.InvariantCulture, out int files) &&
            long.TryParse(byteCount, NumberStyles.None, CultureInfo.InvariantCulture, out long bytes) &&
            int.TryParse(skippedCount, NumberStyles.None, CultureInfo.InvariantCulture, out int skipped))
        {
            OmegaLog.Write($"[MacCleanup] {label}: {files} archivos borrados con elevacion, {SvcUtil.Bytes(bytes)} (saltados {skipped})");
            return (files, bytes, skipped);
        }

        OmegaLog.Write($"[MacCleanup] Elevacion sin resultado ({r.ExitCode}): {r.Output.Trim()}");
        return null;
    }
}

/// <summary>Utilidades internas compartidas por los servicios (solo beta macOS).</summary>
internal static class SvcUtil
{
    /// <summary>Texto trilingue directo cuando la clave no existe en MacLoc/Loc.</summary>
    public static string L3(string es, string en, string pt) => Loc.Language switch
    {
        "EN" => en,
        "PT" => pt,
        _ => es
    };

    /// <summary>Espejo de Humanize.Bytes de la V5 (Humanize no vive en Core macOS).</summary>
    public static string Bytes(long bytes)
    {
        if (bytes < 0) bytes = 0;
        string[] units = { "B", "KB", "MB", "GB", "TB" };
        double value = bytes;
        int unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }
        return string.Format(CultureInfo.InvariantCulture, unit == 0 ? "{0:0} {1}" : "{0:0.##} {1}", value, units[unit]);
    }

    public static string Word(string es, string en, string pt) => L3(es, en, pt);
}
