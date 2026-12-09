using System.IO;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Secret.App;
using Secret.Core;
using Secret.Windows;

internal static partial class Program
{
    private static int passed;
    private static readonly byte[] Password = Encoding.UTF8.GetBytes(" T3st+口令-Only  ");
    private static readonly byte[] Wrong = Encoding.UTF8.GetBytes("T3st+口令-Only");
    private const string Marker = "Secret-验证内容-4dd0b008";

    private static Application CreateWindowTestApp()
    {
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.Resources.Source = new Uri("/Secret;component/Theme.xaml", UriKind.Relative);
        return app;
    }

    [STAThread]
    private static int Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        try
        {
            if (args is ["--verify-migration", var migrationArchive, var proof])
            {
                SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
                VerifyMigration(migrationArchive, proof);
                return 0;
            }
            if (args is ["--restore-portable", var archive, var target, var configuration, var fingerprint])
            {
                VerifyPortableChild(archive, target, configuration, fingerprint).GetAwaiter().GetResult();
                return 0;
            }
            if (args is ["--abandon-stage", var stageTarget, var stageState])
            {
                var platform = new WindowsVaultPlatform(stageState);
                var temporary = platform.StageFile(stageTarget, containsPlaintext: true);
                temporary.Content.Write("仅用于验证暂存回收的合成数据"u8);
                temporary.Content.Flush();
                Environment.Exit(23);
            }
            if (args.Length != 2) throw new ArgumentException("需要一个独立的测试目录和 WebP 样例。");
            string root = Path.GetFullPath(args[0]);
            if (Directory.Exists(root) && Directory.EnumerateFileSystemEntries(root).Any())
                throw new ArgumentException("测试目录必须为空。");
            Directory.CreateDirectory(root);
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            FileFixtures(root, args[1]);
            VerifyCore(root).GetAwaiter().GetResult();
            VerifyStorageBoundaries(root).GetAwaiter().GetResult();
            VerifyRecycle(root).GetAwaiter().GetResult();
            VerifyOrganizing(root).GetAwaiter().GetResult();
            VerifySearch(root).GetAwaiter().GetResult();
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
            VerifyWindow(root);
            Console.WriteLine($"PASS  {passed} 项验证");
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
        finally
        {
            CryptographicOperations.ZeroMemory(Password);
            CryptographicOperations.ZeroMemory(Wrong);
        }
    }

