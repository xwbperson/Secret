using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;
using Secret.Core;

namespace Secret.Windows;

public sealed class WindowsVaultPlatform : IVaultPlatform
{
    private readonly string settings;
    private readonly string journal;
    private readonly SecurityIdentifier user = WindowsIdentity.GetCurrent().User
        ?? throw new InvalidOperationException("无法确定当前 Windows 用户。");

    public WindowsVaultPlatform(string? stateDirectory = null)
    {
        string local = stateDirectory ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Secret");
        Directory.CreateDirectory(local);
        settings = Path.Combine(local, "workspace.path");
        journal = Path.Combine(local, "pending");
        Directory.CreateDirectory(journal);
    }

    public string? LoadWorkspace()
    {
        if (!File.Exists(settings)) return null;
        string result = File.ReadAllText(settings, Encoding.UTF8);
        return string.IsNullOrWhiteSpace(result) ? null : result;
    }

    public void RememberWorkspace(string root)
    {
        FileStamp? expected = InspectFile(settings);
        using var output = StageFile(settings, containsPlaintext: true);
        byte[] data = Encoding.UTF8.GetBytes(root);
        output.Content.Write(data);
        output.Publish(expected);
    }

    public void RecoverStages()
    {
        foreach (string record in Directory.EnumerateFiles(journal, "*.stage"))
        {
            string id = Path.GetFileNameWithoutExtension(record);
            if (!Guid.TryParseExact(id, "N", out _)) continue;
            try
            {
                using (var lease = new FileStream(record, FileMode.Open, FileAccess.Read, FileShare.None))
                {
                    if (lease.Length > 128 * 1024) continue;
                    using var reader = new StreamReader(lease, Encoding.UTF8);
                    if (!ClearStage(reader.ReadToEnd(), id)) continue;
                }
                File.Delete(record);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
        }
    }

    private static bool ClearStage(string directory, string id)
    {
        string full = Path.GetFullPath(directory);
        if (!Path.IsPathFullyQualified(directory) || Path.GetFileName(full) != ".secret-stage-" + id) return false;
        if (Directory.Exists(full))
        {
            if ((File.GetAttributes(full) & FileAttributes.ReparsePoint) != 0) return false;
            string marker = Path.Combine(full, ".owner");
            if (!File.Exists(marker) || (File.GetAttributes(marker) & FileAttributes.ReparsePoint) != 0 ||
                new FileInfo(marker).Length != 32 || File.ReadAllText(marker, Encoding.UTF8) != id) return false;
            ClearOwnedDirectory(full);
        }
        return true;
    }

    private static void ClearOwnedDirectory(string directory)
    {
        foreach (string child in Directory.EnumerateFileSystemEntries(directory))
        {
            FileAttributes attributes = File.GetAttributes(child);
            if ((attributes & FileAttributes.Directory) == 0) File.Delete(child);
            else if ((attributes & FileAttributes.ReparsePoint) != 0) Directory.Delete(child, recursive: false);
            else ClearOwnedDirectory(child);
        }
        Directory.Delete(directory, recursive: false);
    }

    public string CanonicalPath(string path)
    {
        string[] invalid = ["\\\\.\\", "\\\\?\\", "\\??\\"];
        if (invalid.Any(prefix => path.StartsWith(prefix, StringComparison.Ordinal)))
            throw new ArgumentException("请选择普通 Windows 文件或目录。");
        string full = Path.GetFullPath(path);
        string? drive = Path.GetPathRoot(full);
        if (drive is not null && full[drive.Length..].Contains(':'))
            throw new ArgumentException("请选择普通 Windows 文件或目录。");
        if (File.Exists(full) || Directory.Exists(full))
        {
            using var handle = Open(full, 0, 7, 3, 0x02000000);
            if (handle.IsInvalid) throw Error("无法解析所选位置。");
            var buffer = new StringBuilder(32768);
            uint length = GetFinalPathNameByHandle(handle, buffer, (uint)buffer.Capacity, 0);
            if (length == 0 || length >= buffer.Capacity) throw Error("无法解析所选位置。");
            string resolved = buffer.ToString();
            if (resolved.StartsWith("\\\\?\\UNC\\", StringComparison.OrdinalIgnoreCase))
                return "\\\\" + resolved[8..];
            return resolved.StartsWith("\\\\?\\", StringComparison.Ordinal) ? resolved[4..] : resolved;
        }
        string? parent = Path.GetDirectoryName(full.TrimEnd(Path.DirectorySeparatorChar));
        if (parent is null || !Directory.Exists(parent)) throw new DirectoryNotFoundException("所选位置的上级目录不存在。");
        return Path.Combine(CanonicalPath(parent), Path.GetFileName(full.TrimEnd(Path.DirectorySeparatorChar)));
    }

    public IDisposable AcquireWorkspace(Guid id) => new WorkspaceLease(id);

    public string CanonicalWorkspacePath(string path)
    {
        RequireLocal(Path.GetFullPath(path));
        string resolved = CanonicalPath(path);
        RequireLocal(resolved);
        return resolved;

        static void RequireLocal(string full)
        {
            if (full.StartsWith(@"\\", StringComparison.Ordinal) || new DriveInfo(Path.GetPathRoot(full)!).DriveType == DriveType.Network)
                throw new IOException("请选择本地磁盘上的工作区目录。");
        }
    }

    public FileStamp? InspectFile(string destination)
    {
        using SafeFileHandle handle = Open(destination, 0, 7, 3, 0);
        if (handle.IsInvalid)
        {
            int error = Marshal.GetLastWin32Error();
            if (error is 2 or 3) return null;
            throw new IOException("无法核对保存位置。", new Win32Exception(error));
        }
        if (!GetFileInformationByHandle(handle, out var info)) throw Error("无法读取目标文件状态。");
        static ulong Combine(uint high, uint low) => ((ulong)high << 32) | low;
        return new(info.Volume, Combine(info.IdHigh, info.IdLow), (long)Combine(info.SizeHigh, info.SizeLow),
            (long)Combine(info.WriteTimeHigh, info.WriteTimeLow));
    }

    public IStagedFile StageFile(string destination, bool containsPlaintext)
    {
        var area = new StageArea(this, destination, containsPlaintext);
        try { return new StagedFile(this, area, destination); }
        catch { area.Dispose(); throw; }
    }

    public IStagedDirectory StageDirectory(string destination) => new StagedDirectory(this, destination);

    private DirectoryInfo PrivateDirectory(string path)
    {
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        foreach (var id in new[] { user, new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null) })
            security.AddAccessRule(new FileSystemAccessRule(id, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None, AccessControlType.Allow));
        var directory = new DirectoryInfo(path);
        directory.Create(security);
        return directory;
    }

