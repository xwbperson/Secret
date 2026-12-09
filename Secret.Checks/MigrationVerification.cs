using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using Secret.App;
using Secret.Core;
using Secret.Windows;

internal static partial class Program
{
    private static async Task<string> Fingerprint(VaultSession workspace, string scratch)
    {
        Catalog index = workspace.ReadIndex();
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        // Existing migration proofs hash the original version 1 fields in this order.
        byte[] indexBytes = index.Version == 1
            ? JsonSerializer.SerializeToUtf8Bytes(new { index.Version, index.Sequence, index.RootId, index.Folders, index.Entries })
            : JsonSerializer.SerializeToUtf8Bytes(index);
        hash.AppendData(SHA256.HashData(indexBytes));
        foreach (Entry entry in index.Entries)
        {
            if (entry.IsNote)
            {
                var note = await workspace.ReadNoteAsync(entry.Id).ConfigureAwait(false);
                hash.AppendData(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(note)));
                continue;
            }
            string export = Path.Combine(scratch, "verify-" + Guid.NewGuid().ToString("N") + entry.Extension);
            try
            {
                await workspace.ExportAsync(entry.Id, export).ConfigureAwait(false);
                using var content = File.OpenRead(export);
                hash.AppendData(SHA256.HashData(content));
            }
            finally
            {
                File.Delete(export);
            }
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private static void VerifyMigration(string archive, string proof)
    {
        string expected = File.ReadAllText(proof, Encoding.ASCII).Trim();
        if (expected.Length != 64 || !expected.All(Uri.IsHexDigit))
            throw new InvalidDataException("验收记录中的校验值无效。");

        using var scratch = new MigrationScratch();
        string target = Path.Combine(scratch.Path, "恢复工作区");
        var platform = new WindowsVaultPlatform(Path.Combine(scratch.Path, "配置"));
        var service = new VaultService(new NativeCrypto(), platform);
        var app = CreateWindowTestApp();
        var window = new MainWindow(service, platform)
        {
            ShowActivated = false, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -20000, Top = -20000
        };
        window.Show();
        try
        {
            var restore = Descendants<Button>(window).Single(b => b.IsVisible && Equals(b.Content, "从备份恢复"));
            restore.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            ((TextBox)window.FindName("BackupInput")).Text = Path.GetFullPath(archive);
            ((TextBox)window.FindName("PathInput")).Text = target;
            ((PasswordBox)window.FindName("PasswordInput")).Password = Encoding.UTF8.GetString(Password);
            var confirm = (Button)window.FindName("ConfirmGate");
            var desk = (FrameworkElement)window.FindName("Desk");
            confirm.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Wait(() => desk.IsVisible || (confirm.IsEnabled &&
                !string.IsNullOrWhiteSpace(((TextBlock)window.FindName("GateMessage")).Text)));
            if (!desk.IsVisible)
                throw new IOException("界面恢复失败：" + ((TextBlock)window.FindName("GateMessage")).Text);
            if (platform.LoadWorkspace() != target)
                throw new IOException("恢复后的工作区未登记。");
            Check(true, "桌面启动后输入一次样例密码即可恢复和进入工作区");
        }
        finally
        {
            window.Close();
            Wait(() => !window.IsVisible);
            app.Shutdown();
        }
        var recovered = service.Open(target, Password);
        try
        {
            string actual = Fingerprint(recovered, scratch.Path).GetAwaiter().GetResult();
            Check(string.Equals(expected, actual, StringComparison.OrdinalIgnoreCase),
                "目录、空目录、条目标题和顺序、备忘录和原始附件逐项一致");
        }
        finally
        {
            recovered.LockAsync().GetAwaiter().GetResult();
        }
        Console.WriteLine("MIGRATION-PASS " + RuntimeInformation.OSDescription + " " + RuntimeInformation.OSArchitecture);
    }

    private sealed class MigrationScratch : IDisposable
    {
        private readonly DirectoryInfo folder = Directory.CreateTempSubdirectory("Secret-Migration-");

        public string Path => folder.FullName;

        public void Dispose()
        {
            string tempRoot = System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(System.IO.Path.GetTempPath()));
            if (!string.Equals(folder.Parent?.FullName, tempRoot, StringComparison.OrdinalIgnoreCase) ||
                !folder.Name.StartsWith("Secret-Migration-", StringComparison.Ordinal) ||
                (folder.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("验收暂存目录归属无法确认。");
            foreach (var entry in folder.GetFileSystemInfos()) RemoveOwned(entry);
            folder.Delete();

            static void RemoveOwned(FileSystemInfo entry)
            {
                if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("验收暂存目录含有链接，自动清理已停止。");
                if (entry is DirectoryInfo child)
                    foreach (var nested in child.GetFileSystemInfos()) RemoveOwned(nested);
                entry.Delete();
            }
        }
    }
}
