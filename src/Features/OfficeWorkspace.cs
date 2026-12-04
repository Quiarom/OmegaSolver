using System.IO;
using System.Runtime.CompilerServices;
using System.Security.AccessControl;
using System.Security.Principal;

[assembly: InternalsVisibleTo("OmegaSolver.Tests")]

namespace OmegaSolver.Features;

internal sealed class OfficeWorkspace : IDisposable
{
    private OfficeWorkspace(string directoryPath) => DirectoryPath = directoryPath;

    public string DirectoryPath { get; }

    public static OfficeWorkspace Create()
    {
        string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        if (!Path.IsPathFullyQualified(programFiles) || !Directory.Exists(programFiles))
            throw new DirectoryNotFoundException("No se encontro la carpeta Archivos de programa.");

        var admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        var security = new DirectorySecurity();
        security.SetOwner(admins);
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        foreach (var sid in new[] { admins, system })
            security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None, AccessControlType.Allow));

        string path = Path.Combine(programFiles, "OmegaSolver-Office-" + Guid.NewGuid().ToString("N"));
        new DirectoryInfo(path).Create(security);
        return new OfficeWorkspace(path);
    }

    public void Dispose()
    {
        try { Directory.Delete(DirectoryPath, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