    private static async Task VerifyCore(string root)
    {
        var native = new NativeCrypto();
        var platform = new WindowsVaultPlatform(Path.Combine(root, "state"));
        var fault = new FailingPlatform(platform);
        var service = new VaultService(native, fault);
        string vault = Path.Combine(root, "vault源");
        await using var current = service.Create(vault, Password);
        string wrongDir = Path.Combine(root, "fixtures");
        Reject<IOException>(() => service.Create(wrongDir, Password));
        Reject<VaultBusyException>(() => service.Open(vault, Password));
        string header = Path.Combine(vault, "workspace.header");
        Check(File.Exists(header), "新建工作区及独占锁");
        Guid rootId = current.ReadIndex().RootId;
        Guid work = await current.CreateFolderAsync(rootId, Marker + "目录");
        Guid empty = await current.CreateFolderAsync(work, "空目录");
        Guid genuinelyEmpty = await current.CreateFolderAsync(work, "用于验证的空目录");
        Reject<ArgumentException>(() => current.MoveFolderAsync(work, empty).GetAwaiter().GetResult());
        Guid note = await current.CreateNoteAsync(work);
        var structure = new NoteDocument(1, [
            new(BlockKind.Paragraph, Marker),
            new(BlockKind.Bullet, "一级", Children: [new(BlockKind.Task, "子项", true,
                [new(BlockKind.Task, "第二层", false)])]),
            new(BlockKind.Task, "主任务", true)
        ]);
        current.Edit(note, new("待验证的备忘录", structure));
        await current.SaveAsync();
        string noteExport = Path.Combine(root, "note.md");
        await current.ExportAsync(note, noteExport);
        string markdown = File.ReadAllText(noteExport);
        Check(markdown.Contains("  - [x] ") && markdown.Contains("    - [ ] ") && markdown.Contains("主任务"),
            "嵌套待办、普通段落和 Markdown 导出");
        var imported = new List<(Guid Id, string Source)>();
        foreach (string extension in Attachments.Extensions)
        {
            string source = Path.Combine(root, "fixtures", "sample" + extension);
            Guid id = await current.ImportAsync(work, source);
            imported.Add((id, source));
            string output = Path.Combine(root, "original" + extension);
            await current.ExportAsync(id, output);
            Check(File.ReadAllBytes(source).SequenceEqual(File.ReadAllBytes(output)), "逐字节导出 " + extension);
        }
        var textSource = imported.Single(item => item.Source.EndsWith(".txt", StringComparison.Ordinal));
        var repeated = await current.ImportAsync(work, textSource.Source);
        var copy = current.ReadIndex().Entries.Single(e => e.Id == repeated);
        Check(copy.Title.Contains("(2)") && copy.OriginalName == "sample.txt", "同名导入保留各自原件");
        await current.MoveEntryAsync(repeated, empty);
        await current.RenameEntryAsync(repeated, "显示名");
        await current.RenameFolderAsync(empty, "已移动条目");
        Check(current.ReadIndex().Entries.Any(e => e.Id == repeated && e.FolderId == empty && e.Title == "显示名"), "移动与显示名称");
        await RejectAsync<IOException>(() => current.ExportAsync(note, Path.Combine(vault, "clear.md")));
        string conflict = Path.Combine(root, "conflict.txt");
        File.WriteAllText(conflict, "已有导出文件");
        await RejectAsync<PublishConflictException>(() => current.ExportAsync(textSource.Id, conflict));
        Check(File.ReadAllText(conflict) == "已有导出文件", "明文导出边界与同名保护");
        string lateBackup = Path.Combine(root, "late-conflict.secretbackup");
        await RejectAsync<PublishConflictException>(() => current.BackupAsync(lateBackup, progress: new Signal(_ =>
        {
            if (!File.Exists(lateBackup)) File.WriteAllText(lateBackup, "保留准备期间出现的文件");
        })));
        Check(File.ReadAllText(lateBackup) == "保留准备期间出现的文件", "备份发布保护准备阶段新出现的同名文件");

        string pdfPath = imported.Single(item => item.Source.EndsWith(".pdf", StringComparison.Ordinal)).Source;
        using (var preview = new PdfPreview(File.ReadAllBytes(pdfPath)))
        {
            Check(preview.Pages == 2, "PDF 内存解码与页数");
            var page = preview.Render(1);
            Check(page.Bgra.Any(x => x != 0) && page.Width > 0, "PDF 第二页渲染");
        }
        var webp = WebpPreview.Decode(File.ReadAllBytes(Path.Combine(root, "fixtures", "sample.webp")));
        Check(webp.Bgra.Length == webp.Stride * webp.Height && webp.Width > 0, "WebP 内存解码");

        string refused = Path.Combine(root, "not-created.secretbackup");
        current.Edit(note, new("写入重试", structure));
        fault.DenyCatalog = true;
        await RejectAsync<IOException>(current.SaveAsync);
        await RejectAsync<IOException>(() => current.BackupAsync(refused));
        Check(!File.Exists(refused) && (await current.ReadNoteAsync(note)).Title == "写入重试", "保存失败保留草稿并阻止旧版备份");
        fault.DenyCatalog = false;
        string large = Path.Combine(root, "large.txt");
        using (var file = File.Create(large))
        {
            byte[] chunk = RandomNumberGenerator.GetBytes(1024 * 1024);
            for (int i = 0; i < 56; i++) file.Write(chunk);
        }
        Guid largeId = await current.ImportAsync(work, large);
        await RejectAsync<InvalidDataException>(() => current.ReadPreviewAsync(largeId, 4 * 1024 * 1024));
        string largeExport = Path.Combine(root, "large-copy.txt");
        await current.ExportAsync(largeId, largeExport);
        using (var a = File.OpenRead(large))
        using (var b = File.OpenRead(largeExport))
            Check(SHA256.HashData(a).SequenceEqual(SHA256.HashData(b)), "56 MiB 附件按块导入与导出");

        string backup = Path.Combine(root, "complete.secretbackup");
        using var snapshotReady = new ManualResetEventSlim();
        using var proceed = new ManualResetEventSlim();
        current.Edit(note, new("备份时点", structure));
        Task building = current.BackupAsync(backup, progress: new Signal(p =>
        {
            if (p.Completed == 1)
            {
                snapshotReady.Set();
                if (!proceed.Wait(TimeSpan.FromSeconds(30))) throw new TimeoutException("备份快照测试超时。");
            }
        }));
        string snapshotFingerprint;
        try
        {
            if (!snapshotReady.Wait(TimeSpan.FromSeconds(20))) await building.WaitAsync(TimeSpan.FromSeconds(20));
            snapshotFingerprint = await Fingerprint(current, root);
            current.Edit(note, new("备份之后", structure));
            await current.SaveAsync();
        }
        finally { proceed.Set(); }
        await building;
        string fingerprintFile = Path.Combine(root, "complete.expected.txt");
        File.WriteAllText(fingerprintFile, snapshotFingerprint + Environment.NewLine, Encoding.ASCII);

        current.Edit(note, new("锁定带走的修改", structure));
        var locked = await current.LockAsync();
        Check(locked.UnsavedNotes == 0 && File.Exists(backup), "锁定收尾写入草稿");
        Reject<OperationCanceledException>(() => current.ReadIndex());
        Reject<UnauthorizedAccessException>(() => service.Open(vault, Wrong));
        Reject<UnauthorizedAccessException>(() => service.Open(vault, Wrong));
        var unlockTimes = new double[5];
        for (int i = 0; i < unlockTimes.Length; i++)
        {
            long started = Stopwatch.GetTimestamp();
            await using var reopened = service.Open(vault, Password);
            unlockTimes[i] = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            if (i == 0)
                Check((await reopened.ReadNoteAsync(note)).Title == "锁定带走的修改", "关闭后重新解锁与密码空格保真");
        }
        Array.Sort(unlockTimes);
        Console.WriteLine(FormattableString.Invariant(
            $"UNLOCK-MS  n={unlockTimes.Length} min={unlockTimes[0]:F1} median={unlockTimes[2]:F1} max={unlockTimes[^1]:F1}"));

        byte[] marker = Encoding.UTF8.GetBytes(Marker);
        foreach (string path in Directory.EnumerateFiles(vault, "*", SearchOption.AllDirectories))
        {
            using var file = File.OpenRead(path);
            byte[] sample = new byte[(int)Math.Min(file.Length, 256 * 1024)];
            file.ReadExactly(sample);
            if (sample.AsSpan().IndexOf(marker) >= 0) throw new Exception("工作区磁盘上发现明文内容。");
        }
        Check(true, "磁盘索引、内容和元数据为密文");

        Directory.Move(vault, Path.Combine(root, "offline-source"));
        var independentPlatform = new WindowsVaultPlatform(Path.Combine(root, "independent-state"));
        var independent = new VaultService(new NativeCrypto(), independentPlatform);
        string finalDirectory = Path.Combine(root, "restored");
        Reject<UnauthorizedAccessException>(() => independent.PrepareRestore(backup, finalDirectory, Wrong));
        Check(!Directory.Exists(finalDirectory), "错误密码无恢复输出");
        using (var restore = independent.PrepareRestore(backup, finalDirectory, Password))
        await using (var recovered = restore.Publish())
        {
            var index = recovered.ReadIndex();
            Check((await recovered.ReadNoteAsync(note)).Title == "备份时点" && index.Entries.Length == imported.Count + 3,
                "单文件恢复固定快照，独立设置目录与源工作区路径失效");
            foreach (var item in imported)
            {
                string output = Path.Combine(root, "restored-" + Path.GetFileName(item.Source));
                await recovered.ExportAsync(item.Id, output);
                if (!File.ReadAllBytes(output).SequenceEqual(File.ReadAllBytes(item.Source))) throw new Exception("恢复的附件字节不匹配。");
            }
            Check(index.Folders.Length == 4 && index.Folders.Any(f => f.Id == genuinelyEmpty) &&
                index.Entries.All(e => e.FolderId != genuinelyEmpty) &&
                (await recovered.ReadNoteAsync(note)).Body.Blocks[1].Children![0].Checked == true,
                "目录、备忘录状态与全部恢复附件一致");
            using var busy = independent.PrepareRestore(backup, Path.Combine(root, "busy-test"), Password);
            Reject<VaultBusyException>(() => busy.Publish());
            Check(!Directory.Exists(Path.Combine(root, "busy-test")), "恢复独占锁冲突不发布目录");
        }
        string bad = Path.Combine(root, "truncated.secretbackup");
        File.Copy(backup, bad);
        using (var file = new FileStream(bad, FileMode.Open, FileAccess.Write)) file.SetLength(file.Length - 9);
        RejectInvalid(() => independent.PrepareRestore(bad, Path.Combine(root, "rejected"), Password));
        Check(!Directory.Exists(Path.Combine(root, "rejected")), "截断备份未发布");
        string extra = Path.Combine(root, "extra.secretbackup");
        File.Copy(backup, extra);
        using (var f = new FileStream(extra, FileMode.Append, FileAccess.Write)) f.WriteByte(7);
        RejectInvalid(() => independent.PrepareRestore(extra, Path.Combine(root, "extra-rejected"), Password));
        Check(!Directory.Exists(Path.Combine(root, "extra-rejected")), "尾随数据未发布");

        string damaged = Path.Combine(root, "damaged.secretbackup");
        File.Copy(backup, damaged);
        using (var file = new FileStream(damaged, FileMode.Open, FileAccess.ReadWrite))
        {
            long offset = file.Length - 1;
            file.Position = offset;
            int original = file.ReadByte();
            file.Position = offset;
            file.WriteByte((byte)(original ^ 1));
        }
        string damagedTarget = Path.Combine(root, "damaged-target");
        Reject<CryptographicException>(() => independent.PrepareRestore(damaged, damagedTarget, Password));
        Check(!Directory.Exists(damagedTarget), "备份密文校验失败未发布");

        using var canceled = new CancellationTokenSource();
        await using (var clean = independent.Open(finalDirectory, Password))
        {
            string canceledOutput = Path.Combine(root, "canceled.secretbackup");
            await RejectAsync<OperationCanceledException>(() => clean.BackupAsync(canceledOutput, canceled.Token,
                new Signal(_ => canceled.Cancel())));
            Check(!File.Exists(canceledOutput) && canceled.IsCancellationRequested, "写入中取消备份未发布");
            string lockedOutput = Path.Combine(root, "locked.secretbackup");
            using var reading = new ManualResetEventSlim();
            using var resume = new ManualResetEventSlim();
            Task operation = clean.BackupAsync(lockedOutput, progress: new Signal(_ =>
            {
                reading.Set();
                if (!resume.Wait(TimeSpan.FromSeconds(20))) throw new TimeoutException("锁定测试等待超时。");
            }));
            Task<LockResult> close;
            try
            {
                if (!reading.Wait(TimeSpan.FromSeconds(20))) await operation;
                close = clean.LockAsync();
            }
            finally { resume.Set(); }
            await RejectAsync<OperationCanceledException>(() => operation);
            await close;
            Check(!File.Exists(lockedOutput), "锁定取消尚未发布的备份");
        }

        string child = Environment.ProcessPath ?? throw new InvalidOperationException("无法定位验证进程。");
        var start = new ProcessStartInfo(child) { UseShellExecute = false, RedirectStandardOutput = true,
            RedirectStandardError = true, CreateNoWindow = true, WorkingDirectory = root,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8 };
        if (Path.GetFileNameWithoutExtension(child).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(typeof(Program).Assembly.Location);
        start.ArgumentList.Add("--restore-portable");
        start.ArgumentList.Add(backup);
        start.ArgumentList.Add(Path.Combine(root, "independent-process-restore"));
        start.ArgumentList.Add(Path.Combine(root, "independent-process-config"));
        start.ArgumentList.Add(fingerprintFile);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("无法启动独立恢复进程。");
        var outputTask = process.StandardOutput.ReadToEndAsync();
        var errorTask = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(40));
        var result = await outputTask;
        if (process.ExitCode != 0) throw new IOException(await errorTask);
        Check(result.Contains("PORTABLE-OK", StringComparison.Ordinal), "独立进程只凭备份和主密码恢复");

        string stageTarget = Path.Combine(root, "interrupted-export.txt");
        string stageState = Path.Combine(root, "interrupted-state");
        File.WriteAllText(stageTarget, "上一次完整导出");
        var crash = new ProcessStartInfo(child) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = root };
        if (Path.GetFileNameWithoutExtension(child).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            crash.ArgumentList.Add(typeof(Program).Assembly.Location);
        crash.ArgumentList.Add("--abandon-stage");
        crash.ArgumentList.Add(stageTarget);
        crash.ArgumentList.Add(stageState);
        using var stopped = Process.Start(crash) ?? throw new InvalidOperationException("无法启动暂存验证进程。");
        await stopped.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
        string pending = Path.Combine(stageState, "pending");
        Check(stopped.ExitCode == 23 && Directory.GetFiles(pending, "*.stage").Length == 1, "中断留下归属明确的暂存记录");
        new WindowsVaultPlatform(stageState).RecoverStages();
        Check(Directory.GetFiles(pending, "*.stage").Length == 0 &&
            File.ReadAllText(stageTarget) == "上一次完整导出", "重启回收暂存并保留完整旧目标");
    }