    private static void RequirePrivateStaging(string parent)
    {
        const uint persistentAcls = 0x8;
        using var directory = Open(parent, 0, 7, 3, 0x02000000);
        if (directory.IsInvalid || !GetVolumeInformationByHandle(directory, IntPtr.Zero, 0, IntPtr.Zero,
                IntPtr.Zero, out uint flags, IntPtr.Zero, 0))
            throw Error("无法验证导出位置的访问权限，请选择其他位置。");
        if ((flags & persistentAcls) == 0)
            throw new IOException("此位置无法保护导出时的临时文件，请选择支持访问权限的磁盘（例如 NTFS）。");
    }

    private sealed class StageArea : IDisposable
    {
        private readonly string record;
        private readonly string id = Guid.NewGuid().ToString("N");
        private FileStream? lease;
        internal string Path { get; }

        internal StageArea(WindowsVaultPlatform owner, string destination, bool restricted)
        {
            string? parent = System.IO.Path.GetDirectoryName(destination.TrimEnd(System.IO.Path.DirectorySeparatorChar));
            if (parent is null || !Directory.Exists(parent)) throw new DirectoryNotFoundException("目标的上级目录不可用。");
            if (restricted) RequirePrivateStaging(parent);
            Path = System.IO.Path.Combine(parent, ".secret-stage-" + id);
            record = System.IO.Path.Combine(owner.journal, id + ".stage");
            var claim = new FileStream(record, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            try
            {
                WriteSmall(claim, Path);
                if (restricted) owner.PrivateDirectory(Path);
                else Directory.CreateDirectory(Path);
                using (var marker = new FileStream(System.IO.Path.Combine(Path, ".owner"), FileMode.CreateNew,
                           FileAccess.Write, FileShare.None)) WriteSmall(marker, id);
                lease = claim;
            }
            catch
            {
                claim.Dispose();
                try { if (Directory.Exists(Path)) Directory.Delete(Path, recursive: false); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
                try { File.Delete(record); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
                throw;
            }
        }

        private static void WriteSmall(FileStream file, string text)
        {
            file.Write(Encoding.UTF8.GetBytes(text));
            file.Flush(flushToDisk: true);
        }

        public void Dispose()
        {
            if (lease is not { } claim) return;
            lease = null;
            try
            {
                bool cleared;
                using (claim) cleared = ClearStage(Path, id);
                if (cleared) File.Delete(record);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private sealed class StagedFile : IStagedFile
    {
        private readonly WindowsVaultPlatform owner;
        private readonly StageArea area;
        private readonly string destination;
        private readonly FileStream stream;
        public Stream Content => stream;

        internal StagedFile(WindowsVaultPlatform owner, StageArea area, string destination)
        {
            this.owner = owner;
            this.area = area;
            this.destination = destination;
            var handle = Open(Path.Combine(area.Path, "content"), 0x40010000, 0, 1, 0x80);
            if (handle.IsInvalid)
            {
                handle.Dispose();
                throw Error("无法创建独占的暂存文件。");
            }
            stream = new FileStream(handle, FileAccess.Write, 65536, isAsync: false);
        }

        public void Publish(FileStamp? expected)
        {
            stream.Flush(flushToDisk: true);
            if (owner.InspectFile(destination) != expected) throw new PublishConflictException();
            byte[] name = Encoding.Unicode.GetBytes(NativePath(destination));
            byte[] info = new byte[24 + name.Length];
            if (expected is not null) info[0] = 1;
            BitConverter.TryWriteBytes(info.AsSpan(16), name.Length);
            name.CopyTo(info, 20);
            if (!SetFileInformationByHandle(stream.SafeFileHandle, 3, info, (uint)info.Length))
            {
                int error = Marshal.GetLastWin32Error();
                if (error is 80 or 183) throw new PublishConflictException();
                throw new IOException("无法发布已准备好的文件。", new Win32Exception(error));
            }
        }

        public void Dispose()
        {
            try { stream.Dispose(); }
            finally { area.Dispose(); }
        }
    }

    private sealed class StagedDirectory : IStagedDirectory
    {
        private readonly StageArea area;
        private readonly string destination;
        public string Path { get; }

        internal StagedDirectory(WindowsVaultPlatform owner, string destination)
        {
            this.destination = destination;
            CheckEmpty(destination);
            area = new StageArea(owner, destination, restricted: false);
            try
            {
                Path = System.IO.Path.Combine(area.Path, "workspace");
                Directory.CreateDirectory(Path);
            }
            catch { area.Dispose(); throw; }
        }

        private static void CheckEmpty(string destination)
        {
            if (File.Exists(destination) || (Directory.Exists(destination) &&
                Directory.EnumerateFileSystemEntries(destination).Any()))
                throw new IOException("请选择新目录或空目录。");
        }

        public void Publish()
        {
            CheckEmpty(destination);
            bool wasEmptyDirectory = Directory.Exists(destination);
            if (wasEmptyDirectory) Directory.Delete(destination, recursive: false);
            try { Directory.Move(Path, destination); }
            catch
            {
                if (wasEmptyDirectory && !Directory.Exists(destination) && !File.Exists(destination))
                {
                    try { Directory.CreateDirectory(destination); }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
                throw;
            }
        }

        public void Dispose() => area.Dispose();
    }

    private sealed class WorkspaceLease : IDisposable
    {
        private readonly ManualResetEventSlim release = new();
        private readonly Thread thread;

        internal WorkspaceLease(Guid id)
        {
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            thread = new Thread(() =>
            {
                try
                {
                    using var mutex = new Mutex(false, @"Global\Secret.Vault." + id.ToString("N"));
                    bool owned;
                    try { owned = mutex.WaitOne(0); }
                    catch (AbandonedMutexException) { owned = true; }
                    if (!owned) throw new VaultBusyException();
                    ready.TrySetResult();
                    release.Wait();
                    mutex.ReleaseMutex();
                }
                catch (UnauthorizedAccessException) { ready.TrySetException(new VaultBusyException()); }
                catch (Exception ex) { ready.TrySetException(ex); }
            }) { IsBackground = true, Name = "Secret workspace lease" };
            thread.Start();
            try { ready.Task.GetAwaiter().GetResult(); }
            catch
            {
                release.Set();
                thread.Join();
                release.Dispose();
                throw;
            }
        }

        public void Dispose()
        {
            release.Set();
            thread.Join();
            release.Dispose();
        }
    }

    private static IOException Error(string detail) => new(detail, new Win32Exception(Marshal.GetLastWin32Error()));

    [StructLayout(LayoutKind.Sequential)]
    private struct ByHandleFileInformation
    {
        public uint Attributes, CreateTimeLow, CreateTimeHigh, AccessTimeLow, AccessTimeHigh,
            WriteTimeLow, WriteTimeHigh, Volume, SizeHigh, SizeLow, LinkCount, IdHigh, IdLow;
    }

    private static SafeFileHandle Open(string path, uint access, uint share, uint disposition, uint flags) =>
        CreateFile(NativePath(path), access, share, IntPtr.Zero, disposition, flags, IntPtr.Zero);

    private static string NativePath(string path)
    {
        if (path.Length < 248) return path;
        return path.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + path[2..] : @"\\?\" + path;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "CreateFileW", SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string path, uint access, uint share, IntPtr securityAttributes,
        uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetFinalPathNameByHandleW", SetLastError = true)]
    private static extern uint GetFinalPathNameByHandle(SafeFileHandle file, StringBuilder path, uint size, uint flags);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out ByHandleFileInformation info);

    [DllImport("kernel32.dll", EntryPoint = "GetVolumeInformationByHandleW", SetLastError = true)]
    private static extern bool GetVolumeInformationByHandle(SafeFileHandle file, IntPtr volumeName, uint volumeNameSize,
        IntPtr serial, IntPtr maxComponent, out uint flags, IntPtr fileSystemName, uint fileSystemNameSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle file, int informationClass, byte[] info, uint size);
}
