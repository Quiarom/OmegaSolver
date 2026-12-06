using System.Diagnostics;
using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;

namespace OmegaSolver.Core;

internal static class MachineFileLock
{
    private static readonly SecurityIdentifier Administrators = new(WellKnownSidType.BuiltinAdministratorsSid, null);
    private static readonly SecurityIdentifier System = new(WellKnownSidType.LocalSystemSid, null);

    internal static FileStream Open(string resource)
    {
        string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if (!Path.IsPathFullyQualified(windows))
            throw new DirectoryNotFoundException("No se pudo localizar la carpeta de Windows.");

        var file = new FileInfo(Path.Combine(windows, $"OmegaSolver-{resource}.lock"));
        var security = new FileSecurity();
        security.SetOwner(Administrators);
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        foreach (var sid in new[] { Administrators, System })
            security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl, AccessControlType.Allow));

        var lease = file.Create(FileMode.OpenOrCreate, FileSystemRights.Read | FileSystemRights.Write,
            FileShare.None, 4096, FileOptions.None, security);
        try
        {
            var existing = lease.GetAccessControl();
            if (!IsTrusted(existing.GetOwner(typeof(SecurityIdentifier))) ||
                !existing.AreAccessRulesProtected ||
                existing.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier))
                    .OfType<FileSystemAccessRule>()
                    .Any(rule => rule.AccessControlType == AccessControlType.Allow && !IsTrusted(rule.IdentityReference)))
                throw new UnauthorizedAccessException("El archivo de bloqueo de OmegaSolver no tiene permisos seguros.");
            return lease;
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    internal static FileStream? TryOpen(Func<FileStream> open)
    {
        try { return open(); }
        catch (IOException ex) when (ex.HResult == unchecked((int)0x80070020)) { return null; }
    }

    internal static FileStream WaitFor(Func<FileStream> open, TimeSpan timeout)
    {
        var elapsed = Stopwatch.StartNew();
        do
        {
            if (TryOpen(open) is { } lease) return lease;
            Thread.Sleep(25);
        } while (elapsed.Elapsed < timeout);

        throw new IOException("No se pudo obtener a tiempo el bloqueo del estado reversible.");
    }

    private static bool IsTrusted(IdentityReference? identity) =>
        Administrators.Equals(identity) || System.Equals(identity);
}
