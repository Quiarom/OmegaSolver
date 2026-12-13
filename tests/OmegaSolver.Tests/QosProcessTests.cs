using System.Diagnostics;
using Microsoft.Win32;
using OmegaSolver.Core;
using OmegaSolver.Modules.Toolbox;
using Xunit;

namespace OmegaSolver.Tests;

public class QosProcessTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task RestoreBlocksApplyInAnotherProcessUntilBackupIsCleared()
    {
        var directory = Directory.CreateTempSubdirectory("omegasolver-qos-process-");
        string path = Path.Combine(directory.FullName, "reversible-state.json");
        string lockPath = Path.Combine(directory.FullName, "qos.lock");
        string key = @"Software\OmegaSolver.QosProcessTests-" + Guid.NewGuid().ToString("N");
        var registry = new QosRegistry(Registry.CurrentUser, key);
        var gate = new QosOperationGate(lockPath);
        QosResult Run(bool restoring) => RunOperation(gate, registry, path, restoring);
        try
        {
            registry.Write(20);
            Assert.Equal(new QosResult(QosStatus.Done, "Qos_Applied"), Run(false));

            using var child = StartChild("restore", path, lockPath, key);
            try
            {
                Assert.Equal("restored-before-clear", await child.StandardOutput.ReadLineAsync().WaitAsync(Timeout));
                Assert.Equal(20, registry.Read());
                Assert.True(OmegaState.Load(path).QoS.OriginalValueCaptured);
                Assert.Equal(new QosResult(QosStatus.Failed, "Qos_Busy"), Run(false));
                Assert.Equal(20, registry.Read());

                var unrelated = OmegaState.Load(path);
                unrelated.Services["bits"] = "Running";
                unrelated.Save(path);
                Assert.Equal("Running", OmegaState.Load(path).Services["bits"]);

                await child.StandardInput.WriteLineAsync("finish");
                await child.WaitForExitAsync().WaitAsync(Timeout);
                Assert.Equal(0, child.ExitCode);
                Assert.False(OmegaState.Load(path).QoS.OriginalValueCaptured);
                Assert.Equal("Running", OmegaState.Load(path).Services["bits"]);

                Assert.Equal(new QosResult(QosStatus.Done, "Qos_Applied"), Run(false));
                Assert.Equal(0, registry.Read());
                Assert.Equal(20, OmegaState.Load(path).QoS.OriginalValue);
                Assert.Equal(new QosResult(QosStatus.Done, "Revert_QoSRestored"), Run(true));
                Assert.Equal(20, registry.Read());
            }
            finally
            {
                if (!child.HasExited)
                {
                    child.Kill();
                    await child.WaitForExitAsync().WaitAsync(Timeout);
                }
            }
        }
        finally
        {
            Registry.CurrentUser.DeleteSubKeyTree(key, throwOnMissingSubKey: false);
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task RevertSaveDoesNotOverwritePowerBackupFromAnotherProcess()
    {
        var directory = Directory.CreateTempSubdirectory("omegasolver-revert-save-");
        string path = Path.Combine(directory.FullName, "reversible-state.json");
        string lockPath = path + ".lock";
        string key = @"Software\OmegaSolver.QosProcessTests-" + Guid.NewGuid().ToString("N");
        var registry = new QosRegistry(Registry.CurrentUser, key);
        Process? child = null;
        string? childStatus = null;
        Exception? revertError = null;
        try
        {
            registry.Write(20);
            var gate = new QosOperationGate(Path.Combine(directory.FullName, "qos.lock"));
            Assert.Equal(QosStatus.Done, RunOperation(gate, registry, path, restoring: false).Status);

            var result = RunOperation(gate, registry, path, restoring: true, log: error => revertError = error,
                write: (file, payload) =>
            {
                child = StartChild("save-power", path, lockPath);
                childStatus = child.StandardOutput.ReadLineAsync().WaitAsync(Timeout).GetAwaiter().GetResult();
                File.WriteAllText(file, payload);
            });

            Assert.NotNull(child);
            await child.WaitForExitAsync().WaitAsync(Timeout);
            Assert.Equal(0, child.ExitCode);
            Assert.True(result.Status == QosStatus.Done, $"{result}: {revertError}");
            Assert.Equal(20, registry.Read());
            var state = OmegaState.Load(path);
            Assert.False(state.QoS.OriginalValueCaptured);
            Assert.Equal("new-power-backup", state.PowerPlan.OriginalSchemeGuid);
            Assert.Equal("power-waiting", childStatus);
        }
        finally
        {
            using (child)
            {
                if (child is not null && !child.HasExited)
                {
                    child.Kill();
                    await child.WaitForExitAsync().WaitAsync(Timeout);
                }
            }
            Registry.CurrentUser.DeleteSubKeyTree(key, throwOnMissingSubKey: false);
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task RevertReadsCleanupBackupSavedByAnotherProcessDuringQos()
    {
        var directory = Directory.CreateTempSubdirectory("omegasolver-revert-snapshot-");
        string path = Path.Combine(directory.FullName, "reversible-state.json");
        try
        {
            new OmegaState().Save(path);
            var cache = new OmegaState.CurrentState(path);
            var cached = cache.Value;
            var commands = new List<string>();
            string? serviceBackup = null;
            using var child = StartChild("save-cleanup", path);
            try
            {
                var result = RepairOps.RevertChanges(cache.ReadForRevert, () =>
                {
                    child.StandardInput.WriteLine("save");
                    child.WaitForExitAsync().WaitAsync(Timeout).GetAwaiter().GetResult();
                    cached.SaveQosState(new QosState { OriginalValueCaptured = false }, path);
                    return new(QosStatus.Done);
                }, args => commands.Add(string.Join(" ", args)), state => serviceBackup = state.Services["bits"]);

                Assert.Equal(0, child.ExitCode);
                Assert.Equal(QosStatus.Done, result.Status);
                Assert.Equal(new[] { "-h on" }, commands);
                Assert.Equal("Stopped", serviceBackup);
            }
            finally
            {
                if (!child.HasExited)
                {
                    child.Kill();
                    await child.WaitForExitAsync().WaitAsync(Timeout);
                }
            }
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task StaleCleanupProcessDoesNotEraseNewerPowerBackup()
    {
        var directory = Directory.CreateTempSubdirectory("omegasolver-cleanup-save-");
        string path = Path.Combine(directory.FullName, "reversible-state.json");
        try
        {
            new OmegaState().SaveState(path);
            using var child = StartChild("save-stale-cleanup", path);
            try
            {
                Assert.Equal("cleanup-cache-ready", await child.StandardOutput.ReadLineAsync().WaitAsync(Timeout));
                await child.StandardInput.WriteLineAsync("probe");
                Assert.Equal("cleanup-probing", await child.StandardOutput.ReadLineAsync().WaitAsync(Timeout));
                var power = OmegaState.Load(path);
                power.SaveBeforePowerPlanChange(() => "original-power-plan", path);
                Assert.Equal("original-power-plan", OmegaState.Load(path).PowerPlan.OriginalSchemeGuid);

                await child.StandardInput.WriteLineAsync("save");
                await child.WaitForExitAsync().WaitAsync(Timeout);
                Assert.Equal(0, child.ExitCode);
                var saved = OmegaState.Load(path);
                Assert.True(saved.FastStartup.OriginalHibernationEnabled);
                Assert.Equal("Stopped", saved.Services["FontCache"]);
                Assert.Equal("original-power-plan", saved.PowerPlan.OriginalSchemeGuid);
            }
            finally
            {
                if (!child.HasExited)
                {
                    child.Kill();
                    await child.WaitForExitAsync().WaitAsync(Timeout);
                }
            }
        }
        finally { directory.Delete(recursive: true); }
    }

    private static Process StartChild(params string[] arguments)
    {
        var options = new ProcessStartInfo(Path.ChangeExtension(typeof(QosProcessTests).Assembly.Location, ".exe"))
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            UseShellExecute = false
        };
        foreach (string argument in arguments)
            options.ArgumentList.Add(argument);
        return Process.Start(options)!;
    }

    private static int Main(string[] args)
    {
        if (args is ["save-stale-cleanup", string stalePath])
        {
            var cached = new OmegaState.CurrentState(stalePath).Value;
            if (cached.PowerPlan.OriginalSchemeGuid is not null) return 1;
            Console.WriteLine("cleanup-cache-ready");
            if (Console.ReadLine() != "probe") return 1;
            cached.SaveBeforeDeepClean(() =>
            {
                Console.WriteLine("cleanup-probing");
                if (Console.ReadLine() != "save") throw new InvalidOperationException("The parent did not release the capture.");
                return true;
            }, () => 1, _ => "Stopped", stalePath);
            return 0;
        }

        if (args is ["save-cleanup", string cleanupPath])
        {
            if (Console.ReadLine() != "save") return 1;
            var state = OmegaState.Load(cleanupPath);
            state.FastStartup.OriginalHibernationEnabled = true;
            state.Services["bits"] = "Stopped";
            state.Save(cleanupPath);
            return 0;
        }

        if (args is ["--verify-production-qos-lock"])
        {
            using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
            var principal = new System.Security.Principal.WindowsPrincipal(identity);
            if (!principal.IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator))
            {
                Console.Error.WriteLine("Run this production-lock probe from an elevated terminal.");
                return 1;
            }

            QosTests.VerifyNamedMutexDoesNotReserveQosGate(OmegaState.QosGate);
            Console.WriteLine("Production QoS lock probe: PASS");
            return 0;
        }

        if (args is ["save-power", string path, string lockPath])
        {
            bool waiting;
            using (var probe = MachineFileLock.TryOpen(() =>
                File.Open(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None)))
                waiting = probe is null;
            if (waiting) Console.WriteLine("power-waiting");

            var state = OmegaState.Load(path);
            state.PowerPlan.OriginalSchemeGuid = "new-power-backup";
            state.Save(path);
            var saved = OmegaState.Load(path);
            if (waiting && saved.QoS.OriginalValueCaptured != false) return 1;
            if (saved.PowerPlan.OriginalSchemeGuid != "new-power-backup") return 1;
            if (!waiting) Console.WriteLine("power-saved-without-lock");
            return 0;
        }

        if (args is not ["restore", string statePath, string qosLockPath, string registryKey]) return 1;
        var result = RunOperation(new QosOperationGate(qosLockPath), new QosRegistry(Registry.CurrentUser, registryKey),
            statePath, restoring: true, beforeSave: () =>
            {
                Console.WriteLine("restored-before-clear");
                if (Console.ReadLine() != "finish")
                    throw new InvalidOperationException("The parent did not release the restore.");
            });
        return result == new QosResult(QosStatus.Done, "Revert_QoSRestored") ? 0 : 1;
    }

    private static QosResult RunOperation(QosOperationGate gate, QosRegistry registry, string path,
        bool restoring, Action? beforeSave = null, Action<string, string>? write = null, Action<Exception>? log = null)
    {
        return gate.Run(restoring, () =>
        {
            var state = OmegaState.Load(path);
            var operation = new QosOperation(registry, snapshot =>
            {
                beforeSave?.Invoke();
                state.SaveQosState(snapshot, path, write);
            }, log ?? (error => Console.Error.WriteLine(error)));
            return restoring ? operation.Restore(state.QoS) : operation.Apply(state.QoS);
        });
    }
}
