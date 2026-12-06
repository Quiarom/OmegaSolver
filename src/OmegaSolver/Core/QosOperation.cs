using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Security;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace OmegaSolver.Core;

internal interface IQosRegistry
{
    int? Read();
    void Write(int? value);
}

internal enum QosStatus { Done, Partial, Failed }

internal readonly record struct QosResult(QosStatus Status, string? Detail = null);

internal sealed class QosOperationGate(string name)
{
    internal const string MachineName = @"Global\OmegaSolverV5_QosOperation";

    internal T Run<T>(Func<T> work, Func<T> busy)
    {
        using var mutex = new Mutex(false, name);
        bool acquired;
        try { acquired = mutex.WaitOne(0); }
        catch (AbandonedMutexException) { acquired = true; }
        if (!acquired) return busy();
        try { return work(); }
        finally { mutex.ReleaseMutex(); }
    }

    internal QosResult Run(bool restoring, Func<QosResult> work) => Run(work,
        () => new QosResult(restoring ? QosStatus.Partial : QosStatus.Failed, "Qos_Busy"));
}

internal sealed class QosOperation(IQosRegistry registry, Action<QosState> persist, Action<Exception> log)
{
    internal QosResult Apply(QosState saved)
    {
        if (saved.BackupUnreadable) return new(QosStatus.Failed, "Qos_StateUnreadable");
        int? before;
        try { before = registry.Read(); }
        catch (Exception ex) when (IsAccessError(ex))
        {
            log(ex);
            return new(QosStatus.Failed, "Qos_Unreadable");
        }

        if (before == 0) return new(QosStatus.Done, "Qos_AlreadyApplied");
        if (!HasBackup(saved))
        {
            try
            {
                persist(new QosState
                {
                    OriginalValueCaptured = true,
                    OriginalValueExists = before.HasValue,
                    OriginalValue = before
                });
            }
            catch (Exception ex) when (IsAccessError(ex))
            {
                log(ex);
                return new(QosStatus.Failed, "Qos_SaveFailed");
            }
        }

        try { registry.Write(0); }
        catch (Exception ex) when (IsAccessError(ex))
        {
            log(ex);
            return new(QosStatus.Failed, "Qos_WriteFailed");
        }
        return new(QosStatus.Done, "Qos_Applied");
    }

    internal QosResult Restore(QosState saved)
    {
        if (saved.BackupUnreadable) return new(QosStatus.Partial, "Qos_StateUnreadable");
        if (saved.OriginalValueCaptured == false) return new(QosStatus.Done);

        int? current;
        try { current = registry.Read(); }
        catch (Exception ex) when (IsAccessError(ex))
        {
            log(ex);
            return new(QosStatus.Partial, "Qos_RestoreFailed");
        }
        if (!HasBackup(saved))
            return current == 0 || saved.OriginalValueCaptured == true
                ? new(QosStatus.Partial, "Qos_NoBackup") : new(QosStatus.Done);

        try
        {
            if (current != saved.OriginalValue) registry.Write(saved.OriginalValue);
        }
        catch (Exception ex) when (IsAccessError(ex))
        {
            log(ex);
            return new(QosStatus.Partial, "Qos_RestoreFailed");
        }

        try
        {
            persist(new QosState
            {
                OriginalValueCaptured = false,
                OriginalValueExists = saved.OriginalValueExists,
                OriginalValue = saved.OriginalValue
            });
        }
        catch (Exception ex) when (IsAccessError(ex))
        {
            log(ex);
            return new(QosStatus.Partial, "Qos_ClearFailed");
        }

        return new(QosStatus.Done, saved.OriginalValueExists ? "Revert_QoSRestored" : "Revert_QoSRemoved");
    }

    private static bool HasBackup(QosState saved) => saved.OriginalValueCaptured switch
    {
        true => saved.OriginalValueExists == saved.OriginalValue.HasValue,
        null => saved.OriginalValueExists && saved.OriginalValue.HasValue,
        false => false
    };

    private static bool IsAccessError(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or SecurityException or Win32Exception;
}

internal sealed class QosRegistry(RegistryKey root, string subkey) : IQosRegistry
{
    internal const string Subkey = @"SOFTWARE\Policies\Microsoft\Windows\Psched";
    internal const string ValueName = "NonBestEffortLimit";
    private const int FileNotFound = 2;
    private const int PathNotFound = 3;
    private const uint ReadDWord = 0x10;

    public int? Read()
    {
        uint size = sizeof(int);
        int status = RegGetValue(root.Handle, subkey, ValueName, ReadDWord, IntPtr.Zero, out int value, ref size);
        return status switch
        {
            0 => value,
            FileNotFound or PathNotFound => null,
            _ => throw new Win32Exception(status)
        };
    }

    public void Write(int? value)
    {
        if (value is int dword)
        {
            using var key = root.CreateSubKey(subkey) ?? throw new IOException("Could not open the QoS key for writing.");
            key.SetValue(ValueName, dword, RegistryValueKind.DWord);
        }
        else
        {
            int status = RegDeleteKeyValue(root.Handle, subkey, ValueName);
            if (status is not (0 or FileNotFound or PathNotFound)) throw new Win32Exception(status);
        }
    }

    [DllImport("advapi32.dll", EntryPoint = "RegGetValueW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int RegGetValue(SafeRegistryHandle key, string subkey, string value, uint flags,
        IntPtr type, out int data, ref uint size);

    [DllImport("advapi32.dll", EntryPoint = "RegDeleteKeyValueW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int RegDeleteKeyValue(SafeRegistryHandle key, string subkey, string value);
}
