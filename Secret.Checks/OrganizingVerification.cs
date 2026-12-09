using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using Secret.App;
using Secret.Core;
using Secret.Windows;

internal static partial class Program
{
    private static async Task VerifyOrganizing(string root)
    {
        var platform = new FailingPlatform(new WindowsVaultPlatform(Path.Combine(root, "organizing-state")));
        var service = new VaultService(new NativeCrypto(), platform);
        string vaultPath = Path.Combine(root, "organizing-vault");
        string source = Path.Combine(root, "fixtures", "sample.txt");
        await using var opened = service.Create(vaultPath, Password);
        Guid home = opened.ReadIndex().RootId;
        Guid a = await opened.CreateFolderAsync(home, "甲");
        Guid b = await opened.CreateFolderAsync(home, "乙");
        Guid c = await opened.CreateFolderAsync(home, "丙");
        Guid child = await opened.CreateFolderAsync(a, "下级");
        await opened.PlaceFolderAsync(c, home, a);
        Check(OrderedFolders(opened, home).SequenceEqual(new[] { c, a, b }), "目录按拖放位置手动排序");
        await RejectAsync<ArgumentException>(() => opened.PlaceFolderAsync(a, child));
        await opened.PlaceFolderAsync(a, b);
        Check(OrderedFolders(opened, home).SequenceEqual(new[] { c, b }) &&
              OrderedFolders(opened, b).SequenceEqual(new[] { a }) &&
              OrderedFolders(opened, a).SequenceEqual(new[] { child }), "跨目录移动保留子树并拒绝形成环");

        Guid first = await opened.CreateNoteAsync(a);
        Guid second = await opened.CreateNoteAsync(a);
        Guid third = await opened.CreateNoteAsync(a);
        Guid file = await opened.ImportAsync(a, source);
        await opened.MoveEntriesAsync([third, second], a, first);
        Check(OrderedEntries(opened, a).SequenceEqual(new[] { second, third, first, file }),
            "多选拖拽排序保持选中条目原相对顺序");
        await opened.SetNotePinnedAsync(first, true);
        await opened.SetNotePinnedAsync(second, true);
        await opened.MoveEntriesAsync([first], a, second);
        Check(OrderedEntries(opened, a).SequenceEqual(new[] { first, second, third, file }),
            "置顶备忘录也可在置顶区域内调整顺序");
        await RejectAsync<ArgumentException>(() => opened.MoveEntriesAsync([file], a, first));
        await RejectAsync<IOException>(() => opened.MoveEntriesAsync([first, Guid.NewGuid()], b));
        Check(OrderedEntries(opened, a).SequenceEqual(new[] { first, second, third, file }) &&
              OrderedEntries(opened, b).Length == 0, "排序位置或批量条目无效时保持原数据");

        Guid existing = await opened.CreateNoteAsync(b);
        await opened.MoveEntriesAsync([third, file], b);
        Check(OrderedEntries(opened, b).SequenceEqual(new[] { existing, third, file }) &&
              OrderedEntries(opened, a).SequenceEqual(new[] { first, second }), "批量移动在目标目录按原顺序追加");

        string incoming = Path.Combine(root, "导入样例");
        string nested = Directory.CreateDirectory(Path.Combine(incoming, "图与文")).FullName;
        Directory.CreateDirectory(Path.Combine(nested, "空目录"));
        File.Copy(source, Path.Combine(incoming, "说明.txt"));
        byte[] picture = File.ReadAllBytes(Path.Combine(root, "fixtures", "sample.png"));
        File.WriteAllBytes(Path.Combine(nested, "样图.png"), picture);
        File.WriteAllText(Path.Combine(nested, "跳过.sample"), Marker);
        Guid namesake = await opened.CreateFolderAsync(home, "导入样例");
        var ingested = await opened.ImportPathsAsync(home, [incoming, vaultPath]);
        var index = opened.ReadIndex();
        Folder group = index.Folders.Single(folder => folder.ParentId == home && folder.Name == "导入样例 (2)");
        Folder media = index.Folders.Single(folder => folder.ParentId == group.Id && folder.Name == "图与文");
        Entry imported = index.Entries.Single(entry => entry.FolderId == media.Id);
        Check(ingested is { Files: 2, Folders: 3, Skipped: 2 } &&
              index.Folders.Any(folder => folder.Id == namesake) &&
              index.Folders.Any(folder => folder.ParentId == media.Id && folder.Name == "空目录") &&
              (await opened.ReadPreviewAsync(imported.Id, 4096)).SequenceEqual(picture) &&
              File.ReadAllBytes(Path.Combine(nested, "样图.png")).SequenceEqual(picture),
            "拖入目录保留结构和空目录、跳过不支持的文件与当前库，并保留源文件");
        using (var cancel = new CancellationTokenSource())
        {
            await RejectAsync<OperationCanceledException>(() => opened.ImportPathsAsync(c, [source, source], cancel.Token,
                new Signal(_ => cancel.Cancel())));
            Check(OrderedEntries(opened, c).Length == 1, "中途取消导入后保留已提交项并停止后续文件");
        }

        opened.Edit(first, new("批量整理保留草稿", NoteDocument.Empty));
        platform.DenyCatalog = true;
        try { await RejectAsync<IOException>(() => opened.RecycleEntriesAsync([first, second])); }
        finally { platform.DenyCatalog = false; }
        Check(opened.ReadIndex().Trash.Length == 0 && OrderedEntries(opened, a).Length == 2,
            "批量回收遇到写入失败时保留全部已选条目");
        await opened.RecycleEntriesAsync([first, second]);
        await opened.RecycleFolderAsync(a);
        await opened.RestoreRecycledManyAsync([first, a, second]);
        Check(OrderedFolders(opened, b).Contains(a) && OrderedEntries(opened, a).SequenceEqual(new[] { first, second }) &&
              (await opened.ReadNoteAsync(first)).Title == "批量整理保留草稿",
            "批量还原能够先还原原目录并保留备忘录排序和草稿");

        var expected = OrderedEntries(opened, b);
        string backup = Path.Combine(root, "organizing.secretbackup");
        await opened.BackupAsync(backup);
        await opened.LockAsync();
        await using (var reopened = service.Open(vaultPath, Password))
            Check(OrderedEntries(reopened, b).SequenceEqual(expected) && OrderedFolders(reopened, home)[0] == c,
                "手动目录与条目顺序锁定重开后保留");
        using var prepared = service.PrepareRestore(backup, Path.Combine(root, "organizing-restored"), Password);
        await using var restored = prepared.Publish();
        Check(OrderedEntries(restored, b).SequenceEqual(expected) && OrderedFolders(restored, home)[0] == c,
            "备份恢复时保留手动排序");

        static Guid[] OrderedFolders(VaultSession session, Guid parent) => session.ReadIndex().Folders
            .Where(folder => folder.ParentId == parent).OrderBy(folder => folder.Order).Select(folder => folder.Id).ToArray();
        static Guid[] OrderedEntries(VaultSession session, Guid parent) => session.ReadIndex().Entries
            .Where(entry => entry.FolderId == parent).OrderByDescending(entry => entry.IsPinned)
            .ThenBy(entry => entry.Order).Select(entry => entry.Id).ToArray();
    }

