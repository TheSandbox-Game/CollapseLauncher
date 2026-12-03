using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace TheSandbox.Plugin.Installation;

internal sealed class InstallationWorkspacePolicyException(string message) : IOException(message);

internal sealed partial class InstallationWorkspaceSecurity : IDisposable
{
    private const int OwnerOrParentControl = 0x100C0040; // GENERIC_ALL, WRITE_DAC, WRITE_OWNER, FILE_DELETE_CHILD.
    private const uint ReadControlAndAttributes = 0x00020080;
    private const uint BackupSemanticsAndOpenReparsePoint = 0x02200000;
    private const uint OpenExisting = 3;
    private const uint FileAttributeTagInfo = 9;
    private static readonly SecurityIdentifier SystemSid = new(WellKnownSidType.LocalSystemSid, null);
    private static readonly SecurityIdentifier AdministratorsSid = new(WellKnownSidType.BuiltinAdministratorsSid, null);
    private static readonly SecurityIdentifier TrustedInstallerSid = new("S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464");
    private readonly SecurityIdentifier user;
    private readonly List<SafeFileHandle> pins = [];
    private readonly string? workspaceRoot;

    private InstallationWorkspaceSecurity(string? workspace = null)
    {
        workspaceRoot = workspace;
        using WindowsIdentity identity = WindowsIdentity.GetCurrent(TokenAccessLevels.Query);
        user = identity.User ?? throw new InstallationWorkspacePolicyException("The launcher could not identify the Windows user.");
    }

    internal static InstallationWorkspaceSecurity Open(string workspace, string? transactionPath = null)
    {
        workspace = ManagedInstallationPath.ValidateRoot(workspace);
        var scope = new InstallationWorkspaceSecurity(workspace);
        try
        {
            string volume = Path.GetPathRoot(workspace)!;
            var drive = new DriveInfo(volume);
            if (drive.DriveType is not (DriveType.Fixed or DriveType.Removable) || drive.DriveFormat is not ("NTFS" or "ReFS"))
                throw new InstallationWorkspacePolicyException("Managed installation requires a local NTFS or ReFS volume.");

            scope.PinWorkspace(workspace);
            if (transactionPath is not null)
            {
                scope.EnsureChildDirectory(Path.GetDirectoryName(transactionPath)!);
                scope.EnsureChildDirectory(transactionPath);
            }
            return scope;
        }
        catch
        {
            scope.Dispose();
            throw;
        }
    }

    internal void EnsureChildDirectory(string path)
    {
        path = ManagedInstallationPath.ValidateRoot(path);
        if (workspaceRoot is null || !path.StartsWith(workspaceRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InstallationWorkspacePolicyException("The installation child directory is outside its workspace.");
        PinPrivateDirectory(path);
    }

    // Checks existing workspace descendants without rewriting their access control lists.
    internal static void RequireDirectoryIfPresent(string path)
    {
        if (!Exists(path)) return;
        using var scope = new InstallationWorkspaceSecurity();
        using SafeFileHandle pin = OpenDirectory(path);
        scope.CheckAccess(new DirectoryInfo(path).GetAccessControl(AccessControlSections.Access | AccessControlSections.Owner),
            privateEntry: true);
    }

    internal static void RequireFileIfPresent(string path)
    {
        if (!Exists(path)) return;
        using var scope = new InstallationWorkspaceSecurity();
        scope.CheckAccess(new FileInfo(path).GetAccessControl(AccessControlSections.Access | AccessControlSections.Owner),
            privateEntry: true);
    }

    internal static FileStream OpenPrivateFile(string path, FileMode mode, int bufferSize, FileOptions options)
    {
        using var scope = new InstallationWorkspaceSecurity();
        var security = new FileSecurity();
        security.SetOwner(scope.user);
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        foreach (SecurityIdentifier sid in new[] { scope.user, SystemSid, AdministratorsSid })
            security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl, AccessControlType.Allow));

        return new FileInfo(path).Create(mode, FileSystemRights.Read | FileSystemRights.Write, FileShare.None,
            bufferSize, options, security);
    }

