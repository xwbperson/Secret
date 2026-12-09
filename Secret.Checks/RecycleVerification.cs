using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Secret.App;
using Secret.Core;
using Secret.Windows;

internal static partial class Program
{
    private static async Task VerifyRecycle(string root)
    {
        var platform = new FailingPlatform(new WindowsVaultPlatform(Path.Combine(root, "recycle-state")));
        var service = new VaultService(new NativeCrypto(), platform);
        string vaultPath = Path.Combine(root, "recycle-vault");
        await using var opened = service.Create(vaultPath, Password);
        Guid rootId = opened.ReadIndex().RootId;
        Guid project = await opened.CreateFolderAsync(rootId, "本地计划");
        Guid materials = await opened.CreateFolderAsync(project, "材料");
        Guid empty = await opened.CreateFolderAsync(materials, "空目录");
        Guid note = await opened.CreateNoteAsync(project);
        Guid activePin = await opened.CreateNoteAsync(rootId);
        string source = Path.Combine(root, "fixtures", "sample.txt");
        byte[] original = File.ReadAllBytes(source);
        Guid separate = await opened.ImportAsync(project, source);
        Guid nestedFile = await opened.ImportAsync(materials, source);
        Guid purged = await opened.ImportAsync(rootId, source);
        Guid purgedObject = opened.ReadIndex().Entries.Single(entry => entry.Id == purged).ObjectId;

        await RejectAsync<ArgumentException>(() => opened.SetNotePinnedAsync(separate, true));
        await RejectAsync<ArgumentException>(() => opened.RecycleFolderAsync(rootId));
        await opened.SetNotePinnedAsync(note, true);
        await opened.SetNotePinnedAsync(activePin, true);
        Check(opened.ReadIndex().Version == 2 && opened.ReadIndex().Entries.Count(entry => entry.IsPinned) == 2,
            "置顶只支持备忘录，根目录不能移入回收站");

        string noteTitle = Marker + "回收站草稿";
        opened.Edit(note, new(noteTitle, new NoteDocument(1, [new(BlockKind.Task, "保存最新待办", true)])));
        platform.DenyCatalog = true;
        try { await RejectAsync<IOException>(() => opened.RecycleFolderAsync(project)); }
        finally { platform.DenyCatalog = false; }
        var failed = opened.ReadIndex();
        Check(failed.Folders.Any(folder => folder.Id == project) && failed.Trash.Length == 0 &&
              (await opened.ReadNoteAsync(note)).Title == noteTitle, "保存失败时保留目录和最新草稿");

        await opened.RecycleEntryAsync(separate);
        await opened.RecycleFolderAsync(project);
        await opened.RecycleEntryAsync(purged);
        var recycled = opened.ReadIndex();
        var folderItem = recycled.Trash.Single(item => item.Id == project);
        Check(recycled.Folders.Length == 1 && recycled.Entries.Single().Id == activePin &&
              folderItem.Folders.Any(folder => folder.Id == empty) && folderItem.Entries.Length == 2 &&
              folderItem.Entries.Single(entry => entry.Id == note) is { IsPinned: true } pinned && pinned.Title == noteTitle,
            "目录整棵移入回收站，保留空子目录、最新草稿和置顶");
        Check(recycled.Trash.Single(item => item.Id == separate).OriginalLocation == "工作区 / 本地计划",
            "单独移入回收站的附件保留原路径");
        await RejectAsync<IOException>(() => opened.ReadNoteAsync(note));
        await RejectAsync<IOException>(() => opened.ExportAsync(nestedFile, Path.Combine(root, "recycled.txt")));
        Check(!File.Exists(Path.Combine(root, "recycled.txt")) &&
              File.ReadAllBytes(Path.Combine(vaultPath, "catalog.enc")).AsSpan().IndexOf(Encoding.UTF8.GetBytes(noteTitle)) < 0,
            "回收站内容从活动条目移除，原位置和标题仍在密文索引中");

        string backup = Path.Combine(root, "recycle-snapshot.secretbackup");
        string objectFile = Path.Combine(vaultPath, "objects", purgedObject.ToString("N"));
        using (var started = new ManualResetEventSlim())
        using (var allowBackup = new ManualResetEventSlim())
        {
            Task archiving = opened.BackupAsync(backup, progress: new Signal(report =>
            {
                if (report.Completed != 1) return;
                started.Set();
                if (!allowBackup.Wait(TimeSpan.FromSeconds(20))) throw new TimeoutException("回收站备份快照验证超时。");
            }));
            try
            {
                if (!await Task.Run(() => started.Wait(TimeSpan.FromSeconds(15))))
                    throw new TimeoutException("备份未开始读取快照。");
                await opened.PurgeRecycledAsync(purged);
                Check(!opened.ReadIndex().Trash.Any(item => item.Id == purged) && File.Exists(objectFile),
                    "永久删除立即移除记录，正在导出的快照仍可读取原对象");
            }
            finally
            {
                allowBackup.Set();
                await archiving;
            }
        }
        var locked = await opened.LockAsync();
        Check(locked.UnsavedNotes == 0 && locked.Error is null && !File.Exists(objectFile),
            "锁定时清理永久删除的加密对象");

        await using (var reopened = service.Open(vaultPath, Password))
        {
            Check(reopened.ReadIndex().Trash.Length == 2 &&
                  reopened.ReadIndex().Entries.Single(entry => entry.Id == activePin).IsPinned,
                "重新解锁保留回收站和活动备忘录的置顶");
            Guid replacement = await reopened.CreateFolderAsync(rootId, "本地计划");
            var restored = await reopened.RestoreRecycledAsync(project);
            Check(restored.Name == "本地计划 (2)" && restored.FolderId == rootId &&
                  reopened.ReadIndex().Folders.Any(folder => folder.Id == replacement && folder.Name == "本地计划") &&
                  reopened.ReadIndex().Folders.Any(folder => folder.Id == empty && folder.ParentId == materials),
                "还原同名目录时保留双方及原有层级");
            var body = await reopened.ReadNoteAsync(note);
            Check(body.Title == noteTitle && body.Body.Blocks.Single().Checked == true &&
                  reopened.ReadIndex().Entries.Single(entry => entry.Id == note).IsPinned &&
                  (await reopened.ReadPreviewAsync(nestedFile, 1024)).SequenceEqual(original),
                "还原目录保留置顶、待办和附件原始字节");
            var attachment = await reopened.RestoreRecycledAsync(separate);
            Check(attachment.FolderId == project && attachment.Location == "工作区 / 本地计划 (2)" &&
                  (await reopened.ReadPreviewAsync(separate, 1024)).SequenceEqual(original),
                "原父目录恢复后，单独删除的附件按目录标识回到原处");
            await reopened.SetNotePinnedAsync(note, false);
            Check(reopened.ReadIndex().Entries.Single(entry => entry.Id == note).IsPinned == false,
                "还原后的备忘录可以取消置顶");
        }

        using var prepared = service.PrepareRestore(backup, Path.Combine(root, "recycle-restored"), Password);
        await using var recovered = prepared.Publish();
        var index = recovered.ReadIndex();
        Check(index.Trash.Length == 3 && index.Trash.Any(item => item.Id == purged) &&
              index.Entries.Single(entry => entry.Id == activePin).IsPinned,
            "整库备份恢复回收站与置顶，保留导出时点");
        var fallback = await recovered.RestoreRecycledAsync(separate);
        Check(fallback.FolderId == rootId && (await recovered.ReadPreviewAsync(separate, 1024)).SequenceEqual(original),
            "原目录暂不可用时还原到工作区根目录");
        await recovered.RestoreRecycledAsync(project);
        Check((await recovered.ReadNoteAsync(note)).Title == noteTitle &&
              (await recovered.ReadPreviewAsync(nestedFile, 1024)).SequenceEqual(original),
            "还原备份后仍能取回回收站里的最新备忘录和附件");
    }