    private static async Task VerifyStorageBoundaries(string root)
    {
        var platform = new WindowsVaultPlatform(Path.Combine(root, "storage-state"));
        var service = new VaultService(new NativeCrypto(), platform);
        Reject<IOException>(() => service.Create(@"\\secret-test.invalid\sample\vault", Password));
        Check(true, "工作区入口拒绝网络共享路径");

        string target = Path.Combine(root, "active-export.txt");
        using (var stage = platform.StageFile(target, containsPlaintext: true))
        {
            stage.Content.Write("进行中的导出"u8);
            platform.RecoverStages();
            stage.Publish(null);
        }
        Check(File.ReadAllText(target) == "进行中的导出" &&
              !Directory.EnumerateFiles(Path.Combine(root, "storage-state", "pending")).Any(), "暂存清理跳过仍在使用的记录");

        const int frame = 1024 * 1024;
        string frameBackup = Path.Combine(root, "frame-boundaries.secretbackup");
        var originalFiles = new Dictionary<Guid, string>();
        await using (var source = service.Create(Path.Combine(root, "frame-source"), Password))
        {
            foreach (int length in new[] { 0, 1, frame - 1, frame, frame + 1 })
            {
                string file = Path.Combine(root, $"frame-{length}.txt");
                File.WriteAllBytes(file, RandomNumberGenerator.GetBytes(length));
                Guid id = await source.ImportAsync(source.ReadIndex().RootId, file);
                originalFiles.Add(id, file);
            }
            await source.BackupAsync(frameBackup);
        }
        using (var restore = service.PrepareRestore(frameBackup, Path.Combine(root, "frame-restored"), Password))
        await using (var result = restore.Publish())
        {
            foreach (var (id, file) in originalFiles)
            {
                string exported = file + ".exported";
                await result.ExportAsync(id, exported);
                Check(File.ReadAllBytes(exported).SequenceEqual(File.ReadAllBytes(file)),
                    $"加密分块边界 {new FileInfo(file).Length} B 导入、备份、恢复与原件逐字节一致");
            }
        }

        string deep = Path.Combine(root, "含空格的路径 测试");
        foreach (int minimum in new[] { 286, 527 })
        {
            while (deep.Length < minimum) deep = Path.Combine(deep, "含空格的目录 " + new string('中', 45));
            string folder = Path.Combine(deep, "层级 " + minimum);
            string vault = Path.Combine(folder, "保险箱");
            string exported = Path.Combine(folder, "备忘录.md");
            string backup = Path.Combine(folder, "整库备份.secretbackup");
            string restored = Path.Combine(folder, "恢复目录");
            Directory.CreateDirectory(vault);
            await using (var opened = service.Create(vault, Password))
            {
                Guid note = await opened.CreateNoteAsync(opened.ReadIndex().RootId);
                opened.Edit(note, new("长路径备忘", new NoteDocument(1, [new(BlockKind.Paragraph, "提交的内容")])));
                await opened.ExportAsync(note, exported);
                await opened.BackupAsync(backup);
            }
            using var prepared = service.PrepareRestore(backup, restored, Password);
            await using var recovered = prepared.Publish();
            Check(File.ReadAllText(exported).Contains("提交的内容", StringComparison.Ordinal) &&
                  recovered.ReadIndex().Entries.Single().Title == "长路径备忘", $"超过 {minimum} 字符路径完成创建、保存、导出与恢复");
        }
    }