    internal static bool Exists(string path)
    {
        try { _ = File.GetAttributes(path); return true; }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return false; }
    }

    private void PinWorkspace(string workspace)
    {
        var parents = new Stack<string>();
        for (DirectoryInfo? directory = new DirectoryInfo(workspace).Parent; directory is not null; directory = directory.Parent)
            parents.Push(directory.FullName);

        foreach (string parent in parents)
        {
            // These are user-selected installation ancestors, so their ACLs are only read.
            if (!Exists(parent)) Directory.CreateDirectory(parent);
            pins.Add(OpenDirectory(parent));
            CheckAccess(new DirectoryInfo(parent).GetAccessControl(AccessControlSections.Access | AccessControlSections.Owner),
                privateEntry: false);
        }
        PinPrivateDirectory(workspace);
    }

    private void PinPrivateDirectory(string path)
    {
        if (!Exists(path))
        {
            var security = new DirectorySecurity();
            security.SetOwner(user);
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            foreach (SecurityIdentifier sid in new[] { user, SystemSid, AdministratorsSid })
                security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));

            // Apply the protected descriptor as part of creation, before another process can open it.
            new DirectoryInfo(path).Create(security);
        }

        pins.Add(OpenDirectory(path));
        CheckAccess(new DirectoryInfo(path).GetAccessControl(AccessControlSections.Access | AccessControlSections.Owner),
            privateEntry: true);
    }

    private void CheckAccess(FileSystemSecurity security, bool privateEntry)
    {
        var descriptor = new RawSecurityDescriptor(security.GetSecurityDescriptorBinaryForm(), 0);
        if (descriptor.Owner is null || !(IsTrusted(descriptor.Owner) || !privateEntry && descriptor.Owner.Equals(TrustedInstallerSid)) ||
            descriptor.DiscretionaryAcl is not { } acl || (descriptor.ControlFlags & ControlFlags.DiscretionaryAclPresent) == 0)
            throw new InstallationWorkspacePolicyException("The installation workspace or its parent has an unsupported owner or access list.");

        foreach (GenericAce ace in acl)
        {
            if (!privateEntry && (ace.AceFlags & AceFlags.InheritOnly) != 0) continue;
            if (ace is not QualifiedAce qualified)
                throw new InstallationWorkspacePolicyException("The installation workspace has an unsupported access rule.");
            if (qualified.AceQualifier == AceQualifier.AccessDenied) continue;
            if (qualified.AceQualifier != AceQualifier.AccessAllowed)
                throw new InstallationWorkspacePolicyException("The installation workspace has an unsupported access rule.");
            if (IsTrusted(qualified.SecurityIdentifier) || !privateEntry && qualified.SecurityIdentifier.Equals(TrustedInstallerSid)) continue;

            int prohibited = privateEntry ? -1 : OwnerOrParentControl;
            if ((qualified.AccessMask & prohibited) != 0)
                throw new InstallationWorkspacePolicyException("An untrusted Windows account has access to the installation workspace or can replace its path.");
        }
    }

    private bool IsTrusted(SecurityIdentifier sid) => sid.Equals(user) || sid.Equals(SystemSid) || sid.Equals(AdministratorsSid);

    private static unsafe SafeFileHandle OpenDirectory(string path)
    {
        string expected = @"\\?\" + path;
        SafeFileHandle handle = OpenPath(expected, ReadControlAndAttributes, FileShare.Read | FileShare.Write, 0, OpenExisting,
            BackupSemanticsAndOpenReparsePoint, 0);
        if (handle.IsInvalid)
        {
            int error = Marshal.GetLastPInvokeError();
            handle.Dispose();
            throw new IOException("Could not secure the installation workspace path.", new Win32Exception(error));
        }

        try
        {
            uint* attributes = stackalloc uint[2];
            if (ReadAttributeInformation(handle, FileAttributeTagInfo, attributes, 2 * sizeof(uint)) == 0)
                throw new IOException("Could not inspect the installation workspace path.", new Win32Exception(Marshal.GetLastPInvokeError()));
            if (((FileAttributes)attributes[0] & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
                throw new InstallationWorkspacePolicyException("The installation workspace path contains a redirect or a non-directory entry.");

            var actual = new char[expected.Length + 1];
            uint length;
            fixed (char* buffer = actual)
                length = GetFinalPath(handle, buffer, (uint)actual.Length, 0);
            if (length != expected.Length || !actual.AsSpan(0, (int)length).Equals(expected, StringComparison.OrdinalIgnoreCase))
                throw new InstallationWorkspacePolicyException("The installation workspace path must stay on the selected local volume.");
            return handle;
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        for (int index = pins.Count - 1; index >= 0; index--) pins[index].Dispose();
        pins.Clear();
    }

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial SafeFileHandle OpenPath(string path, uint access, FileShare share, nint security,
        uint disposition, uint flags, nint template);

    [LibraryImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", SetLastError = true)]
    private static unsafe partial int ReadAttributeInformation(SafeFileHandle path, uint informationClass, uint* result, uint size);

    [LibraryImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", SetLastError = true)]
    private static unsafe partial uint GetFinalPath(SafeFileHandle path, char* result, uint size, uint flags);
}