    private static void VerifyOrganizingWindow(MainWindow window, string root)
    {
        T ByName<T>(string name) where T : FrameworkElement => (T)window.FindName(name);
        static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

        var tree = ByName<TreeView>("FolderTree");
        var rootFolder = (TreeViewItem)tree.Items[0];
        rootFolder.IsSelected = true;
        var list = ByName<ListBox>("EntryList");
        var trash = ByName<ListBox>("TrashList");
        Wait(() => list.IsVisible && list.Items.Count >= 2);
        int count = list.Items.Count;
        list.UnselectAll();
        list.SelectedItems.Add(list.Items[0]);
        list.SelectedItems.Add(list.Items[1]);
        var multiple = ByName<StackPanel>("MultiEntryPanel");
        Check(multiple.IsVisible && ByName<TextBlock>("MultiEntryCount").Text == "已选择 2 个条目" &&
              !ByName<Grid>("NotePanel").IsVisible, "桌面多选时显示批量整理入口");
        Click(Descendants<Button>(multiple).Single(button => Equals(button.Content, "移到回收站")));
        Wait(() => list.Items.Count == count - 2 && !multiple.IsVisible);
        Click(ByName<Button>("TrashButton"));
        Wait(() => trash.IsVisible && trash.Items.Count == 2);
        trash.SelectAll();
        Click(ByName<Button>("RestoreTrashButton"));
        Wait(() => trash.Items.Count == 0);
        ((TreeViewItem)tree.Items[0]).IsSelected = true;
        Wait(() => list.IsVisible && list.Items.Count == count);
        Check(!ByName<Border>("TrashPanel").IsVisible, "桌面批量回收后可在回收站多选还原");

        string dropped = Directory.CreateDirectory(Path.Combine(root, "拖放样例")).FullName;
        string source = Path.Combine(dropped, "拖入.txt");
        File.Copy(Path.Combine(root, "fixtures", "sample.txt"), source);
        var data = new DataObject(DataFormats.FileDrop, new[] { dropped });
        var pane = ByName<Border>("DocumentPane");
        window.UpdateLayout();
        Check(Drop(pane, data, DragDropEffects.Copy | DragDropEffects.Move, new Point(25, 25), DragDrop.PreviewDragOverEvent) ==
              DragDropEffects.Copy, "资源管理器拖入仅接受复制效果");
        int foldersBefore = ((TreeViewItem)tree.Items[0]).Items.Count;
        Drop(pane, data, DragDropEffects.Copy | DragDropEffects.Move, new Point(25, 25), DragDrop.PreviewDropEvent);
        Wait(() => ((TreeViewItem)tree.Items[0]).Items.Count == foldersBefore + 1);
        var imported = ((TreeViewItem)tree.Items[0]).Items.OfType<TreeViewItem>().Single(item => Equals(item.Header, "拖放样例"));
        imported.IsSelected = true;
        Wait(() => list.Items.Count == 1);
        list.SelectedIndex = 0;
        Wait(() => ByName<TextBox>("TextPreview").IsVisible);
        Check(File.Exists(source) && ByName<TextBox>("TextPreview").Text.Contains(Marker),
            "桌面拖放导入真实目录后可以直接打开原件内容");

        var extra = new DataObject(DataFormats.FileDrop, new[]
        {
            Path.Combine(root, "fixtures", "sample.csv"), Path.Combine(root, "fixtures", "sample.json")
        });
        Drop(pane, extra, DragDropEffects.Copy, new Point(25, 25), DragDrop.PreviewDropEvent);
        Wait(() => list.Items.Count == 3);
        window.UpdateLayout();
        var anchor = (ListBoxItem)list.ItemContainerGenerator.ContainerFromIndex(0);
        Entry moving = RowEntry(list.Items[2]);
        var sort = LocalMove(window, null, [moving.Id], moving.IsPinned);
        Check(anchor.AllowDrop && Drop(anchor, sort, DragDropEffects.Move, new Point(20, 2), DragDrop.PreviewDragOverEvent) ==
              DragDropEffects.Move, "桌面条目在行边缘接受排序落点");
        Drop(anchor, sort, DragDropEffects.Move, new Point(20, 2), DragDrop.PreviewDropEvent);
        Wait(() => RowEntry(list.Items[0]).Id == moving.Id);
        Check(RowEntry(list.Items[1]).OriginalName == "拖入.txt", "桌面拖放确实按落点更新条目顺序");

        Guid[] toMove = list.Items.Cast<object>().Take(2).Select(row => RowEntry(row).Id).ToArray();
        rootFolder = (TreeViewItem)tree.Items[0];
        var toRoot = LocalMove(window, null, toMove, false);
        var rootHeader = HeaderOf(rootFolder);
        Drop(rootHeader, toRoot, DragDropEffects.Move, new Point(35, rootHeader.ActualHeight / 2), DragDrop.PreviewDropEvent);
        Wait(() => list.Items.Count == 1);
        rootFolder.IsSelected = true;
        Wait(() => list.Items.Count == count + 2);
        Check(toMove.All(id => list.Items.Cast<object>().Any(row => RowEntry(row).Id == id)),
            "桌面把多项拖到目录行后整组移入目标");

        window.UpdateLayout();
        var firstDirectory = (TreeViewItem)rootFolder.Items[0];
        Guid movedFolder = (Guid)imported.Tag;
        var folderMove = LocalMove(window, movedFolder, [], null);
        Drop(HeaderOf(firstDirectory), folderMove, DragDropEffects.Move, new Point(35, 2), DragDrop.PreviewDropEvent);
        Wait(() => Equals(((TreeViewItem)((TreeViewItem)tree.Items[0]).Items[0]).Tag, movedFolder));
        Check(true, "桌面目录行的上边缘把目录插到同级项之前");
    }

