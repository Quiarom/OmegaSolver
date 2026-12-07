using System.Text.Json;
using Microsoft.Win32;
using OmegaSolver.Core;
using OmegaSolver.Modules.Toolbox;
using Xunit;

namespace OmegaSolver.Tests;

public class QosTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void QosRecoversAfterTransientColdCacheRead(bool restoring)
    {
        using var fixture = new StateFixture();
        var original = new OmegaState();
        original.PowerPlan.OriginalSchemeGuid = "simulated-original-plan";
        if (restoring)
            original.QoS = new QosState { OriginalValueCaptured = true, OriginalValueExists = true, OriginalValue = 20 };
        original.SaveState(fixture.Path);
        var current = new OmegaState.CurrentState(fixture.Path);
        using var file = File.Open(fixture.Path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var registry = new SimulatedRegistry { Value = restoring ? 0 : 20 };
        var gate = new QosOperationGate(fixture.Path + ".qos.lock");

        var result = RepairOps.RunQos(restoring, gate, () =>
        {
            try { return current.Value; }
            finally { file.Dispose(); }
        }, () => OmegaState.Load(fixture.Path).QoS,
            state => new QosOperation(registry, snapshot => state.SaveQosState(snapshot, fixture.Path), _ => { }));

        Assert.Equal(QosStatus.Done, result.Status);
        Assert.Equal(restoring ? 20 : 0, registry.Value);
        Assert.Equal(1, registry.Writes);
        var saved = OmegaState.Load(fixture.Path);
        Assert.Equal("simulated-original-plan", saved.PowerPlan.OriginalSchemeGuid);
        Assert.Equal(!restoring, saved.QoS.OriginalValueCaptured);
        Assert.Equal(restoring ? (int?)null : 20, saved.QoS.OriginalValue);
    }

    [Fact]
    public void QosRetriesTransientDiskReadWithWarmCache()
    {
        using var fixture = new StateFixture();
        var original = new OmegaState
        {
            QoS = new QosState { OriginalValueCaptured = true, OriginalValueExists = true, OriginalValue = 20 }
        };
        original.SaveState(fixture.Path);
        var current = new OmegaState.CurrentState(fixture.Path);
        var cached = current.Value;
        using var file = File.Open(fixture.Path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var registry = new SimulatedRegistry { Value = 0 };
        var gate = new QosOperationGate(fixture.Path + ".qos.lock");
        int reads = 0;

        var result = RepairOps.RunQos(true, gate, () => cached, () =>
        {
            reads++;
            try { return current.ReadQosForOperation(); }
            finally { file.Dispose(); }
        }, state => new QosOperation(registry, snapshot => state.SaveQosState(snapshot, fixture.Path), _ => { }));

        Assert.Equal(new QosResult(QosStatus.Done, "Revert_QoSRestored"), result);
        Assert.Equal(2, reads);
        Assert.Equal(20, registry.Value);
        Assert.Equal(1, registry.Writes);
        Assert.False(OmegaState.Load(fixture.Path).QoS.OriginalValueCaptured);
    }

    [Fact]
    public void PowerPlanRetryRecapturesAfterFailedBackupSave()
    {
        using var fixture = new StateFixture();
        var state = new OmegaState.CurrentState(fixture.Path).Value;
        string activePlan = "cancelled-attempt";
        using (File.Open(fixture.Path + ".lock", FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Assert.Throws<IOException>(() => state.SaveBeforePowerPlanChange(() => activePlan, fixture.Path));

        activePlan = "active-at-retry";
        state.SaveBeforePowerPlanChange(() => activePlan, fixture.Path);

        Assert.Equal("active-at-retry", OmegaState.Load(fixture.Path).PowerPlan.OriginalSchemeGuid);
    }

    [Fact]
    public void DeepCleanRetryRecapturesAfterFailedBackupSaveWithoutReplacingPriorBackup()
    {
        using var fixture = new StateFixture();
        var state = new OmegaState();
        state.Services["bits"] = "Stopped";
        Assert.Throws<IOException>(() => state.SaveBeforeDeepClean(() => true, () => 1, _ => "Running",
            fixture.Path, write: (_, _) => throw new IOException("Simulated save failure.")));

        state.SaveBeforeDeepClean(() => false, () => 0, _ => "Paused", fixture.Path);

        var persisted = OmegaState.Load(fixture.Path);
        Assert.False(persisted.FastStartup.OriginalHibernationEnabled);
        Assert.Equal(0, persisted.FastStartup.OriginalHiberbootEnabled);
        Assert.Equal("Paused", persisted.Services["wuauserv"]);
        Assert.Equal("Stopped", persisted.Services["bits"]);
    }

    [Fact]
    public void RevertUsesOneBackupSnapshotEvenIfCacheChangesDuringPowerRestore()
    {
        using var fixture = new StateFixture();
        var cached = new OmegaState();
        cached.PowerPlan.OriginalSchemeGuid = "older-plan";
        cached.FastStartup.OriginalHibernationEnabled = true;
        cached.Services["bits"] = "Stopped";

        var newer = new OmegaState();
        newer.PowerPlan.OriginalSchemeGuid = "newer-plan";
        newer.FastStartup.OriginalHibernationEnabled = false;
        newer.Services["bits"] = "Running";
        newer.Save(fixture.Path);
        var commands = new List<string>();
        string? serviceBackup = null;

        var result = RepairOps.RevertChanges(() => cached, () => new(QosStatus.Done), args =>
        {
            commands.Add(string.Join(" ", args));
            if (args[0] == "-setactive")
                cached.SaveQosState(new QosState { OriginalValueCaptured = false }, fixture.Path);
        }, state => serviceBackup = state.Services["bits"]);

        Assert.Equal(QosStatus.Done, result.Status);
        Assert.Equal("newer-plan", cached.PowerPlan.OriginalSchemeGuid);
        Assert.Equal(new[] { "-setactive older-plan", "-h on" }, commands);
        Assert.Equal("Stopped", serviceBackup);
    }

    [Fact]
    public void RevertRetriesUnrelatedBackupsAfterFirstStateLockTimeout()
    {
        using var fixture = new StateFixture();
        var original = new OmegaState();
        original.PowerPlan.OriginalSchemeGuid = "simulated-original-plan";
        original.FastStartup.OriginalHibernationEnabled = true;
        original.Services["bits"] = "Stopped";
        original.Save(fixture.Path);
        var current = new OmegaState.CurrentState(fixture.Path);
        using var lease = File.Open(fixture.Path + ".lock", FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var powerCommands = new List<string>();
        string? serviceBackup = null;
        var partial = new QosResult(QosStatus.Partial, "Qos_Busy");

        var result = RepairOps.RevertChanges(() =>
        {
            try { return current.ReadForRevert(); }
            finally { lease.Dispose(); }
        }, () => partial, args => powerCommands.Add(string.Join(" ", args)),
            state => serviceBackup = state.Services["bits"]);

        Assert.Equal(new[] { "-setactive simulated-original-plan", "-h on" }, powerCommands);
        Assert.Equal("Stopped", serviceBackup);
        Assert.Equal(partial, result);
    }

    [Fact]
    public void RevertRecoversBackupsAfterTransientStateFileReadFailure()
    {
        using var fixture = new StateFixture();
        var original = new OmegaState();
        original.PowerPlan.OriginalSchemeGuid = "simulated-original-plan";
        original.FastStartup.OriginalHibernationEnabled = true;
        original.Services["bits"] = "Stopped";
        original.Save(fixture.Path);
        var current = new OmegaState.CurrentState(fixture.Path);
        using var file = File.Open(fixture.Path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var powerCommands = new List<string>();
        string? serviceBackup = null;
        var partial = new QosResult(QosStatus.Partial, "Qos_Unexpected");
        var done = new QosResult(QosStatus.Done, "Revert_QoSRestored");
        int reads = 0;

        var result = RepairOps.RevertChanges(() => ++reads == 1
            ? throw new IOException("Simulated initial state lock timeout.")
            : current.Value, () =>
        {
            Exception? failure = Record.Exception(() => { _ = current.Value; });
            file.Dispose();
            return failure is IOException ? partial : done;
        }, args => powerCommands.Add(string.Join(" ", args)),
            state => serviceBackup = state.Services["bits"]);

        Assert.Equal(new[] { "-setactive simulated-original-plan", "-h on" }, powerCommands);
        Assert.Equal("Stopped", serviceBackup);
        Assert.Equal(partial, result);
    }

    [Fact]
    public void FailedBackupStopsTheCallerBeforeChangingSystemSettings()
    {
        using var fixture = new StateFixture();
        var state = new OmegaState();
        state.Services["bits"] = "Running";
        state.Save(fixture.Path);
        string original = File.ReadAllText(fixture.Path);
        state.PowerPlan.OriginalSchemeGuid = "simulated-original-plan";
        bool changedSettings = false;

        Exception? failure;
        using (File.Open(fixture.Path + ".lock", FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            failure = Record.Exception(() =>
            {
                state.Save(fixture.Path);
                changedSettings = true;
            });
        }

        Assert.False(changedSettings);
        Assert.IsType<IOException>(failure);
        Assert.Equal(original, File.ReadAllText(fixture.Path));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RevertUsesCachedBackupsOnlyWhenStateFileIsMissing(bool missing)
    {
        using var fixture = new StateFixture();
        var original = new OmegaState();
        original.PowerPlan.OriginalSchemeGuid = "cached-plan";
        original.FastStartup.OriginalHibernationEnabled = true;
        original.Services["bits"] = "Stopped";
        original.Save(fixture.Path);
        var cache = new OmegaState.CurrentState(fixture.Path);
        Assert.Equal("cached-plan", cache.Value.PowerPlan.OriginalSchemeGuid);

        if (missing)
            File.Delete(fixture.Path);
        else
        {
            var newer = new OmegaState();
            newer.PowerPlan.OriginalSchemeGuid = "disk-plan";
            newer.FastStartup.OriginalHibernationEnabled = false;
            newer.Services["bits"] = "Running";
            newer.Save(fixture.Path);
        }

        var commands = new List<string>();
        string? serviceBackup = null;
        var result = RepairOps.RevertChanges(cache.ReadForRevert, () => new(QosStatus.Done),
            args => commands.Add(string.Join(" ", args)), state => serviceBackup = state.Services["bits"]);

        Assert.Equal(QosStatus.Done, result.Status);
        Assert.Equal(missing ? new[] { "-setactive cached-plan", "-h on" } : ["-setactive disk-plan"], commands);
        Assert.Equal(missing ? "Stopped" : "Running", serviceBackup);
    }

    [Fact]
    public void RevertUsesCachedPowerBackupsAndFreshServicesWhenDiskPowerSectionsAreNull()
    {
        using var fixture = new StateFixture();
        var original = new OmegaState();
        original.PowerPlan.OriginalSchemeGuid = "cached-plan";
        original.FastStartup.OriginalHibernationEnabled = true;
        original.Services["bits"] = "Stopped";
        original.Save(fixture.Path);
        var cache = new OmegaState.CurrentState(fixture.Path);
        Assert.Equal("cached-plan", cache.Value.PowerPlan.OriginalSchemeGuid);

        File.WriteAllText(fixture.Path, """
            {"Version":1,"PowerPlan":null,"FastStartup":null,"Services":{"bits":"Running"},"QoS":{}}
            """);
        var commands = new List<string>();
        var busy = new QosResult(QosStatus.Partial, "Qos_Busy");
        string? serviceBackup = null;
        var result = RepairOps.RevertChanges(cache.ReadForRevert, () => busy,
            args => commands.Add(string.Join(" ", args)), state => serviceBackup = state.Services["bits"]);

        Assert.Equal(busy, result);
        Assert.Equal(new[] { "-setactive cached-plan", "-h on" }, commands);
        Assert.Equal("Running", serviceBackup);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void LockedReadWithoutQosWriteRefreshesBackupsForMissingFileRebuild(bool readForRevert)
    {
        using var fixture = new StateFixture();
        var old = new OmegaState { QoS = new QosState { OriginalValueCaptured = false } };
        old.PowerPlan.OriginalSchemeGuid = "old-plan";
        old.FastStartup.OriginalHibernationEnabled = false;
        old.Services["FontCache"] = "Stopped";
        old.SaveState(fixture.Path);
        var cache = new OmegaState.CurrentState(fixture.Path);
        var cached = cache.Value;
        var registry = new SimulatedRegistry { Value = 20 };
        var qos = new QosOperation(registry, next => cached.SaveQosState(next, fixture.Path), _ => { });

        var newer = OmegaState.Load(fixture.Path);
        newer.PowerPlan.OriginalSchemeGuid = "new-plan";
        newer.FastStartup.OriginalHibernationEnabled = true;
        newer.Services["FontCache"] = "Running";
        newer.SaveState(fixture.Path);

        if (readForRevert)
        {
            var commands = new List<string>();
            string? serviceBackup = null;
            var result = RepairOps.RevertChanges(cache.ReadForRevert, () => qos.Restore(OmegaState.Load(fixture.Path).QoS),
                args => commands.Add(string.Join(" ", args)), state => serviceBackup = state.Services["FontCache"]);
            Assert.Equal(new QosResult(QosStatus.Done), result);
            Assert.Equal(new[] { "-setactive new-plan", "-h on" }, commands);
            Assert.Equal("Running", serviceBackup);
        }
        else
        {
            Assert.Equal(new QosResult(QosStatus.Done), qos.Restore(cache.ReadQosForOperation()));
        }

        Assert.Equal(0, registry.Writes);

        File.Delete(fixture.Path);
        Assert.Equal(QosStatus.Done, qos.Apply(cache.ReadQosForOperation()).Status);
        var rebuilt = OmegaState.Load(fixture.Path);
        Assert.Equal("new-plan", rebuilt.PowerPlan.OriginalSchemeGuid);
        Assert.True(rebuilt.FastStartup.OriginalHibernationEnabled);
        Assert.Equal("Running", rebuilt.Services["FontCache"]);
    }

    [Theory]
    [InlineData("{\"Version\":1,\"QoS\":{}}", true)]
    [InlineData("{\"Version\":1,\"QoS\":{},\"PowerPlan\":{},\"FastStartup\":{},\"Services\":{}}", false)]
    public void RevertDistinguishesOmittedSectionsFromExplicitEmptySections(string json, bool useCached)
    {
        using var fixture = new StateFixture();
        var original = new OmegaState();
        original.PowerPlan.OriginalSchemeGuid = "cached-plan";
        original.FastStartup.OriginalHibernationEnabled = true;
        original.Services["bits"] = "Stopped";
        original.SaveState(fixture.Path);
        var cache = new OmegaState.CurrentState(fixture.Path);
        Assert.Equal("cached-plan", cache.Value.PowerPlan.OriginalSchemeGuid);
        File.WriteAllText(fixture.Path, json);

        var commands = new List<string>();
        string? bitsBackup = null;
        var result = RepairOps.RevertChanges(cache.ReadForRevert, () => new(QosStatus.Done),
            args => commands.Add(string.Join(" ", args)), state => bitsBackup = state.Services["bits"]);

        Assert.Equal(QosStatus.Done, result.Status);
        Assert.Equal(useCached ? new[] { "-setactive cached-plan", "-h on" } : [], commands);
        Assert.Equal(useCached ? "Stopped" : null, bitsBackup);
    }

    [Fact]
    public void MissingFileRebuildPreservesBackupsAfterReadingOmittedSections()
    {
        using var fixture = new StateFixture();
        var original = new OmegaState();
        original.PowerPlan.OriginalSchemeGuid = "cached-plan";
        original.FastStartup.OriginalHibernationEnabled = true;
        original.FastStartup.OriginalHiberbootEnabled = 1;
        original.Services["bits"] = "Stopped";
        original.SaveState(fixture.Path);
        var cache = new OmegaState.CurrentState(fixture.Path);
        var cached = cache.Value;
        File.WriteAllText(fixture.Path, """{"Version":1,"QoS":{}}""");

        _ = cache.ReadQosForOperation();
        File.Delete(fixture.Path);
        cached.SaveQosState(new QosState { OriginalValueCaptured = true, OriginalValueExists = true, OriginalValue = 20 },
            fixture.Path);

        var rebuilt = OmegaState.Load(fixture.Path);
        Assert.Equal("cached-plan", rebuilt.PowerPlan.OriginalSchemeGuid);
        Assert.True(rebuilt.FastStartup.OriginalHibernationEnabled);
        Assert.Equal(1, rebuilt.FastStartup.OriginalHiberbootEnabled);
        Assert.Equal("Stopped", rebuilt.Services["bits"]);
        Assert.Equal(20, rebuilt.QoS.OriginalValue);
    }

    [Fact]
    public void FirstReadCanRetryAfterLockTimeoutWithoutLosingBackups()
    {
        using var fixture = new StateFixture();
        var original = new OmegaState();
        original.PowerPlan.OriginalSchemeGuid = "original-power-plan";
        original.Services["bits"] = "Running";
        original.Save(fixture.Path);
        var cache = new OmegaState.CurrentState(fixture.Path);

        Exception? blocked;
        using (File.Open(fixture.Path + ".lock", FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            blocked = Record.Exception(() => { _ = cache.Value; });

        var current = cache.Value;
        current.Services["wuauserv"] = "Stopped";
        current.Save(fixture.Path);

        var persisted = OmegaState.Load(fixture.Path);
        Assert.Equal("original-power-plan", persisted.PowerPlan.OriginalSchemeGuid);
        Assert.Equal("Running", persisted.Services["bits"]);
        Assert.Equal("Stopped", persisted.Services["wuauserv"]);
        Assert.IsType<IOException>(blocked);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void GeneralSaveKeepsBackupOnlyWhenDiskStateIsMissing(bool missing)
    {
        using var fixture = new StateFixture();
        var original = new OmegaState();
        original.SaveQosState(new QosState
        {
            OriginalValueCaptured = true, OriginalValueExists = true, OriginalValue = 20
        }, fixture.Path);
        var state = OmegaState.Load(fixture.Path);
        if (missing)
            File.Delete(fixture.Path);
        else
            original.SaveQosState(new QosState { OriginalValueCaptured = false }, fixture.Path);

        state.PowerPlan.OriginalSchemeGuid = "power-backup";
        state.Save(fixture.Path);

        var persisted = OmegaState.Load(fixture.Path);
        Assert.Equal("power-backup", persisted.PowerPlan.OriginalSchemeGuid);
        Assert.Equal(missing, persisted.QoS.HasBackup);
        Assert.Equal(missing ? 20 : (int?)null, persisted.QoS.OriginalValue);
    }

    [Fact]
    public void UnreadableDiskStateDoesNotEraseLoadedLegacyDword()
    {
        using var fixture = new StateFixture();
        File.WriteAllText(fixture.Path, """{"Version":1,"QoS":{"OriginalValueExists":true,"OriginalValue":20}}""");
        var state = OmegaState.Load(fixture.Path);
        File.WriteAllText(fixture.Path, "{");

        state.Save(fixture.Path);

        var registry = new SimulatedRegistry { Value = 0 };
        var operation = new QosOperation(registry, next => state.SaveQosState(next, fixture.Path), _ => { });
        Assert.Equal(QosStatus.Done, operation.Restore(OmegaState.Load(fixture.Path).QoS).Status);
        Assert.Equal(20, registry.Value);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("{\"Version\":1}")]
    public void MissingRecoveryStateWarnsWithoutChangingLiveZero(string? json)
    {
        using var fixture = new StateFixture();
        if (json is not null) File.WriteAllText(fixture.Path, json);
        var registry = new SimulatedRegistry { Value = 0 };
        var operation = new QosOperation(registry, _ => throw new InvalidOperationException(), _ => { });

        Assert.Equal(new QosResult(QosStatus.Partial, "Qos_NoBackup"),
            operation.Restore(OmegaState.Load(fixture.Path).QoS));
        Assert.Equal(0, registry.Writes);
    }

    [Fact]
    public void ApplyDoesNotOverwriteAmbiguousLegacyRollbackForLiveZero()
    {
        using var fixture = new StateFixture();
        const string legacy = """{"Version":1,"QoS":{"OriginalValueExists":false,"OriginalValue":null}}""";
        File.WriteAllText(fixture.Path, legacy);
        var state = OmegaState.Load(fixture.Path);
        var registry = new SimulatedRegistry { Value = 0 };
        var operation = new QosOperation(registry, next => state.SaveQosState(next, fixture.Path), _ => { });

        Assert.Equal(new QosResult(QosStatus.Partial, "Qos_NoBackup"), operation.Apply(state.QoS));
        Assert.Equal(legacy, File.ReadAllText(fixture.Path));
        Assert.Equal(new QosResult(QosStatus.Partial, "Qos_NoBackup"),
            operation.Restore(OmegaState.Load(fixture.Path).QoS));
        Assert.Equal(0, registry.Writes);
    }

    [Fact]
    public void ApplyWithPreexistingZeroAndNoPendingRollbackKeepsItForOlderRelease()
    {
        var registry = new SimulatedRegistry { Value = 0 };
        var saved = new QosState { OriginalValueCaptured = false };
        int saves = 0;
        var operation = new QosOperation(registry, next => { saved = next; saves++; }, _ => { });

        Assert.Equal(QosStatus.Done, operation.Apply(saved).Status);
        Assert.False(saved.OriginalValueCaptured);
        Assert.True(saved.OriginalValueExists);
        Assert.Equal(0, saved.OriginalValue);
        Assert.Equal(QosStatus.Done, operation.Apply(saved).Status);
        Assert.Equal(QosStatus.Done, operation.Restore(saved).Status);
        Assert.Equal(1, saves);
        Assert.Equal(0, registry.Writes);
    }

    [Fact]
    public void UnreadablePreviousValueDoesNotSaveOrWrite()
    {
        var registry = new SimulatedRegistry { ReadError = new UnauthorizedAccessException() };
        int saves = 0;

        var result = new QosOperation(registry, _ => saves++, _ => { }).Apply(new QosState());

        Assert.Equal(new QosResult(QosStatus.Failed, "Qos_Unreadable"), result);
        Assert.Equal(0, saves);
        Assert.Equal(0, registry.Writes);
    }

    [Fact]
    public void FailedCaptureDoesNotWriteRegistry()
    {
        var registry = new SimulatedRegistry { Value = 20 };
        var qos = new QosOperation(registry, _ => throw new IOException(), _ => { });

        Assert.Equal(new QosResult(QosStatus.Failed, "Qos_SaveFailed"), qos.Apply(new QosState()));
        Assert.Equal(0, registry.Writes);
    }

    [Fact]
    public void RestoreFailureIsPartialAndLeavesBackupForRetry()
    {
        var registry = new SimulatedRegistry { Value = 0, WriteError = new UnauthorizedAccessException() };
        var saved = new QosState { OriginalValueCaptured = true, OriginalValueExists = true, OriginalValue = 20 };
        var qos = new QosOperation(registry, next => saved = next, _ => { });

        Assert.Equal(new QosResult(QosStatus.Partial, "Qos_RestoreFailed"), qos.Restore(saved));
        Assert.Equal(20, saved.OriginalValue);
        Assert.Equal(0, registry.Value);

        registry.WriteError = null;
        Assert.Equal(QosStatus.Done, qos.Restore(saved).Status);
        Assert.Equal(20, registry.Value);
        Assert.False(saved.OriginalValueCaptured);
    }

    [Fact]
    public void ApplyAndRestoreOriginalAbsenceSucceed()
    {
        var registry = new SimulatedRegistry();
        var saved = new QosState();
        var qos = new QosOperation(registry, next =>
        {
            if (next.OriginalValueCaptured == true) Assert.Null(registry.Value);
            saved = next;
        }, _ => { });

        Assert.Equal(QosStatus.Done, qos.Apply(saved).Status);
        Assert.True(saved.OriginalValueCaptured);
        Assert.False(saved.OriginalValueExists);
        Assert.Equal(0, registry.Value);

        Assert.Equal(QosStatus.Done, qos.Restore(saved).Status);
        Assert.Null(registry.Value);
        Assert.False(saved.OriginalValueCaptured);
    }

    [Fact]
    public void AmbiguousLegacyRecordDoesNotDeleteExistingValue()
    {
        var registry = new SimulatedRegistry { Value = 0 };
        var qos = new QosOperation(registry, _ => throw new InvalidOperationException(), _ => { });

        Assert.Equal(new QosResult(QosStatus.Partial, "Qos_NoBackup"), qos.Restore(new QosState()));
        Assert.Equal(0, registry.Writes);
    }

    [Fact]
    public void RestoredValueWithFailedStateSaveIsPartialAndCanRetry()
    {
        var registry = new SimulatedRegistry { Value = 0 };
        var saved = new QosState { OriginalValueExists = true, OriginalValue = 20 };
        var qos = new QosOperation(registry, _ => throw new IOException(), _ => { });

        Assert.Equal(new QosResult(QosStatus.Partial, "Qos_ClearFailed"), qos.Restore(saved));
        Assert.Equal(20, registry.Value);
        Assert.Equal(20, saved.OriginalValue);
    }

    [Fact]
    public void MalformedStateDoesNotReportSuccessfulRevertOrAllowApply()
    {
        var directory = Directory.CreateTempSubdirectory("omegasolver-qos-");
        try
        {
            string path = Path.Combine(directory.FullName, "reversible-state.json");
            File.WriteAllText(path, "{");
            var saved = OmegaState.Load(path).QoS;
            var registry = new SimulatedRegistry { Value = 0 };
            int saves = 0;
            var operation = new QosOperation(registry, _ => saves++, _ => { });

            Assert.Equal(QosStatus.Partial, operation.Restore(saved).Status);
            registry.Value = 20;
            Assert.Equal(QosStatus.Failed, operation.Apply(saved).Status);
            Assert.Equal(0, registry.Writes);
            Assert.Equal(0, saves);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task PendingApplyRejectsOverlappingRestoreWithoutClearingItsBackup()
    {
        using var fixture = new StateFixture();
        var gate = new QosOperationGate(fixture.Path + ".qos.lock");
        using var backupSaved = new ManualResetEventSlim();
        using var finishApply = new ManualResetEventSlim();
        var registry = new SimulatedRegistry { Value = 20 };
        var saved = new QosState();
        var apply = new QosOperation(registry, value =>
        {
            saved = value;
            backupSaved.Set();
            Assert.True(finishApply.Wait(TimeSpan.FromSeconds(10)));
        }, _ => { });
        var revert = new QosOperation(registry, value => saved = value, _ => { });
        var worker = Task.Run(() => gate.Run(false, () => apply.Apply(saved)));
        try
        {
            Assert.True(backupSaved.Wait(TimeSpan.FromSeconds(10)));
            Assert.Equal(new QosResult(QosStatus.Partial, "Qos_Busy"),
                gate.Run(true, () => revert.Restore(saved)));
        }
        finally
        {
            finishApply.Set();
            await worker;
        }

        Assert.Equal(0, registry.Value);
        Assert.Equal(QosStatus.Done, gate.Run(true, () => revert.Restore(saved)).Status);
        Assert.Equal(20, registry.Value);
    }

    [Fact]
    public void QosGateCannotBeReservedByAnExternalNamedMutex()
    {
        using var fixture = new StateFixture();
        VerifyNamedMutexDoesNotReserveQosGate(new QosOperationGate(fixture.Path + ".qos.lock"));
    }

    internal static void VerifyNamedMutexDoesNotReserveQosGate(QosOperationGate gate)
    {
        using var mutex = new Mutex(true, @"Global\OmegaSolverV5_QosOperation", out bool created);
        try
        {
            Assert.True(created);
            QosResult result = default;
            var worker = new Thread(() => result = gate.Run(false, () => new(QosStatus.Done)));
            worker.Start();
            Assert.True(worker.Join(TimeSpan.FromSeconds(10)));
            Assert.Equal(QosStatus.Done, result.Status);
        }
        finally { if (created) mutex.ReleaseMutex(); }
    }

    [Fact]
    public void UnreadableQosDoesNotPreventSavingUnrelatedBackups()
    {
        using var fixture = new StateFixture();
        File.WriteAllText(fixture.Path, "{");
        var state = OmegaState.Load(fixture.Path);
        state.PowerPlan.OriginalSchemeGuid = "new-power-backup";
        state.Services["bits"] = "Running";

        state.Save(fixture.Path);

        var persisted = OmegaState.Load(fixture.Path);
        Assert.Equal("new-power-backup", persisted.PowerPlan.OriginalSchemeGuid);
        Assert.Equal("Running", persisted.Services["bits"]);
        Assert.True(persisted.QoS.BackupUnreadable);
    }

    [Fact]
    public void InvalidQosFieldsDoNotDiscardExistingPowerAndServiceBackups()
    {
        using var fixture = new StateFixture();
        File.WriteAllText(fixture.Path, """
            {"Version":1,"PowerPlan":{"OriginalSchemeGuid":"prior-power-backup"},
             "Services":{"bits":"Running"},"QoS":{"OriginalValue":"invalid-dword"}}
            """);

        var state = OmegaState.Load(fixture.Path);
        state.Services["wuauserv"] = "Running";
        state.Save(fixture.Path);

        var persisted = OmegaState.Load(fixture.Path);
        Assert.Equal("prior-power-backup", persisted.PowerPlan.OriginalSchemeGuid);
        Assert.Equal("Running", persisted.Services["bits"]);
        Assert.Equal("Running", persisted.Services["wuauserv"]);
        Assert.True(persisted.QoS.BackupUnreadable);
    }

    [Fact]
    public void QosSavePreservesNewerBackupsFromAnotherSnapshot()
    {
        using var fixture = new StateFixture();
        var stale = OmegaState.Load(fixture.Path);
        var newer = OmegaState.Load(fixture.Path);
        newer.PowerPlan.OriginalSchemeGuid = "new-power-backup";
        newer.Services["bits"] = "Running";
        newer.Save(fixture.Path);

        stale.SaveQosState(new QosState { OriginalValueCaptured = true, OriginalValueExists = true, OriginalValue = 20 },
            fixture.Path);

        var persisted = OmegaState.Load(fixture.Path);
        Assert.Equal("new-power-backup", persisted.PowerPlan.OriginalSchemeGuid);
        Assert.Equal("Running", persisted.Services["bits"]);
        Assert.Equal(20, persisted.QoS.OriginalValue);
    }

    [Fact]
    public void QosSaveRestoresCachedUnrelatedBackupsWhenStateFileDisappears()
    {
        using var fixture = new StateFixture();
        var state = new OmegaState();
        state.PowerPlan.OriginalSchemeGuid = "cached-power-backup";
        state.FastStartup.OriginalHibernationEnabled = true;
        state.FastStartup.OriginalHiberbootEnabled = 1;
        state.Services["bits"] = "Running";
        state.Save(fixture.Path);
        var cached = OmegaState.Load(fixture.Path);
        File.Delete(fixture.Path);

        cached.SaveQosState(new QosState { OriginalValueCaptured = true, OriginalValueExists = true, OriginalValue = 20 },
            fixture.Path);

        var persisted = OmegaState.Load(fixture.Path);
        Assert.Equal("cached-power-backup", persisted.PowerPlan.OriginalSchemeGuid);
        Assert.True(persisted.FastStartup.OriginalHibernationEnabled);
        Assert.Equal(1, persisted.FastStartup.OriginalHiberbootEnabled);
        Assert.Equal("Running", persisted.Services["bits"]);
        Assert.Equal(20, persisted.QoS.OriginalValue);
    }

    [Fact]
    public void MissingStateUsesBackupsRefreshedByTheLastSuccessfulQosSave()
    {
        using var fixture = new StateFixture();
        var old = new OmegaState();
        old.PowerPlan.OriginalSchemeGuid = "old-plan";
        old.FastStartup.OriginalHibernationEnabled = false;
        old.Services["bits"] = "Stopped";
        old.Save(fixture.Path);
        var cached = OmegaState.Load(fixture.Path);

        var newer = OmegaState.Load(fixture.Path);
        newer.PowerPlan.OriginalSchemeGuid = "new-plan";
        newer.FastStartup.OriginalHibernationEnabled = true;
        newer.FastStartup.OriginalHiberbootEnabled = 1;
        newer.Services["bits"] = "Running";
        newer.Save(fixture.Path);

        cached.SaveQosState(new QosState { OriginalValueCaptured = true, OriginalValueExists = true, OriginalValue = 20 },
            fixture.Path);
        File.Delete(fixture.Path);
        cached.SaveQosState(new QosState { OriginalValueCaptured = false }, fixture.Path);

        var recovered = OmegaState.Load(fixture.Path);
        Assert.Equal("new-plan", recovered.PowerPlan.OriginalSchemeGuid);
        Assert.True(recovered.FastStartup.OriginalHibernationEnabled);
        Assert.Equal(1, recovered.FastStartup.OriginalHiberbootEnabled);
        Assert.Equal("Running", recovered.Services["bits"]);
        Assert.False(recovered.QoS.OriginalValueCaptured);
    }

    [Fact]
    public void QosSavePreservesCachedBackupsForExplicitlyNullDiskSections()
    {
        using var fixture = new StateFixture();
        var cached = new OmegaState();
        cached.PowerPlan.OriginalSchemeGuid = "cached-plan";
        cached.FastStartup.OriginalHibernationEnabled = true;
        File.WriteAllText(fixture.Path, """
            {"Version":1,"PowerPlan":null,"FastStartup":null,"Services":{"bits":"Running"},
             "QoS":{"OriginalValueCaptured":true,"OriginalValueExists":true,"OriginalValue":20}}
            """);

        cached.SaveQosState(new QosState { OriginalValueCaptured = false }, fixture.Path);

        Assert.Equal("cached-plan", cached.PowerPlan?.OriginalSchemeGuid);
        Assert.True(cached.FastStartup?.OriginalHibernationEnabled);
        var saved = OmegaState.Load(fixture.Path);
        Assert.Equal("cached-plan", saved.PowerPlan?.OriginalSchemeGuid);
        Assert.True(saved.FastStartup?.OriginalHibernationEnabled);
        Assert.Equal("Running", saved.Services["bits"]);
        Assert.False(saved.QoS.OriginalValueCaptured);
    }

    [Fact]
    public void QosSavePreservesCachedServicesWhenDiskServicesSectionIsNull()
    {
        using var fixture = new StateFixture();
        var cached = new OmegaState();
        cached.PowerPlan.OriginalSchemeGuid = "cached-plan";
        cached.Services["FontCache"] = "Running";
        File.WriteAllText(fixture.Path, """
            {"Version":1,"PowerPlan":{"OriginalSchemeGuid":"disk-plan"},"Services":null,"QoS":{}}
            """);

        cached.SaveQosState(new QosState { OriginalValueCaptured = false }, fixture.Path);

        Assert.Equal("Running", cached.Services["FontCache"]);
        var saved = OmegaState.Load(fixture.Path);
        Assert.Equal("Running", saved.Services["FontCache"]);
        Assert.Equal("disk-plan", saved.PowerPlan.OriginalSchemeGuid);
        Assert.False(saved.QoS.OriginalValueCaptured);
    }

    private sealed class StateFixture : IDisposable
    {
        private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("omegasolver-qos-");
        internal string Path => System.IO.Path.Combine(_directory.FullName, "reversible-state.json");
        public void Dispose() => _directory.Delete(recursive: true);
    }

    [Fact]
    public void CompletedRestoreDoesNotLeaveAStaleDwordForOlderRelease()
    {
        using var fixture = new StateFixture();
        var state = OmegaState.Load(fixture.Path);
        var registry = new SimulatedRegistry { Value = 20 };
        var operation = new QosOperation(registry, next => state.SaveQosState(next, fixture.Path), _ => { });

        Assert.Equal(QosStatus.Done, operation.Apply(state.QoS).Status);
        Assert.Equal(QosStatus.Done, operation.Restore(state.QoS).Status);
        Assert.Equal(20, registry.Value);

        using var document = JsonDocument.Parse(File.ReadAllText(fixture.Path));
        var persisted = document.RootElement.GetProperty("QoS");
        Assert.False(persisted.GetProperty("OriginalValueCaptured").GetBoolean());
        var value = persisted.GetProperty("OriginalValue");
        int? legacyRestoreValue = persisted.GetProperty("OriginalValueExists").GetBoolean() &&
            value.ValueKind != JsonValueKind.Null ? value.GetInt32() : null;
        Assert.Null(legacyRestoreValue);
        Assert.False(persisted.GetProperty("OriginalValueExists").GetBoolean());
        Assert.Equal(JsonValueKind.Null, value.ValueKind);
    }

    [Fact]
    public void InterruptedSharedSavePreservesQosBackupForRestart()
    {
        var directory = Directory.CreateTempSubdirectory("omegasolver-qos-");
        try
        {
            string path = Path.Combine(directory.FullName, "reversible-state.json");
            var state = new OmegaState
            {
                QoS = new QosState { OriginalValueCaptured = true, OriginalValueExists = true, OriginalValue = 20 }
            };
            state.SaveState(path);
            string original = File.ReadAllText(path);
            state.PowerPlan.OriginalSchemeGuid = Guid.NewGuid().ToString();

            Assert.Throws<IOException>(() => state.SaveState(path, (file, payload) =>
            {
                File.WriteAllText(file, payload[..10]);
                throw new IOException("Simulated interruption while writing.");
            }));

            string persisted = File.ReadAllText(path);
            Assert.Equal(original, persisted);
            var reloaded = JsonSerializer.Deserialize<OmegaState>(persisted)!;
            var registry = new SimulatedRegistry { Value = 0 };
            var operation = new QosOperation(registry, _ => { }, _ => { });
            Assert.Equal(QosStatus.Done, operation.Restore(reloaded.QoS).Status);
            Assert.Equal(20, registry.Value);
            Assert.Single(directory.GetFiles());
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public void WindowsRegistryDistinguishesMissingValueFromUnsupportedType()
    {
        string path = @"Software\OmegaSolver.QosTests-" + Guid.NewGuid().ToString("N");
        try
        {
            var registry = new QosRegistry(Registry.CurrentUser, path);
            var saved = new QosState();
            var qos = new QosOperation(registry, next => saved = next, _ => { });
            Assert.Null(registry.Read());

            using var key = Registry.CurrentUser.CreateSubKey(path);
            key.SetValue(QosRegistry.ValueName, "20", RegistryValueKind.String);
            Assert.Equal("Qos_Unreadable", qos.Apply(saved).Detail);
            Assert.Equal("20", key.GetValue(QosRegistry.ValueName));

            key.DeleteValue(QosRegistry.ValueName);
            Assert.Equal(QosStatus.Done, qos.Apply(saved).Status);
            Assert.Equal(0, registry.Read());
            Assert.Equal(QosStatus.Done, qos.Apply(saved).Status);
            Assert.Equal(QosStatus.Done, qos.Restore(saved).Status);
            Assert.Null(registry.Read());
        }
        finally { Registry.CurrentUser.DeleteSubKeyTree(path, throwOnMissingSubKey: false); }
    }

    private sealed class SimulatedRegistry : IQosRegistry
    {
        public int? Value { get; set; }
        public Exception? ReadError { get; init; }
        public Exception? WriteError { get; set; }
        public int Writes { get; private set; }

        public int? Read() => ReadError is null ? Value : throw ReadError;

        public void Write(int? value)
        {
            Writes++;
            if (WriteError is not null) throw WriteError;
            Value = value;
        }
    }
}
