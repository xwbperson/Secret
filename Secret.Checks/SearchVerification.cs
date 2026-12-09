using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Secret.App;
using Secret.Core;
using Secret.Windows;

internal static partial class Program
{
    private static async Task VerifySearch(string root)
    {
        var platform = new WindowsVaultPlatform(Path.Combine(root, "search-state"));
        var service = new VaultService(new NativeCrypto(), platform);
        string vaultPath = Path.Combine(root, "search-vault");
        string attachmentPath = Path.Combine(root, "Project-OriginalName.txt");
        File.WriteAllText(attachmentPath, "仅出现在附件正文的内容");
        await using var opened = service.Create(vaultPath, Password);
        Guid home = opened.ReadIndex().RootId;
        Guid projects = await opened.CreateFolderAsync(home, "项目");
        Guid plans = await opened.CreateFolderAsync(projects, "计划");
        Guid note = await opened.CreateNoteAsync(plans);
        opened.Edit(note, new("季度备忘录标题", new NoteDocument(1, [
            new(BlockKind.Paragraph, "段落内的查询词"),
            new(BlockKind.Bullet, "一级", Children: [new(BlockKind.Task, "二级待办事项", true)])
        ])));
        await opened.SaveAsync();
        Guid draft = await opened.CreateNoteAsync(home);
        opened.Edit(draft, new("新草稿标题", new NoteDocument(1, [new(BlockKind.Paragraph, "新草稿正文")])));
        Guid file = await opened.ImportAsync(projects, attachmentPath);
        await opened.RenameEntryAsync(file, "中文显示名称");

        string indexFile = Path.Combine(vaultPath, "catalog.enc");
        byte[] before = File.ReadAllBytes(indexFile);
        var byNoteTitle = (await opened.SearchAsync("  备忘录标题  ")).Single();
        Check(byNoteTitle.Entry.Id == note && byNoteTitle.Location == "工作区 / 项目 / 计划" &&
              (await opened.SearchAsync("待办事项")).Length == 0 && (await opened.SearchAsync("段落内的查询词")).Length == 0,
            "搜索匹配备忘录标题并返回完整路径，忽略正文与嵌套待办");
        Check((await opened.SearchAsync("草稿标题")).Single().Entry.Id == draft &&
              (await opened.SearchAsync("草稿正文")).Length == 0 && opened.HasUnsaved,
            "搜索可以匹配尚未保存的标题");
        var byOriginal = (await opened.SearchAsync("project-originalname")).Single();
        Check(byOriginal.Entry.Id == file && byOriginal.Title == "中文显示名称" && byOriginal.Location == "工作区 / 项目" &&
              (await opened.SearchAsync("中文显示")).Single().Entry.Id == file,
            "附件的原文件名和显示名称均可匹配，英文大小写无关");
        Check((await opened.SearchAsync("仅出现在附件正文的内容")).Length == 0 &&
              (await opened.SearchAsync("  ")).Length == 0 && File.ReadAllBytes(indexFile).SequenceEqual(before),
            "空查询与附件正文不产生结果，搜索保持磁盘索引内容");
        await opened.RecycleEntryAsync(draft);
        Check((await opened.SearchAsync("草稿标题")).Length == 0, "回收站条目不出现在工作区搜索结果");

        Guid unreadable = await opened.CreateNoteAsync(home);
        opened.Edit(unreadable, new("另一篇备忘录标题", NoteDocument.Empty));
        await opened.SaveAsync();
        var corrupted = opened.ReadIndex().Entries.Single(entry => entry.Id == unreadable);
        File.WriteAllBytes(Path.Combine(vaultPath, "objects", corrupted.ObjectId.ToString("N")), [9, 8, 7]);
        var fromCatalog = await opened.SearchAsync("备忘录标题");
        Check(fromCatalog.Select(hit => hit.Entry.Id).ToHashSet().SetEquals([unreadable, note]), "名称搜索不依赖内容对象");
        await RejectAsync<OperationCanceledException>(() => opened.SearchAsync("计划", new CancellationToken(true)));
        await opened.LockAsync();
        await RejectAsync<OperationCanceledException>(() => opened.SearchAsync("计划"));
        Check(true, "搜索遵守取消与会话锁定");
    }

