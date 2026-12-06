using System.Diagnostics;
using Microsoft.Win32;
using OmegaSolver.Core;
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

            var options = new ProcessStartInfo(Path.ChangeExtension(typeof(QosProcessTests).Assembly.Location, ".exe"))
            {
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                UseShellExecute = false
            };
            foreach (string argument in new[] { path, lockPath, key })
                options.ArgumentList.Add(argument);
            using var child = Process.Start(options)!;
            try
            {
                Assert.Equal("restored-before-clear", await child.StandardOutput.ReadLineAsync().WaitAsync(Timeout));
                Assert.Equal(20, registry.Read());
                Assert.True(OmegaState.Load(path).QoS.OriginalValueCaptured);
                Assert.Equal(new QosResult(QosStatus.Failed, "Qos_Busy"), Run(false));
                Assert.Equal(20, registry.Read());

                await child.StandardInput.WriteLineAsync("finish");
                await child.WaitForExitAsync().WaitAsync(Timeout);
                Assert.Equal(0, child.ExitCode);
                Assert.False(OmegaState.Load(path).QoS.OriginalValueCaptured);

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

    private static int Main(string[] args)
    {
        if (args.Length != 3) return 1;
        var result = RunOperation(new QosOperationGate(args[1]), new QosRegistry(Registry.CurrentUser, args[2]),
            args[0], restoring: true, beforeSave: () =>
            {
                Console.WriteLine("restored-before-clear");
                if (Console.ReadLine() != "finish")
                    throw new InvalidOperationException("The parent did not release the restore.");
            });
        return result == new QosResult(QosStatus.Done, "Revert_QoSRestored") ? 0 : 1;
    }

    private static QosResult RunOperation(QosOperationGate gate, QosRegistry registry, string path,
        bool restoring, Action? beforeSave = null)
    {
        return gate.Run(restoring, () =>
        {
            var state = OmegaState.Load(path);
            var operation = new QosOperation(registry, snapshot =>
            {
                beforeSave?.Invoke();
                state.SaveQosState(snapshot, path);
            }, error => Console.Error.WriteLine(error));
            return restoring ? operation.Restore(state.QoS) : operation.Apply(state.QoS);
        });
    }
}
