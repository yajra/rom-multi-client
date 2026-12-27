using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;

namespace ROInstances;

// Instance accounts cannot read another user's Downloads or Desktop. When the
// launcher runs from such a folder, start its helper from a shared copy instead.
internal static class SharedHelper
{
    static readonly object gate = new();
    static string? prepared;

    static string Root => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "ROInstanceLauncher-" + CurrentUser().Value);

    static SecurityIdentifier CurrentUser()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return identity.User!;
    }

    // ERROR_ACCESS_DENIED for the executable, ERROR_DIRECTORY for its folder.
    internal static bool IsInaccessible(Win32Exception error) => error.NativeErrorCode is 5 or 267;

    // Blocking: may copy the launcher. Call from a background thread.
    internal static Process Start(Func<string, ProcessStartInfo> create)
    {
        string? shared;
        lock (gate) shared = prepared;
        if (shared == null || !File.Exists(shared))
        {
            try { return Run(create(Environment.ProcessPath!)); }
            catch (Win32Exception error) when (IsInaccessible(error))
            {
                // Only the single-file release can run from a lone copied EXE.
                if (File.Exists(Path.Combine(AppContext.BaseDirectory, "RO Instance Launcher.dll")))
                    throw new IOException("The instance's Windows account cannot open the launcher folder. Move the whole launcher folder to a shared location such as C:\\ROLauncher, then retry.", error);
                lock (gate) shared = prepared = Prepare(Environment.ProcessPath!, Root);
            }
        }
        return Run(create(shared));
    }

    static Process Run(ProcessStartInfo start)
    {
        try { return Process.Start(start) ?? throw new IOException("Windows could not verify the instance user."); }
        finally { start.Password?.Dispose(); }
    }

    internal static string Prepare(string source, string root)
    {
        var user = CurrentUser();
        var security = new DirectorySecurity();
        security.SetOwner(user);
        security.SetAccessRuleProtection(true, false);
        void Allow(SecurityIdentifier sid, FileSystemRights rights) => security.AddAccessRule(new FileSystemAccessRule(sid, rights,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        Allow(user, FileSystemRights.FullControl);
        Allow(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), FileSystemRights.FullControl);
        Allow(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), FileSystemRights.FullControl);
        Allow(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null), FileSystemRights.ReadAndExecute);

        var folder = new DirectoryInfo(root);
        if (!folder.Exists) folder.Create(security);
        // ProgramData lets any local user create folders. Never run from one that
        // somebody else created, or that redirects elsewhere.
        folder.Refresh();
        if ((folder.Attributes & FileAttributes.ReparsePoint) != 0
            || !user.Equals(folder.GetAccessControl(AccessControlSections.Owner).GetOwner(typeof(SecurityIdentifier))))
            throw new IOException($"The shared launcher folder '{root}' belongs to another Windows account. Remove it, then retry.");
        folder.SetAccessControl(security);

        var hash = Hash(source);
        var target = Path.Combine(root, "RO Instance Launcher-" + hash[..16] + ".exe");
        if (!File.Exists(target) || Hash(target) != hash)
        {
            var temporary = Path.Combine(root, Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                File.Copy(source, temporary);
                if (Hash(temporary) != hash) throw new IOException("The shared launcher helper could not be verified.");
                File.Move(temporary, target, true);
            }
            finally { File.Delete(temporary); }
        }
        // Earlier versions are replaceable; one that is still running stays locked.
        foreach (var old in folder.EnumerateFiles("RO Instance Launcher-*.exe").Where(f => !string.Equals(f.FullName, target, StringComparison.OrdinalIgnoreCase)))
        {
            try { old.Delete(); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
        return target;
    }

    static string Hash(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }
}
