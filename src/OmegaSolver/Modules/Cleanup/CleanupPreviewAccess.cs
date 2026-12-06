using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace OmegaSolver.Modules.Cleanup;

internal static class CleanupPreviewAccess
{
    private const uint ReadAttributes = 0x80;
    private const uint ListDirectory = 1;
    private const uint Delete = 0x10000;
    private const uint OpenReparsePoint = 0x00200000;
    private const uint BackupSemantics = 0x02000000;
    private const FileAttributes UnsafeAttributes =
        FileAttributes.ReparsePoint | FileAttributes.Offline | (FileAttributes)0x00440000;

    internal readonly record struct Identity(ulong Volume, ulong FileIdLow, ulong FileIdHigh,
        long CreationTime, long ChangeTime, long WriteTime, long Length, FileAttributes Attributes);

    internal readonly record struct DirectoryIdentity(ulong Volume, ulong Low, ulong High);

    private static bool IsLocal(string path, bool allowRemovable, Func<string, uint> driveType) =>
        path.Length > 3 && Path.IsPathFullyQualified(path) && Path.GetPathRoot(path)?.Length == 3 &&
        char.IsAsciiLetter(path[0]) && path[1] == ':' && !path.AsSpan(2).Contains(':') &&
        (driveType(path[..3]) switch { 3 => true, 2 => allowRemovable, _ => false });

    internal static bool IsUnsafe(FileAttributes attributes) => (attributes & UnsafeAttributes) != 0;

    internal static DirectoryLease? LockDirectory(string path, out string reason, bool allowRemovable = false,
        Func<string, uint>? driveType = null)
    {
        reason = "CleanupPreview_OmitNotLocal";
        if (!IsLocal(path, allowRemovable, driveType ?? GetDriveTypeW)) return null;

        var ancestors = new Stack<string>();
        for (DirectoryInfo? directory = new(path); directory != null; directory = directory.Parent)
            ancestors.Push(directory.FullName);

        var lease = new DirectoryLease();
        bool success = false;
        try
        {
            foreach (string ancestor in ancestors)
            {
                var handle = Open(ancestor, ListDirectory | ReadAttributes, FileShare.Read,
                    BackupSemantics | OpenReparsePoint);
                lease.Handles.Push(handle);
                reason = ReadFailure(handle);
                if (handle.IsInvalid || !GetBasic(handle, 0, out var basic, Marshal.SizeOf<BasicInfo>())) return null;
                if (IsUnsafe(basic.Attributes))
                {
                    reason = "CleanupPreview_OmitLink";
                    return null;
                }
                if ((basic.Attributes & FileAttributes.Directory) == 0) return null;
            }
            success = true;
            return lease;
        }
        finally
        {
            if (!success) lease.Dispose();
        }
    }

    internal static SafeFileHandle OpenFile(string path, bool forDeletion) =>
        Open(path, ReadAttributes | (forDeletion ? Delete : 0),
            forDeletion ? FileShare.Read : FileShare.ReadWrite | FileShare.Delete, OpenReparsePoint);

    internal static SafeFileHandle OpenSettings(string path) =>
        Open(path, 0x80000000, FileShare.Read, OpenReparsePoint);

    internal static bool TryReadSettingsAttributes(SafeFileHandle handle, out string reason)
    {
        reason = ReadFailure(handle);
        if (handle.IsInvalid || !GetBasic(handle, 0, out var basic, Marshal.SizeOf<BasicInfo>())) return false;
        if (IsUnsafe(basic.Attributes))
        {
            reason = "CleanupPreview_OmitLink";
            return false;
        }
        return (basic.Attributes & FileAttributes.Directory) == 0;
    }

    internal static bool TryReadIdentity(SafeFileHandle handle, out Identity identity, out string reason)
    {
        identity = default;
        reason = ReadFailure(handle);
        if (handle.IsInvalid || !GetBasic(handle, 0, out var basic, Marshal.SizeOf<BasicInfo>())) return false;
        if (IsUnsafe(basic.Attributes))
        {
            reason = "CleanupPreview_OmitLink";
            return false;
        }
        if (!GetStandard(handle, 1, out var standard, Marshal.SizeOf<StandardInfo>()) ||
            standard.Directory != 0 || standard.DeletePending != 0 ||
            !GetId(handle, 18, out var id, Marshal.SizeOf<FileIdInfo>())) return false;
        identity = new(id.Volume, id.Low, id.High, basic.CreationTime, basic.ChangeTime, basic.WriteTime,
            standard.Length, basic.Attributes);
        return true;
    }

    internal static bool DeleteFile(SafeFileHandle handle)
    {
        uint flags = 1 | 2 | 16; // Delete, POSIX semantics, ignore read-only attribute.
        return SetFileInformationByHandle(handle, 21, ref flags, sizeof(uint));
    }

    private static string ReadFailure(SafeFileHandle handle) =>
        handle.IsInvalid && Marshal.GetLastWin32Error() is 2 or 3
            ? "CleanupPreview_OmitMissing" : "CleanupPreview_OmitInaccessible";

    private static SafeFileHandle Open(string path, uint access, FileShare share, uint flags) =>
        CreateFileW(@"\\?\" + path, access, share, 0, FileMode.Open, flags, 0);

    internal sealed class DirectoryLease : IDisposable
    {
        internal Stack<SafeFileHandle> Handles { get; } = new();

        internal bool TryReadIdentity(out DirectoryIdentity identity)
        {
            bool valid = GetId(Handles.Peek(), 18, out var id, Marshal.SizeOf<FileIdInfo>());
            identity = new(id.Volume, id.Low, id.High);
            return valid;
        }

        public void Dispose()
        {
            while (Handles.TryPop(out var handle)) handle.Dispose();
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicInfo
    {
        public long CreationTime, AccessTime, WriteTime, ChangeTime;
        public FileAttributes Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StandardInfo
    {
        public long AllocationSize, Length;
        public uint NumberOfLinks;
        public byte DeletePending, Directory;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileIdInfo
    {
        public ulong Volume, Low, High;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint GetDriveTypeW(string root);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share, nint security,
        FileMode mode, uint flags, nint template);

    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx")]
    private static extern bool GetBasic(SafeFileHandle handle, int kind, out BasicInfo info, int size);

    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx")]
    private static extern bool GetStandard(SafeFileHandle handle, int kind, out StandardInfo info, int size);

    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx")]
    private static extern bool GetId(SafeFileHandle handle, int kind, out FileIdInfo info, int size);

    [DllImport("kernel32.dll")]
    private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int kind, ref uint flags, int size);
}