    private static void VerifyRecycleWindow(MainWindow window, string root)
    {
        T ByName<T>(string name) where T : FrameworkElement => (T)window.FindName(name);
        static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        static void Choose(Button button, string label)
        {
            Click(button);
            var menu = button.ContextMenu ?? throw new InvalidOperationException("条目菜单未出现。");
            var item = menu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, label) && item.IsEnabled);
            item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            menu.IsOpen = false;
        }

        var list = ByName<ListBox>("EntryList");
        var title = ByName<TextBox>("NoteTitle");
        int before = list.Items.Count;
        void AppendNote(string name, int total)
        {
            Click(ByName<Button>("NewNoteButton"));
            Wait(() => list.Items.Count == total && title.IsVisible && title.Text == "未命名备忘录");
            title.Text = name;
        }
        AppendNote("未置顶的便笺", before + 1);
        AppendNote("需要置顶的便笺", before + 2);
        int originalIndex = list.SelectedIndex;
        var entryActions = ByName<Button>("EntryMenuButton");
        Choose(entryActions, "置顶");
        Wait(() => list.SelectedIndex == 0);
        window.UpdateLayout();
        Check(originalIndex > 0 && title.Text == "需要置顶的便笺" &&
              Descendants<TextBlock>(list).Any(text => text.IsVisible && text.Text == "置顶  ·  备忘录"),
            "桌面置顶将备忘录排在该目录首位并显示标记");
        Choose(entryActions, "取消置顶");
        Wait(() => list.SelectedIndex == originalIndex);
        Check(title.Text == "需要置顶的便笺", "取消置顶恢复条目原排序和当前编辑");
        Choose(entryActions, "置顶");
        Wait(() => list.SelectedIndex == 0);
        string recycledTitle = "需要置顶的便笺（刚修改）" + new string('长', 220);
        title.Text = recycledTitle;
        Choose(entryActions, "移到回收站");
        Wait(() => list.Items.Count == before + 1 && !title.IsVisible);

        Click(ByName<Button>("TrashButton"));
        var trash = ByName<ListBox>("TrashList");
        Wait(() => trash.IsVisible && trash.Items.Count == 1);
        Check(!list.IsVisible && !ByName<Button>("NewNoteButton").IsEnabled &&
              ByName<Button>("RestoreTrashButton").IsEnabled && ByName<Button>("PurgeTrashButton").IsEnabled,
            "桌面回收站切换视图并提供还原和永久删除");
        var canvas = (FrameworkElement)window.Content;
        window.UpdateLayout();
        var image = new RenderTargetBitmap((int)Math.Ceiling(canvas.ActualWidth), (int)Math.Ceiling(canvas.ActualHeight),
            96, 96, PixelFormats.Pbgra32);
        image.Render(canvas);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(image));
        using (var output = File.Create(Path.Combine(root, "recycle-preview.png"))) encoder.Save(output);

        double width = window.Width;
        double height = window.Height;
        window.Width = window.MinWidth;
        window.Height = window.MinHeight;
        window.UpdateLayout();
        var purge = ByName<Button>("PurgeTrashButton");
        var rightEdge = purge.TranslatePoint(new Point(purge.ActualWidth, 0), canvas);
        Check(purge.IsVisible && rightEdge.X <= canvas.ActualWidth && trash.ActualHeight > 160,
            "最小窗口仍可使用回收站列表和操作按钮");
        bool warningReadable = false;
        _ = window.Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.ApplicationIdle, () =>
        {
            var dialog = window.OwnedWindows.Cast<Window>().Single(w => w.Title == "确认永久删除");
            dialog.UpdateLayout();
            var labels = Descendants<TextBlock>(dialog).ToArray();
            var header = labels.Single(t => t.Text.Contains(recycledTitle, StringComparison.Ordinal));
            var warning = labels.Single(t => t.Text.StartsWith("删除后无法", StringComparison.Ordinal));
            var safe = Descendants<Button>(dialog).Single(b => b.IsCancel);
            warningReadable = warning.ActualHeight >= 18 && header.ActualHeight <= 44 && safe.IsDefault &&
                              Equals(header.ToolTip, header.Text) &&
                              warning.TranslatePoint(new Point(), dialog).Y + 18 < safe.TranslatePoint(new Point(), dialog).Y;
            dialog.Close();
        });
        Click(purge);
        Check(warningReadable && trash.Items.Count == 1, "长标题永久删除对话框完整显示后果并可安全取消");
        window.Width = width;
        window.Height = height;

        Click(ByName<Button>("LockButton"));
        Wait(() => ByName<Grid>("Gate").IsVisible && !ByName<Border>("LockShield").IsVisible);
        Check(!ByName<Border>("TrashPanel").IsVisible && trash.Items.Count == 0,
            "回收站打开时锁定立即遮挡并清空列表");
        ByName<PasswordBox>("PasswordInput").Password = Encoding.UTF8.GetString(Password);
        Click(ByName<Button>("ConfirmGate"));
        Wait(() => ByName<Grid>("Desk").IsVisible);
        Click(ByName<Button>("TrashButton"));
        Wait(() => trash.IsVisible && trash.Items.Count == 1);
        Click(ByName<Button>("RestoreTrashButton"));
        Wait(() => trash.Items.Count == 0 && ByName<TextBlock>("TrashEmpty").IsVisible);
        var rootFolder = (TreeViewItem)ByName<TreeView>("FolderTree").Items[0];
        rootFolder.IsSelected = true;
        Wait(() => list.IsVisible && list.Items.Count == before + 2);
        list.SelectedIndex = 0;
        Wait(() => title.IsVisible);
        Check(title.Text == recycledTitle,
            "桌面还原后回到原目录，最近修改与置顶一起恢复");

        rootFolder = (TreeViewItem)ByName<TreeView>("FolderTree").Items[0];
        int directoryCount = rootFolder.Items.Count;
        var folder = (TreeViewItem)rootFolder.Items[0];
        folder.IsSelected = true;
        Choose(ByName<Button>("FolderMenuButton"), "移到回收站");
        Wait(() => ((TreeViewItem)ByName<TreeView>("FolderTree").Items[0]).Items.Count == directoryCount - 1);
        Click(ByName<Button>("TrashButton"));
        Wait(() => trash.IsVisible && trash.Items.Count == 1);
        Click(ByName<Button>("RestoreTrashButton"));
        Wait(() => trash.Items.Count == 0 &&
            ((TreeViewItem)ByName<TreeView>("FolderTree").Items[0]).Items.Count == directoryCount);
        Check(ByName<TextBlock>("TrashEmpty").IsVisible, "桌面目录菜单支持整棵移入及还原");
    }
}