    private static async Task VerifyPortableChild(string archive, string target, string configuration, string fingerprint)
    {
        var environment = new WindowsVaultPlatform(configuration);
        var service = new VaultService(new NativeCrypto(), environment);
        using var prepared = service.PrepareRestore(archive, target, Password);
        await using var recovered = prepared.Publish();
        var index = recovered.ReadIndex();
        var memo = index.Entries.Single(e => e.IsNote);
        var note = await recovered.ReadNoteAsync(memo.Id);
        if (note.Title != "备份时点" || note.Body.Blocks[1].Children![0].Checked != true ||
            index.Entries.Length != Attachments.Extensions.Count + 3)
            throw new InvalidDataException("独立恢复结果不完整。");
        if (!string.Equals(await Fingerprint(recovered, Path.GetDirectoryName(target)!),
            File.ReadAllText(fingerprint, Encoding.ASCII).Trim(), StringComparison.Ordinal))
            throw new InvalidDataException("独立进程恢复的索引、备忘录或附件与备份时点不一致。");
        Console.WriteLine("PORTABLE-OK");
    }

    private static void VerifyWindow(string root)
    {
        var app = CreateWindowTestApp();
        var platform = new WindowsVaultPlatform(Path.Combine(root, "gui-state"));
        MainWindow OpenWindow()
        {
            var next = new MainWindow(new VaultService(new NativeCrypto(), platform), platform)
            {
                ShowActivated = false, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual,
                Left = -20000, Top = -20000
            };
            next.Show();
            return next;
        }
        var window = OpenWindow();
        Button FindButton(string label) => Descendants<Button>(window).Single(b => b.IsVisible && Equals(b.Content, label));
        T ByName<T>(string name) where T : FrameworkElement => (T)window.FindName(name);
        static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        try
        {
            Click(FindButton("新建工作区"));
            ByName<TextBox>("PathInput").Text = Path.Combine(root, "gui-vault");
            ByName<PasswordBox>("PasswordInput").Password = Encoding.UTF8.GetString(Password);
            ByName<PasswordBox>("ConfirmationInput").Password = Encoding.UTF8.GetString(Wrong);
            Click(ByName<Button>("ConfirmGate"));
            Wait(() => ByName<TextBlock>("GateMessage").Text.Contains("不一致", StringComparison.Ordinal));
            Check(!Directory.Exists(Path.Combine(root, "gui-vault")), "桌面建库密码二次确认");
            ByName<PasswordBox>("PasswordInput").Password = Encoding.UTF8.GetString(Password);
            ByName<PasswordBox>("ConfirmationInput").Password = Encoding.UTF8.GetString(Password);
            Click(ByName<Button>("ConfirmGate"));
            Wait(() => ByName<Grid>("Desk").IsVisible);
            var foldersToggle = ByName<Button>("ToggleFoldersButton");
            Click(foldersToggle);
            bool compactView = !ByName<Border>("FolderPane").IsVisible && ByName<Border>("FolderEntriesPane").IsVisible;
            Click(foldersToggle);
            Check(compactView && ByName<Border>("FolderPane").IsVisible, "目录侧栏收起时保留条目列表并可恢复");
            Click(ByName<Button>("NewNoteButton"));
            Wait(() => ByName<Grid>("NotePanel").IsVisible);
            bool paragraphFormat = System.Windows.Automation.AutomationProperties.GetItemStatus(ByName<Button>("ParagraphFormat")) == "当前格式"
                && !ByName<Button>("IndentButton").IsEnabled;
            ByName<TextBox>("NoteTitle").Text = "图形界面编辑";
            var block = Descendants<TextBox>(ByName<ListBox>("BlockHost")).First();
            string savedIndex = Path.Combine(root, "gui-vault", "catalog.enc");
            byte[] priorIndex = File.ReadAllBytes(savedIndex);
            int edits = 0;
            var typing = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(90) };
            typing.Tick += (_, _) => block.Text = $"持续编辑 {++edits}";
            typing.Start();
            try { Wait(() => edits >= 9 && !File.ReadAllBytes(savedIndex).SequenceEqual(priorIndex)); }
            finally { typing.Stop(); }
            Check(true, "持续输入时自动保存已提交到磁盘");
            block.Text = "验收正文";
            Click(FindButton("待办"));
            Check(paragraphFormat && System.Windows.Automation.AutomationProperties.GetItemStatus(ByName<Button>("TaskFormat")) == "当前格式"
                && ByName<Button>("IndentButton").IsEnabled, "备忘录工具条标记当前格式并按块类型更新缩进按钮");
            var check = Descendants<CheckBox>(ByName<ListBox>("BlockHost")).First();
            check.IsChecked = true;
            Click(ByName<Button>("LockButton"));
            Wait(() => ByName<Grid>("Gate").IsVisible && !ByName<Border>("LockShield").IsVisible);
            Check(ByName<TextBox>("NoteTitle").Text == "" && !ByName<Grid>("Desk").IsVisible,
                "桌面锁定遮挡并清空编辑器");
            var fixtureExtensions = Attachments.Extensions.ToArray();
            var fixtures = new VaultService(new NativeCrypto(), platform).Open(Path.Combine(root, "gui-vault"), Password);
            try
            {
                Guid folder = fixtures.ReadIndex().RootId;
                foreach (string extension in fixtureExtensions)
                    fixtures.ImportAsync(folder, Path.Combine(root, "fixtures", "sample" + extension)).GetAwaiter().GetResult();
            }
            finally { fixtures.LockAsync().GetAwaiter().GetResult(); }
            ByName<PasswordBox>("PasswordInput").Password = Encoding.UTF8.GetString(Wrong);
            Click(ByName<Button>("ConfirmGate"));
            Wait(() => ByName<TextBlock>("GateMessage").Text.Contains("密码不正确", StringComparison.Ordinal));
            ByName<PasswordBox>("PasswordInput").Password = Encoding.UTF8.GetString(Password);
            Click(ByName<Button>("ConfirmGate"));
            Wait(() => ByName<Grid>("Desk").IsVisible);
            ByName<ListBox>("EntryList").SelectedIndex = 0;
            Wait(() => ByName<Grid>("NotePanel").IsVisible);
            Check(ByName<TextBox>("NoteTitle").Text == "图形界面编辑" &&
                Descendants<CheckBox>(ByName<ListBox>("BlockHost")).Single().IsChecked == true,
                "桌面重解锁恢复标题与勾选状态");
            for (int i = 0; i < fixtureExtensions.Length; i++)
            {
                ByName<ListBox>("EntryList").SelectedIndex = i + 1;
                string extension = fixtureExtensions[i];
                Attachments.TryGetKind(extension, out var kind);
                switch (kind)
                {
                    case AttachmentKind.Image:
                        Wait(() => ByName<ScrollViewer>("PictureScroll").IsVisible && ByName<Image>("Picture").Source is not null);
                        break;
                    case AttachmentKind.Text:
                        Wait(() => ByName<TextBox>("TextPreview").IsVisible && ByName<TextBox>("TextPreview").Text.Contains(Marker));
                        break;
                    case AttachmentKind.Pdf:
                        Wait(() => ByName<TextBlock>("PageLabel").Text == "1 / 2");
                        window.UpdateLayout();
                        var fit = ByName<ComboBox>("PdfFitChoice");
                        var picture = ByName<Image>("Picture");
                        bool wholePage = fit.IsVisible && fit.SelectedIndex == 0 && double.IsFinite(picture.MaxHeight);
                        fit.SelectedIndex = 1;
                        window.UpdateLayout();
                        Check(wholePage && double.IsPositiveInfinity(picture.MaxHeight), "PDF 可在整页和页宽之间切换");
                        Click(ByName<Button>("NextPage"));
                        Wait(() => ByName<TextBlock>("PageLabel").Text == "2 / 2");
                        break;
                    case AttachmentKind.Markdown:
                        Wait(() => ByName<RichTextBox>("MarkdownPreview").IsVisible);
                        break;
                    case AttachmentKind.Office:
                        Wait(() => ByName<Border>("OfficePreview").IsVisible &&
                            ByName<TextBlock>("OfficeFileName").Text == "sample" + extension);
                        break;
                }
                Check(ByName<TextBlock>("EntryMetadata").Text.Contains("sample" + extension), "桌面查看 " + extension);
            }
            ByName<ListBox>("EntryList").SelectedIndex = 0;
            Wait(() => ByName<Grid>("NotePanel").IsVisible);
            window.UpdateLayout();
            var image = new RenderTargetBitmap((int)window.ActualWidth, (int)window.ActualHeight,
                96, 96, PixelFormats.Pbgra32);
            image.Render(window);
            string previewPath = Path.Combine(root, "workspace-preview.png");
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(image));
            using (var output = File.Create(previewPath)) encoder.Save(output);
            Check(new FileInfo(previewPath).Length > 1000, "WPF 桌面实际布局与渲染");
            ByName<TextBox>("NoteTitle").Text = "关闭时收尾保存";
            window.Close();
            Wait(() => !window.IsVisible);
            window = OpenWindow();
            Check(ByName<TextBlock>("GateTitle").Text == "解锁工作区" &&
                ByName<PasswordBox>("PasswordInput").Password.Length == 0 &&
                !ByName<Grid>("Desk").IsVisible,
                "正常关闭后重开显示密码页");
            ByName<PasswordBox>("PasswordInput").Password = Encoding.UTF8.GetString(Password);
            Click(ByName<Button>("ConfirmGate"));
            Wait(() => ByName<Grid>("Desk").IsVisible);
            ByName<ListBox>("EntryList").SelectedIndex = 0;
            Wait(() => ByName<Grid>("NotePanel").IsVisible);
            Check(ByName<TextBox>("NoteTitle").Text == "关闭时收尾保存" &&
                Descendants<CheckBox>(ByName<ListBox>("BlockHost")).Single().IsChecked == true,
                "正常关闭收尾保存最新备忘录");
            Click(ByName<Button>("LockButton"));
            Wait(() => ByName<Grid>("Gate").IsVisible && !ByName<Border>("LockShield").IsVisible);
            Click(FindButton("从备份恢复"));
            ByName<TextBox>("BackupInput").Text = Path.Combine(root, "complete.secretbackup");
            ByName<TextBox>("PathInput").Text = Path.Combine(root, "gui-restored");
            string settings = Path.Combine(root, "gui-state", "workspace.path");
            File.Move(settings, settings + ".previous");
            Directory.CreateDirectory(settings);
            ByName<PasswordBox>("PasswordInput").Password = Encoding.UTF8.GetString(Password);
            Click(ByName<Button>("ConfirmGate"));
            Wait(() => Equals(ByName<Button>("ConfirmGate").Content, "重试登记"));
            Check(ByName<StackPanel>("PasswordField").Visibility == Visibility.Collapsed &&
                Directory.Exists(Path.Combine(root, "gui-restored")), "恢复已发布的目录可在同一次会话重试登记");
            Directory.Delete(settings, recursive: false);
            File.Move(settings + ".previous", settings);
            Click(ByName<Button>("ConfirmGate"));
            Wait(() => ByName<Grid>("Desk").IsVisible);
            Check(platform.LoadWorkspace() == Path.Combine(root, "gui-restored") &&
                ByName<TreeView>("FolderTree").Items.Count == 1,
                "桌面恢复只输入一次密码并接管当前工作区");
            VerifyRecycleWindow(window, root);
            VerifyOrganizingWindow(window, root);
            VerifySearchWindow(window, root);
            VerifyEditorRecovery(window, root, platform);
        }
        finally
        {
            if (window.IsVisible)
            {
                window.Close();
                Wait(() => !window.IsVisible);
            }
            app.Shutdown();
        }
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject node) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
        {
            var child = VisualTreeHelper.GetChild(node, i);
            if (child is T found) yield return found;
            foreach (T sub in Descendants<T>(child)) yield return sub;
        }
    }

    private static void Wait(Func<bool> condition)
    {
        var end = DateTime.UtcNow.AddSeconds(20);
        while (!condition())
        {
            if (DateTime.UtcNow > end) throw new TimeoutException("桌面验收未达到预期界面状态。");
            var frame = new DispatcherFrame();
            var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(20) };
            timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; };
            timer.Start();
            Dispatcher.PushFrame(frame);
        }
    }

    private static void FileFixtures(string root, string webp)
    {
        string path = Path.Combine(root, "fixtures");
        Directory.CreateDirectory(path);
        foreach (var ext in Attachments.Extensions)
        {
            string file = Path.Combine(path, "sample" + ext);
            switch (ext)
            {
                case ".pdf": PdfFixture(file); break;
                case ".webp": File.Copy(webp, file); break;
                case ".jpg" or ".jpeg" or ".png" or ".bmp" or ".gif":
                    BitmapEncoder encoder = ext switch
                    {
                        ".jpg" or ".jpeg" => new JpegBitmapEncoder(),
                        ".bmp" => new BmpBitmapEncoder(),
                        ".gif" => new GifBitmapEncoder(),
                        _ => new PngBitmapEncoder()
                    };
                    encoder.Frames.Add(BitmapFrame.Create(BitmapSource.Create(2, 1, 96, 96,
                        PixelFormats.Bgra32, null, new byte[] { 80, 100, 140, 255, 155, 200, 50, 255 }, 8)));
                    using (var output = File.Create(file)) encoder.Save(output);
                    break;
                case ".md":
                    File.WriteAllText(file, "# 验收标题\n\n- [x] 待办\n\n[本地展示](https://example.invalid/)\n");
                    break;
                default: File.WriteAllBytes(file, Encoding.UTF8.GetBytes(Marker + ext)); break;
            }
        }
    }

    private static void PdfFixture(string filename)
    {
        using var stream = File.Create(filename);
        var offsets = new List<long> { 0 };
        void Write(string text) => stream.Write(Encoding.ASCII.GetBytes(text));
        void Object(string text)
        {
            offsets.Add(stream.Position);
            Write($"{offsets.Count - 1} 0 obj\n{text}\nendobj\n");
        }
        Write("%PDF-1.4\n");
        Object("<< /Type /Catalog /Pages 2 0 R >>");
        Object("<< /Type /Pages /Count 2 /Kids [3 0 R 4 0 R] >>");
        Object("<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 200] /Resources << >> /Contents 5 0 R >>");
        Object("<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 200] /Resources << >> /Contents 5 0 R >>");
        const string data = "0 0 1 rg 25 25 100 80 re f\n";
        Object($"<< /Length {data.Length} >>\nstream\n{data}endstream");
        long xref = stream.Position;
        Write($"xref\n0 {offsets.Count}\n0000000000 65535 f \n");
        foreach (long offset in offsets.Skip(1)) Write($"{offset:D10} 00000 n \n");
        Write($"trailer\n<< /Size {offsets.Count} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
    }

    private static void Check(bool result, string label)
    {
        if (!result) throw new Exception("验收失败  " + label);
        passed++;
        Console.WriteLine("OK  " + label);
    }

    private static void Reject<T>(Action action) where T : Exception
    {
        try { action(); } catch (T) { return; }
        throw new Exception("应拒绝操作并抛出 " + typeof(T).Name);
    }

    private static void RejectInvalid(Action action)
    {
        try { action(); }
        catch (Exception ex) when (ex is CryptographicException or InvalidDataException or EndOfStreamException) { return; }
        throw new Exception("应拒绝损坏的备份。");
    }

    private static async Task RejectAsync<T>(Func<Task> action) where T : Exception
    {
        try { await action(); } catch (T) { return; }
        throw new Exception("应拒绝操作并抛出 " + typeof(T).Name);
    }

    private sealed class Signal(Action<TransferProgress> callback) : IProgress<TransferProgress>
    {
        public void Report(TransferProgress value) => callback(value);
    }

    private sealed class FailingPlatform(IVaultPlatform real) : IVaultPlatform
    {
        public volatile bool DenyCatalog;
        public string CanonicalPath(string path) => real.CanonicalPath(path);
        public string CanonicalWorkspacePath(string path) => real.CanonicalWorkspacePath(path);
        public IDisposable AcquireWorkspace(Guid workspace) => real.AcquireWorkspace(workspace);
        public FileStamp? InspectFile(string destination) => real.InspectFile(destination);
        public IStagedDirectory StageDirectory(string destination) => real.StageDirectory(destination);
        public IStagedFile StageFile(string destination, bool containsPlaintext)
        {
            var inner = real.StageFile(destination, containsPlaintext);
            return Path.GetFileName(destination) == "catalog.enc" ? new IndexFile(this, inner) : inner;
        }

        private sealed class IndexFile(FailingPlatform owner, IStagedFile inner) : IStagedFile
        {
            public Stream Content => inner.Content;
            public void Publish(FileStamp? expected)
            {
                if (owner.DenyCatalog) throw new IOException("隔离测试模拟磁盘写入失败。");
                inner.Publish(expected);
            }
            public void Dispose() => inner.Dispose();
        }
    }
}
