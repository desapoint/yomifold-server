using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace MangaOrganizer.Server;

// Each call owns a unique profile and read-only verifier copy. Never grant access to the install tree.
[SupportedOSPlatform("windows")]
internal static class WindowsVerifier
{
    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfo
    {
        public uint Size;
        public nint Reserved, Desktop, Title;
        public uint X, Y, Width, Height, Columns, Rows, Fill, Flags;
        public ushort Show, ReservedSize;
        public nint ReservedData, Input, Output, Error, Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Child { public nint Process, Thread; public int Id, ThreadId; }

    [StructLayout(LayoutKind.Sequential)]
    private struct Capabilities { public nint Sid, List; public uint Count, Reserved; }

    [DllImport("userenv.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int CreateAppContainerProfile(string name, string displayName, string description,
        nint capabilities, uint count, out nint sid);
    [DllImport("userenv.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int DeleteAppContainerProfile(string name);
    [DllImport("advapi32.dll")]
    private static extern nint FreeSid(nint sid);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool InitializeProcThreadAttributeList(nint list, int count, int flags, ref nuint size);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool UpdateProcThreadAttribute(nint list, uint flags, nuint key, nint data,
        nuint length, nint previous, nint returned);
    [DllImport("kernel32.dll")]
    private static extern void DeleteProcThreadAttributeList(nint list);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern bool CreateProcessW(string file, StringBuilder args, nint process, nint thread,
        bool inherit, uint flags, string environment, string cwd, ref StartupInfo info, out Child child);
    [DllImport("kernel32.dll")]
    private static extern uint ResumeThread(nint thread);
    [DllImport("kernel32.dll")]
    private static extern bool TerminateProcess(nint process, uint code);

    private static void Require(bool ok)
    {
        if (!ok) throw new NativeExtensionFailure(409, $"Unable to isolate the Windows verifier ({Marshal.GetLastPInvokeError()}).");
    }

    private static string Quote(string value)
    {
        Require(!value.Contains('"') && !value.Contains('\0'));
        return "\"" + value + new string('\\', value.Length - value.TrimEnd('\\').Length) + "\"";
    }

    private static Child Start(ProcessStartInfo start, nint sid, nint[] pipes)
    {
        const nuint handleList = 0x20002, securityCapabilities = 0x20009;
        const uint suspended = 4, extended = 0x80000, noWindow = 0x8000000, unicode = 0x400;
        var args = new StringBuilder(Quote(start.FileName));
        foreach (var arg in start.ArgumentList) args.Append(' ').Append(Quote(arg));
        // Lowbox process creation needs profile locations to redirect per-user storage.
        // Do not inherit the parent environment (credentials, proxies or JVM options).
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        Require(new[] { windows, profile, local, roaming }.All(Path.IsPathFullyQualified));
        var env = string.Join('\0', new[] { "APPDATA=" + roaming, "LOCALAPPDATA=" + local,
            "SystemDrive=" + Path.GetPathRoot(windows)!.TrimEnd('\\'), "SystemRoot=" + windows,
            "TEMP=" + Path.Combine(local, "Temp"), "TMP=" + Path.Combine(local, "Temp"),
            "USERPROFILE=" + profile, "windir=" + windows }) + "\0\0";
        nuint size = 0;
        InitializeProcThreadAttributeList(0, 2, 0, ref size);
        Require(size > 0 && size < 65536);
        var info = new StartupInfo { Size = (uint)Marshal.SizeOf<StartupInfo>(), Flags = 0x100,
            Input = pipes[0], Output = pipes[1], Error = pipes[2], Attributes = Marshal.AllocHGlobal((int)size) };
        var handles = Marshal.AllocHGlobal(3 * IntPtr.Size);
        var capabilities = Marshal.AllocHGlobal(Marshal.SizeOf<Capabilities>());
        bool initialized = false;
        try
        {
            Marshal.StructureToPtr(new Capabilities { Sid = sid }, capabilities, false);
            Marshal.Copy(pipes, 0, handles, 3);
            initialized = InitializeProcThreadAttributeList(info.Attributes, 2, 0, ref size);
            Require(initialized);
            Require(UpdateProcThreadAttribute(info.Attributes, 0, handleList, handles, (nuint)(3 * IntPtr.Size), 0, 0));
            Require(UpdateProcThreadAttribute(info.Attributes, 0, securityCapabilities, capabilities,
                (nuint)Marshal.SizeOf<Capabilities>(), 0, 0));
            Require(CreateProcessW(start.FileName, args, 0, 0, true, suspended | extended | noWindow | unicode,
                env, start.WorkingDirectory, ref info, out var child));
            return child;
        }
        finally
        {
            if (initialized) DeleteProcThreadAttributeList(info.Attributes);
            Marshal.FreeHGlobal(info.Attributes);
            Marshal.FreeHGlobal(handles);
            Marshal.FreeHGlobal(capabilities);
        }
    }

    internal static async Task<string> RunAsync(ProcessStartInfo start, Stream apk, CancellationToken token,
        DiscoveryReplySlot? reply = null)
    {
        var name = "Yomifold.Verify." + Guid.NewGuid().ToString("N");
        var hr = CreateAppContainerProfile(name, name, "Temporary APK signature check", 0, 0, out var sid);
        if (hr != 0) throw new NativeExtensionFailure(409, $"Cannot create verifier isolation profile ({hr}).");
        try
        {
            var directory = Directory.CreateTempSubdirectory("YomifoldVerifier-");
            try
            {
                var root = directory.FullName;
                var source = start.WorkingDirectory;
                var acl = new DirectorySecurity();
                acl.SetAccessRuleProtection(true, false);
                var inheritance = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
                using var identity = WindowsIdentity.GetCurrent();
                acl.AddAccessRule(new FileSystemAccessRule(identity.User!, FileSystemRights.FullControl,
                    inheritance, PropagationFlags.None, AccessControlType.Allow));
                acl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(sid), FileSystemRights.ReadAndExecute,
                    inheritance, PropagationFlags.None, AccessControlType.Allow));
                directory.SetAccessControl(acl);
                CopyPayload(new DirectoryInfo(source), directory, token);
                Require(!PrivateApkTool.Packaged || PrivateApkTool.CheckAt(root));
                start.FileName = Path.Combine(root, "runtime", "bin", "java.exe");
                start.WorkingDirectory = root;
                int cp = start.ArgumentList.IndexOf("-cp");
                Require(cp >= 0 && cp + 1 < start.ArgumentList.Count && !root.Contains(';'));
                start.ArgumentList[cp + 1] = root + Path.PathSeparator + Path.Combine(root, "apksig.jar");
                token.ThrowIfCancellationRequested();
                return await RunIsolatedAsync(start, sid, apk, token, reply);
            }
            finally { directory.Delete(recursive: true); }
        }
        finally
        {
            FreeSid(sid);
            Require(DeleteAppContainerProfile(name) == 0);
        }
    }

    private static void CopyPayload(DirectoryInfo source, DirectoryInfo target, CancellationToken token)
    {
        Require(!source.Attributes.HasFlag(FileAttributes.ReparsePoint));
        foreach (var entry in source.EnumerateFileSystemInfos())
        {
            token.ThrowIfCancellationRequested();
            Require(!entry.Attributes.HasFlag(FileAttributes.ReparsePoint));
            if (entry is DirectoryInfo subdirectory)
                CopyPayload(subdirectory, target.CreateSubdirectory(entry.Name), token);
            else
            {
                using var input = File.OpenRead(entry.FullName);
                using var output = new FileStream(Path.Combine(target.FullName, entry.Name), FileMode.CreateNew, FileAccess.Write);
                input.CopyTo(output);
            }
        }
    }

    private static async Task<string> RunIsolatedAsync(ProcessStartInfo start, nint sid, Stream apk, CancellationToken token,
        DiscoveryReplySlot? reply = null)
    {
        using var input = new AnonymousPipeServerStream(PipeDirection.Out, HandleInheritability.Inheritable);
        using var output = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.Inheritable);
        using var error = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.Inheritable);
        var child = Start(start, sid, [input.ClientSafePipeHandle.DangerousGetHandle(),
            output.ClientSafePipeHandle.DangerousGetHandle(), error.ClientSafePipeHandle.DangerousGetHandle()]);
        using var process = new SafeProcessHandle(child.Process, true);
        using var thread = new SafeFileHandle(child.Thread, true);
        try
        {
            input.DisposeLocalCopyOfClientHandle();
            output.DisposeLocalCopyOfClientHandle();
            error.DisposeLocalCopyOfClientHandle();
            using var worker = Process.GetProcessById(child.Id);
            using var job = VerifierJob.Restrict(worker);
            Require(ResumeThread(child.Thread) == 1);
            using var kill = token.Register(() => TerminateProcess(child.Process, 1));
            using var stdout = new StreamReader(output);
            using var stderr = new StreamReader(error);
            var digest = reply is null ? NativeExtensionVerifier.ReadBounded(stdout, token) : null;
            var diagnostic = NativeExtensionVerifier.ReadBounded(stderr, token);
            await apk.CopyToAsync(input, token);
            if (reply is not null) await reply.ExchangeAsync(output, input, token);
            input.Close();
            digest ??= NativeExtensionVerifier.ReadBounded(stdout, token);
            await Task.WhenAll(digest, diagnostic, worker.WaitForExitAsync(token));
            if (worker.ExitCode != 0) throw new NativeExtensionFailure(400, $"Private verifier rejected the package ({worker.ExitCode}).");
            return await digest;
        }
        finally { TerminateProcess(child.Process, 1); }
    }
}
