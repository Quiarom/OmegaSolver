using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace OmegaSolver.Core;

// Espejo de Get-DefaultOmegaState / reversible-state.json de la V4.4.4.
public sealed class PowerPlanState
{
    public string? OriginalSchemeGuid { get; set; }
    public string? TargetSchemeGuid { get; set; } = "8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c";
}

public sealed class FastStartupState
{
    public bool? OriginalHibernationEnabled { get; set; }
    public int? OriginalHiberbootEnabled { get; set; }
}

public sealed class QosState
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool BackupUnreadable { get; init; }
    public string RegistryPath { get; set; } = @"HKLM:\SOFTWARE\Policies\Microsoft\Windows\Psched";
    public bool? OriginalValueCaptured { get; set; }
    public bool OriginalValueExists { get; set; }
    public int? OriginalValue { get; set; }

    internal bool HasBackup => !BackupUnreadable && (OriginalValueCaptured switch
    {
        true => OriginalValueExists == OriginalValue.HasValue,
        null => OriginalValueExists && OriginalValue.HasValue,
        false => false
    });
}

public sealed class OmegaState
{
    public int Version { get; set; } = 1;
    public string? SavedAt { get; set; }
    public PowerPlanState PowerPlan { get; set; } = new();
    public FastStartupState FastStartup { get; set; } = new();
    [JsonConverter(typeof(QosStateConverter))]
    public QosState QoS { get; set; } = new();