    // Construct routed drop events on the test window without using the desktop's mouse.
    private static DragDropEffects Drop(FrameworkElement target, IDataObject data, DragDropEffects allowed,
        Point at, RoutedEvent kind)
    {
        var constructor = typeof(DragEventArgs).GetConstructor(BindingFlags.Instance | BindingFlags.NonPublic,
            binder: null, [typeof(IDataObject), typeof(DragDropKeyStates), typeof(DragDropEffects), typeof(DependencyObject), typeof(Point)],
            modifiers: null) ?? throw new InvalidOperationException("无法构造 WPF 拖放验收事件。");
        var args = (DragEventArgs)constructor.Invoke([data, DragDropKeyStates.LeftMouseButton, allowed, target, at]);
        args.RoutedEvent = kind;
        target.RaiseEvent(args);
        return args.Effects;
    }

    private static Entry RowEntry(object row) => (Entry)row.GetType().GetProperty("Entry")!.GetValue(row)!;
    private static FrameworkElement HeaderOf(TreeViewItem item) => (FrameworkElement)item.Template.FindName("FolderHeader", item);

    private static IDataObject LocalMove(MainWindow window, Guid? folder, Guid[] entries, bool? pinned)
    {
        // Supply the in-process payload that the mouse gesture gives to WPF.
        const BindingFlags fields = BindingFlags.NonPublic | BindingFlags.Instance;
        var windowType = typeof(MainWindow);
        var stateType = windowType.GetNestedType("WorkspaceDrag", BindingFlags.NonPublic)!;
        int epoch = (int)windowType.GetField("uiEpoch", fields)!.GetValue(window)!;
        object state = Activator.CreateInstance(stateType, folder, entries, pinned, epoch)!;
        windowType.GetField("runningDrag", fields)!.SetValue(window, state);
        string token = (string)stateType.GetProperty("Token")!.GetValue(state)!;
        return new DataObject("Secret.WorkspaceMove", token);
    }
}