    private static void VerifySearchWindow(MainWindow window, string root)
    {
        T ByName<T>(string name) where T : FrameworkElement => (T)window.FindName(name);
        static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var gate = ByName<Grid>("Gate");
        var desk = ByName<Grid>("Desk");
        var panel = ByName<Border>("SearchPanel");
        var query = ByName<TextBox>("SearchInput");
        var results = ByName<ListBox>("SearchList");
        var search = ByName<Button>("GlobalSearchButton");

        Click(ByName<Button>("LockButton"));
        Wait(() => gate.IsVisible && !ByName<Border>("LockShield").IsVisible);
        var service = new VaultService(new NativeCrypto(), new WindowsVaultPlatform(Path.Combine(root, "gui-state")));
        var seed = service.Open(Path.Combine(root, "gui-restored"), Password);
        Guid home, noteByTitle, nestedNote, file;
        try
        {
            home = seed.ReadIndex().RootId;
            Guid searchSamples = seed.CreateFolderAsync(home, "搜索样例").GetAwaiter().GetResult();
            Guid notes = seed.CreateFolderAsync(searchSamples, "计划").GetAwaiter().GetResult();
            Guid files = seed.CreateFolderAsync(searchSamples, "资料组").GetAwaiter().GetResult();
            noteByTitle = seed.CreateNoteAsync(searchSamples).GetAwaiter().GetResult();
            seed.Edit(noteByTitle, new("界面检索样例计划", NoteDocument.Empty));
            nestedNote = seed.CreateNoteAsync(notes).GetAwaiter().GetResult();
            seed.Edit(nestedNote, new("界面检索样例周会纪要", new NoteDocument(1, [new(BlockKind.Task, "仅正文里的待办", false)])));
            string source = Path.Combine(root, "界面检索样例原件.txt");
            File.WriteAllText(source, "查看附件原文");
            file = seed.ImportAsync(files, source).GetAwaiter().GetResult();
            seed.RenameEntryAsync(file, "扫描资料").GetAwaiter().GetResult();
        }
        finally { seed.LockAsync().GetAwaiter().GetResult(); }
        Unlock();

        Click(search);
        Check(ByName<TextBlock>("SearchMessage").IsVisible && !results.IsVisible, "未输入关键词时显示搜索指引");
        query.Text = "界面检索样例";
        Click(ByName<Button>("SubmitSearchButton"));
        query.Text = "找不到的样例关键字";
        Wait(() => results.IsEnabled && results.Items.Count == 0 && ByName<TextBlock>("SearchMessage").IsVisible);
        Check(ByName<TextBlock>("SearchCount").Text == "0 个结果", "改变关键词后弃用先前查询");
        query.Text = "界面检索样例";
        Wait(() => results.IsEnabled && results.Items.Count == 3);
        window.UpdateLayout();
        Check(panel.IsVisible && !ByName<ListBox>("EntryList").IsVisible &&
              Descendants<TextBlock>(results).Any(text => text.IsVisible && text.Text == "工作区 / 搜索样例 / 计划") &&
              Descendants<TextBlock>(results).Any(text => text.IsVisible && text.Text == "工作区 / 搜索样例 / 资料组"),
            "桌面搜索在一页显示跨目录的结果与实际所在路径");
        Check(Descendants<TextBlock>(results).Any(text => text.IsVisible &&
              text.Text == "原文件名  界面检索样例原件.txt"), "原文件名命中时显示匹配来源");
        query.Focus();
        PressKey(query, Key.Down);
        Check(results.SelectedIndex == 0 && results.IsKeyboardFocusWithin, "搜索框下方向键选中首项并将焦点移入结果");
        PressKey((ListBoxItem)results.ItemContainerGenerator.ContainerFromIndex(0), Key.Up);
        Check(query.IsKeyboardFocused, "搜索首项上方向键返回关键词输入框");

        var surface = (FrameworkElement)window.Content;
        var image = new RenderTargetBitmap((int)Math.Ceiling(surface.ActualWidth), (int)Math.Ceiling(surface.ActualHeight),
            96, 96, PixelFormats.Pbgra32);
        image.Render(surface);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(image));
        using (var output = File.Create(Path.Combine(root, "search-preview.png"))) encoder.Save(output);

        SelectResult(file);
        Click(ByName<Button>("OpenSearchResultButton"));
        Wait(() => ByName<TextBox>("TextPreview").IsVisible);
        Check(!panel.IsVisible && ByName<TextBlock>("FolderHeading").Text == "资料组" &&
              ByName<TextBox>("TextPreview").Text == "查看附件原文", "直接打开附件结果并定位到原目录");

        Click(search);
        Wait(() => results.IsEnabled && results.Items.Count == 3);
        SelectResult(nestedNote);
        PressKey(query, Key.Down);
        PressKey((ListBoxItem)results.ItemContainerGenerator.ContainerFromItem(results.SelectedItem), Key.Enter);
        Wait(() => ByName<TextBox>("NoteTitle").IsVisible);
        Check(ByName<TextBox>("NoteTitle").Text == "界面检索样例周会纪要" && ByName<TextBlock>("FolderHeading").Text == "计划",
            "直接打开由标题匹配的嵌套目录备忘录");