    public Dictionary<string, string?> Services { get; set; } = new(StringComparer.OrdinalIgnoreCase)
    {
        ["wuauserv"] = null,
        ["FontCache"] = null,
        ["UsoSvc"] = null,
        ["bits"] = null,
        ["appidsvc"] = null,
        ["cryptsvc"] = null
    };

    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNameCaseInsensitive = true
    };
    private static readonly object SaveGate = new();
    internal static QosOperationGate QosGate { get; } = new();

    private sealed class StateDocument
    {
        public int Version { get; init; } = 1;
        public string? SavedAt { get; init; }
        public PowerPlanState? PowerPlan { get; init; }
        public FastStartupState? FastStartup { get; init; }
        [JsonConverter(typeof(QosStateConverter))]
        public QosState QoS { get; init; } = new();
        public Dictionary<string, string?>? Services { get; init; }
    }

    private sealed class QosStateConverter : JsonConverter<QosState>
    {
        public override bool HandleNull => true;

        public override QosState Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            using var value = JsonDocument.ParseValue(ref reader);
            try
            {
                return value.RootElement.Deserialize<QosState>(options) ?? new() { BackupUnreadable = true };
            }
            catch (JsonException)
            {
                return new() { BackupUnreadable = true };
            }
        }

        public override void Write(Utf8JsonWriter writer, QosState value, JsonSerializerOptions options) =>
            JsonSerializer.Serialize(writer, value, options);
    }

    public static string PathFile => AppPaths.ReversibleStatePath;

    public static OmegaState Load() => Cached.Load();

    internal static OmegaState Load(string path) => new CurrentState(path).Load();

    internal static QosState ReadQosForOperation() => Cached.ReadQosForOperation();

    private enum ReadMode { Lenient, RequireReadable, RetryableIo }
    private enum ReadStatus { Loaded, Missing, Unreadable }

    private static OmegaState ReadState(string path, out ReadStatus status, ReadMode mode = ReadMode.Lenient,
        OmegaState? backupFallback = null)
    {
        try
        {
            var loaded = JsonSerializer.Deserialize<StateDocument>(File.ReadAllText(path), Options);
            if (loaded is not null && loaded.Version == 1 && loaded.QoS is not null)
            {
                var services = loaded.Services ?? (backupFallback is null
                    ? new(StringComparer.OrdinalIgnoreCase)
                    : new(backupFallback.Services, backupFallback.Services.Comparer));
                foreach (string name in ServiceNames)
                {
                    services.TryAdd(name, null);
                }
                status = ReadStatus.Loaded;
                return new OmegaState
                {
                    Version = loaded.Version,
                    SavedAt = loaded.SavedAt,
                    PowerPlan = loaded.PowerPlan ?? backupFallback?.PowerPlan ?? new(),
                    FastStartup = loaded.FastStartup ?? backupFallback?.FastStartup ?? new(),
                    QoS = loaded.QoS,
                    Services = services
                };
            }
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            status = ReadStatus.Missing;
            return new OmegaState();
        }
        catch (IOException) when (mode == ReadMode.RetryableIo)
        {
            throw;
        }
        catch (Exception ex)
        {
            if (mode == ReadMode.RequireReadable)
                throw new IOException("No se pudo leer el estado reversible.", ex);
            Log.Write("No se pudo leer reversible-state.json: " + ex.Message);
        }
        if (mode == ReadMode.RequireReadable)
            throw new IOException("El estado reversible no tiene un formato válido.");
        status = ReadStatus.Unreadable;
        return new OmegaState { QoS = new QosState { BackupUnreadable = true } };
    }

    internal void Save(string path)
    {
        lock (SaveGate)
        {
            using var lease = LockState(path, protectedLocation: false);
            var saved = ReadState(path, out var status).QoS;
            if ((status == ReadStatus.Loaded && !saved.BackupUnreadable) || !QoS.HasBackup)
                QoS = saved;
            SaveState(path);
        }
    }

    private static FileStream LockState(string path, bool protectedLocation) =>
        MachineFileLock.WaitFor(protectedLocation
            ? () => MachineFileLock.Open("State")
            : () => File.Open(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None),
            TimeSpan.FromSeconds(5));

    internal void SaveState(string path, Action<string, string>? write = null)
    {
        lock (SaveGate)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            string pending = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            string? previousSavedAt = SavedAt;
            try
            {
                SavedAt = DateTime.Now.ToString("o", CultureInfo.InvariantCulture);
                write ??= (file, contents) => File.WriteAllText(file, contents, new UTF8Encoding(true));
                write(pending, JsonSerializer.Serialize(this, Options));
                File.Move(pending, path, overwrite: true);
            }
            catch
            {
                SavedAt = previousSavedAt;
                try { File.Delete(pending); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Log.Write("[WARN] " + ex.Message);
                }
                throw;
            }
        }
    }

    private static readonly string[] ServiceNames =
        { "wuauserv", "FontCache", "UsoSvc", "bits", "appidsvc", "cryptsvc" };

    private static readonly string[] DefaultRunning =
        { "wuauserv", "bits", "cryptsvc", "appidsvc" };

    private static readonly CurrentState Cached = new(PathFile, protectedLocation: true);

    public static OmegaState Current
    {
        get => Cached.Value;
        set => Cached.Value = value;
    }

    internal static OmegaState ReadForRevert() => Cached.ReadForRevert();

    internal sealed class CurrentState(string path, bool protectedLocation = false)
    {
        private OmegaState? _value;

        internal OmegaState Load()
        {
            try { return ReadLatest(ReadMode.Lenient); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Write("No se pudo leer reversible-state.json: " + ex.Message);
                return new OmegaState { QoS = new QosState { BackupUnreadable = true } };
            }
        }

        internal OmegaState ReadForRevert() => ReadLatest(ReadMode.RequireReadable, useCacheWhenMissing: true);

        internal QosState ReadQosForOperation() => ReadLatest(ReadMode.RetryableIo).QoS;

        private OmegaState ReadLatest(ReadMode mode, bool useCacheWhenMissing = false)
        {
            lock (SaveGate)
            {
                using var lease = LockState(path, protectedLocation);
                var latest = ReadState(path, out var status, mode, backupFallback: _value);
                if (status == ReadStatus.Loaded)
                {
                    var cached = _value ??= new();
                    cached.RefreshNonQosBackups(latest);
                    if (!latest.QoS.BackupUnreadable || !cached.QoS.HasBackup)
                        cached.QoS = latest.QoS;
                }
                return status == ReadStatus.Missing && useCacheWhenMissing ? _value ?? latest : latest;
            }
        }

        internal OmegaState Value
        {
            get
            {
                lock (SaveGate)
                {
                    if (_value is null)
                        _value = ReadLatest(ReadMode.RequireReadable, useCacheWhenMissing: true);
                    return _value;
                }
            }
            set
            {
                lock (SaveGate)
                    _value = value;
            }
        }
    }

    public void SaveBeforeDeepClean() => SaveBeforeDeepClean(SystemTools.HibernationEnabled,
        SystemTools.HiberbootEnabled, SystemTools.ServiceStatus, PathFile, protectedLocation: true);

    internal void SaveBeforeDeepClean(Func<bool> hibernationEnabled, Func<int?> hiberbootEnabled,
        Func<string, string?> serviceStatus, string path, bool protectedLocation = false,
        Action<string, string>? write = null)
    {
        var baseline = ReadCaptureBaseline(path, protectedLocation);
        bool hibernation = baseline.FastStartup.OriginalHibernationEnabled ?? hibernationEnabled();
        int? hiberboot = baseline.FastStartup.OriginalHiberbootEnabled ?? hiberbootEnabled();
        var services = new Dictionary<string, string?>(baseline.Services, baseline.Services.Comparer);
        foreach (string name in ServiceNames)
        {
            if (services.TryGetValue(name, out var existing) && existing is not null) continue;
            services[name] = serviceStatus(name);
        }

        SaveCapturedState(path, protectedLocation, latest =>
        {
            latest.FastStartup = new FastStartupState
            {
                OriginalHibernationEnabled = latest.FastStartup.OriginalHibernationEnabled ?? hibernation,
                OriginalHiberbootEnabled = latest.FastStartup.OriginalHiberbootEnabled ?? hiberboot
            };
            var mergedServices = new Dictionary<string, string?>(latest.Services, latest.Services.Comparer);
            foreach (string name in ServiceNames)
            {
                if (mergedServices.TryGetValue(name, out var existing) && existing is not null) continue;
                mergedServices[name] = services[name];
            }

            latest.Services = mergedServices;
        }, write);
        Log.Write(Loc.Get("Log_ReversibleSaved"));
    }

    public void SaveBeforePowerPlanChange() =>
        SaveBeforePowerPlanChange(SystemTools.ActivePowerScheme, PathFile, protectedLocation: true);

    internal void SaveBeforePowerPlanChange(Func<string?> activePowerScheme, string path, bool protectedLocation = false)
    {
        var baseline = ReadCaptureBaseline(path, protectedLocation);
        string? observed = baseline.PowerPlan.OriginalSchemeGuid;
        bool queried = string.IsNullOrWhiteSpace(observed);
        if (queried) observed = activePowerScheme();

        bool captured = false;
        SaveCapturedState(path, protectedLocation, latest =>
        {
            string? original = latest.PowerPlan.OriginalSchemeGuid;
            if (string.IsNullOrWhiteSpace(original))
            {
                original = observed;
                captured = queried && original is not null;
            }
            latest.PowerPlan = new PowerPlanState { OriginalSchemeGuid = original };
        });
        if (captured)
            Log.Write(Loc.Get("Log_OriginalPlan"));
    }

    private OmegaState ReadCaptureBaseline(string path, bool protectedLocation)
    {
        lock (SaveGate)
        {
            using var lease = LockState(path, protectedLocation);
            var latest = ReadState(path, out var status, ReadMode.RequireReadable, backupFallback: this);
            if (status == ReadStatus.Missing)
                return (OmegaState)MemberwiseClone();

            RefreshNonQosBackups(latest);
            if (!latest.QoS.BackupUnreadable || !QoS.HasBackup)
                QoS = latest.QoS;
            return latest;
        }
    }

    private void SaveCapturedState(string path, bool protectedLocation, Action<OmegaState> capture,
        Action<string, string>? write = null) =>
        SaveBackup(path, protectedLocation, (latest, status) =>
        {
            if ((status == ReadStatus.Missing || latest.QoS.BackupUnreadable) && QoS.HasBackup)
                latest.QoS = QoS;
            capture(latest);
        }, write);

    internal void SaveQosState(QosState snapshot) => SaveQosState(snapshot, PathFile, protectedLocation: true);

    internal void SaveQosState(QosState snapshot, string path, Action<string, string>? write = null) =>
        SaveQosState(snapshot, path, protectedLocation: false, write);

    private void SaveQosState(QosState snapshot, string path, bool protectedLocation, Action<string, string>? write = null) =>
        SaveBackup(path, protectedLocation, (latest, _) =>
        {
            if (latest.QoS.BackupUnreadable)
                throw new IOException("No se pudo leer el respaldo de QoS.");
            latest.QoS = snapshot;
        }, write);

    private void SaveBackup(string path, bool protectedLocation, Action<OmegaState, ReadStatus> update,
        Action<string, string>? write)
    {
        lock (SaveGate)
        {
            using var lease = LockState(path, protectedLocation);
            var latest = ReadState(path, out var status, ReadMode.RequireReadable, backupFallback: this);
            if (status == ReadStatus.Missing)
                latest.RefreshNonQosBackups(this);

            update(latest, status);
            latest.SaveState(path, write);
            RefreshNonQosBackups(latest);
            QoS = latest.QoS;
        }
    }

    private void RefreshNonQosBackups(OmegaState latest)
    {
        PowerPlan = latest.PowerPlan;
        FastStartup = latest.FastStartup;
        Services = latest.Services;
        SavedAt = latest.SavedAt;
    }

    public static void RestoreServices() => RestoreServices(() => Current.Services);

    internal RevertSnapshot SnapshotForRevert()
    {
        lock (SaveGate)
            return new(PowerPlan.OriginalSchemeGuid, FastStartup.OriginalHibernationEnabled,
                new Dictionary<string, string?>(Services, Services.Comparer));
    }

    internal sealed record RevertSnapshot(string? OriginalSchemeGuid, bool? OriginalHibernationEnabled,
        IReadOnlyDictionary<string, string?> Services)
    {
        internal void RestoreSavedServices() => RestoreServices(() => Services);
    }

    private static void RestoreServices(Func<IReadOnlyDictionary<string, string?>> readServices)
    {
        foreach (string name in ServiceNames)
        {
            string? original = null;
            try { readServices().TryGetValue(name, out original); } catch { original = null; }

            if (string.IsNullOrWhiteSpace(original))
            {
                if (DefaultRunning.Contains(name)) original = "Running";
                else continue;
            }

            string? status = SystemTools.ServiceStatus(name);
            if (status is null) continue;

            if (original == "Running" && status != "Running") SystemTools.StartService(name);
            else if (original == "Stopped" && status != "Stopped") SystemTools.StopService(name);
        }

        foreach (string name in DefaultRunning)
        {
            string? status = SystemTools.ServiceStatus(name);
            if (status is not null && status != "Running") SystemTools.StartService(name);
        }
    }
}