        Click(search);
        Wait(() => results.IsEnabled && results.Items.Count == 3);
        SelectResult(noteByTitle);
        results.SelectedItems.Add(results.Items.Cast<object>().Single(row => RowEntry(row).Id == file));
        Check(ByName<Button>("MoveSearchResultsButton").IsEnabled && ByName<Button>("RecycleSearchResultsButton").IsEnabled &&
              !ByName<Button>("OpenSearchResultButton").IsEnabled &&
              ByName<TextBlock>("SearchSelectedLabel").Text == "已选 2 项", "多选搜索结果时显示数量与批量整理按钮");
        _ = window.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () =>
        {
            var dialog = Application.Current.Windows.OfType<Window>()
                .SingleOrDefault(candidate => candidate.Owner == window && candidate.Title == "移动 2 个条目");
            if (dialog is not null) dialog.DialogResult = true;
        });
        Click(ByName<Button>("MoveSearchResultsButton"));
        Wait(() => results.IsEnabled && results.Items.Count == 3 &&
            results.Items.Cast<object>().Count(row => RowEntry(row).FolderId == home) == 2);
        Check(results.SelectedItems.Count == 2, "批量移动跨目录搜索结果后更新路径并保留选择");

        window.UpdateLayout();
        var tree = ByName<TreeView>("FolderTree");
        var targetFolder = ((TreeViewItem)tree.Items[0]).Items.OfType<TreeViewItem>()
            .Single(item => Equals(item.Header, "搜索样例"));
        var targetHeader = HeaderOf(targetFolder);
        var drag = LocalMove(window, null, [noteByTitle, file], false);
        Drop(targetHeader, drag, DragDropEffects.Move, new Point(30, targetHeader.ActualHeight / 2), DragDrop.PreviewDropEvent);
        Wait(() => results.IsEnabled && results.Items.Cast<object>().Count(row => RowEntry(row).FolderId == (Guid)targetFolder.Tag) == 2);
        Check(results.SelectedItems.Count == 2 && panel.IsVisible, "搜索结果可整组拖到目录并保留搜索视图");

        double width = window.Width, height = window.Height;
        window.Width = window.MinWidth;
        window.Height = window.MinHeight;
        window.UpdateLayout();
        var recycle = ByName<Button>("RecycleSearchResultsButton");
        var edge = recycle.TranslatePoint(new Point(recycle.ActualWidth, 0), surface);
        Check(edge.X <= surface.ActualWidth && results.ActualHeight > 150, "最小窗口内可完整使用搜索整理按钮");
        window.Width = width;
        window.Height = height;

        results.SelectAll();
        Click(recycle);
        Wait(() => results.IsEnabled && results.Items.Count == 0 && ByName<TextBlock>("SearchMessage").IsVisible);
        Click(ByName<Button>("TrashButton"));
        Wait(() => ByName<ListBox>("TrashList").IsVisible);
        Check(ByName<ListBox>("TrashList").Items.Count == 3 && !panel.IsVisible,
            "搜索结果可整组选入回收站并从活动搜索移除");

        var trash = ByName<ListBox>("TrashList");
        trash.UnselectAll();
        trash.SelectedItems.Add(trash.Items[1]);
        trash.SelectedItems.Add(trash.Items[2]);
        Click(search);
        Check(Equals(ByName<Button>("CloseSearchButton").Content, "返回回收站"), "搜索返回按钮显示原来的回收站位置");
        PressKey(query, Key.Escape);
        Check(trash.IsVisible && trash.SelectedItems.Count == 2 && trash.SelectedItems.Contains(trash.Items[1]) &&
              trash.SelectedItems.Contains(trash.Items[2]), "从搜索回到回收站恢复原多选项");
        Click(search);
        query.Text = "锁定时清空的关键词";
        Click(ByName<Button>("LockButton"));
        Wait(() => gate.IsVisible && !ByName<Border>("LockShield").IsVisible);
        Check(!panel.IsVisible && query.Text.Length == 0 && results.Items.Count == 0,
            "锁定时清空搜索框和结果并取消待执行查询");
        Unlock();

        void SelectResult(Guid id)
        {
            results.UnselectAll();
            results.SelectedItem = results.Items.Cast<object>().Single(row => RowEntry(row).Id == id);
        }

        void Unlock()
        {
            ByName<PasswordBox>("PasswordInput").Password = Encoding.UTF8.GetString(Password);
            Click(ByName<Button>("ConfirmGate"));
            Wait(() => desk.IsVisible);
        }
    }
}
