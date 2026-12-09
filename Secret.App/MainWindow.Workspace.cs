using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using Secret.Core;

namespace Secret.App;

public partial class MainWindow
{
    private CancellationTokenSource? transferCancellation;
    private bool savingNotes;

    private void RefreshWorkspace(bool rebuildFolders, Guid? select = null, bool focusNewTitle = false)
    {
        if (session is not { } opened) return;
        catalog = opened.ReadIndex();
        if (!catalog.Folders.Any(folder => folder.Id == folderId))
        {
            folderId = catalog.RootId;
            rebuildFolders = true;
        }
        var expected = SelectedEntryIds().ToHashSet();
        rebuilding = true;
        try
        {
            if (rebuildFolders)
            {
                var expanded = new HashSet<Guid>();
                foreach (TreeViewItem item in FolderTree.Items) Capture(item);
                FolderTree.Items.Clear();
                var children = catalog.Folders.Where(f => f.ParentId.HasValue).ToLookup(f => f.ParentId!.Value);
                var selectedPath = new HashSet<Guid>();
                var byId = catalog.Folders.ToDictionary(f => f.Id);
                for (Guid? cursor = folderId; cursor is Guid id; cursor = byId[id].ParentId) selectedPath.Add(id);
                var root = Node(byId[catalog.RootId]);
                FolderTree.Items.Add(root);
                if (!ShowingTrash && !ShowingSearch) Reveal(root);
                void Capture(TreeViewItem item)
                {
                    if (item.IsExpanded && item.Tag is Guid id) expanded.Add(id);
                    foreach (TreeViewItem child in item.Items) Capture(child);
                }
                TreeViewItem Node(Folder folder)
                {
                    var item = new TreeViewItem { Tag = folder.Id, Header = folder.Name };
                    item.IsExpanded = expanded.Contains(folder.Id) || selectedPath.Contains(folder.Id);
                    foreach (Folder child in children[folder.Id].OrderBy(f => f.Order))
                        item.Items.Add(Node(child));
                    return item;
                }
                void Reveal(TreeViewItem item)
                {
                    if (Equals(item.Tag, folderId))
                    {
                        item.IsSelected = true;
                        if (select.HasValue) item.BringIntoView();
                    }
                    foreach (TreeViewItem child in item.Items) Reveal(child);
                }
            }
            if (!ShowingTrash && !ShowingSearch)
            {
                FolderHeading.Text = catalog.Folders.Single(folder => folder.Id == folderId).Name;
                bool replaced = deskView.ReadFolder(opened, catalog, folderId);
                if (select is Guid requested)
                {
                    var target = deskView.Entries.FirstOrDefault(row => row.Entry.Id == requested);
                    if (EntryList.SelectedItems.Count != 1 || !ReferenceEquals(EntryList.SelectedItem, target))
                    {
                        EntryList.UnselectAll();
                        EntryList.SelectedItem = target;
                    }
                }
                else if (replaced)
                {
                    foreach (var row in deskView.Entries)
                        if (expected.Contains(row.Entry.Id)) EntryList.SelectedItems.Add(row);
                }
            }
        }
        finally { rebuilding = false; }
        if (ShowingTrash)
        {
            RefreshTrash(catalog);
            return;
        }
        if (ShowingSearch)
        {
            ScheduleSearch(clearResults: false);
            return;
        }
        ShowEntrySelection(select, focusNewTitle);
    }

    private void FolderSelected(object sender, RoutedPropertyChangedEventArgs<object> args)
    {
        if (rebuilding || session is null || args.NewValue is not TreeViewItem { Tag: Guid id }) return;
        folderId = id;
        if (ShowingTrash) SetTrashView(false);
        if (ShowingSearch) HideSearch();
        RefreshWorkspace(rebuildFolders: false);
    }

    private ListBox CurrentEntryList => ShowingSearch ? SearchList : EntryList;

    private Guid[] SelectedEntryIds() => CurrentEntryList.SelectedItems.OfType<ItemRow>().Select(row => row.Entry.Id).ToArray();

    private void EntrySelected(object sender, SelectionChangedEventArgs args)
    {
        if (rebuilding || session is null || ShowingTrash || ShowingSearch) return;
        ShowEntrySelection();
    }

    private void ShowEntrySelection(Guid? revealEntry = null, bool focusNewTitle = false)
    {
        int count = EntryList.SelectedItems.Count;
        if (count > 1)
        {
            ClearSelection();
            EmptyPanel.Visibility = Visibility.Collapsed;
            MultiEntryCount.Text = $"已选择 {count} 个条目";
            MultiEntryPanel.Visibility = Visibility.Visible;
        }
        else if (EntryList.SelectedItem is ItemRow row)
        {
            MultiEntryPanel.Visibility = Visibility.Collapsed;
            if (picked?.Id == row.Entry.Id)
            {
                picked = row.Entry;
                EntryHeading.Text = row.Entry.IsNote ? "备忘录" : row.Title;
                EntryMetadata.Text = row.Entry.IsNote ? "" : $"{row.Entry.OriginalName}  ·  {WorkspaceView.Bytes(row.Entry.Bytes)}";
            }
            else
            {
                if (revealEntry.HasValue) EntryList.ScrollIntoView(row);
                BeginEntry(row, focusTitle: focusNewTitle && revealEntry == row.Entry.Id);
            }
        }
        else ClearSelection();
    }

    private async void CreateFolder(object sender, RoutedEventArgs e)
    {
        if (session is null) return;
        string? name = TextPrompt("新建目录", "目录名称", "");
        if (name is null) return;
        await ChangeWorkspace(opened => opened.CreateFolderAsync(folderId, name), "目录已创建。", rebuildFolders: true);
    }

    private async void CreateNote(object sender, RoutedEventArgs e)
    {
        if (session is not { } opened) return;
        Guid parent = folderId;
        int epoch = uiEpoch;
        try
        {
            Guid id = await opened.CreateNoteAsync(parent);
            if (uiEpoch != epoch) return;
            folderId = parent;
            RefreshWorkspace(rebuildFolders: true, select: id, focusNewTitle: true);
            DeskStatus.Text = "备忘录已创建。";
        }
        catch (Exception ex) { if (uiEpoch == epoch) DeskStatus.Text = ex.Message; }
    }

    private Task ChangeWorkspace(Func<VaultSession, Task> edit, string success, bool rebuildFolders) =>
        ChangeWorkspace(async opened =>
        {
            await edit(opened);
            return success;
        }, rebuildFolders);

    private async Task ChangeWorkspace(Func<VaultSession, Task<string>> edit, bool rebuildFolders)
    {
        if (session is not { } opened) return;
        int epoch = uiEpoch;
        try
        {
            string success = await edit(opened);
            if (uiEpoch != epoch) return;
            RefreshWorkspace(rebuildFolders);
            DeskStatus.Text = success;
        }
        catch (Exception ex) { if (uiEpoch == epoch) DeskStatus.Text = ex.Message; }
    }

    private static void Menu(Button button, params (string Label, RoutedEventHandler Handler, bool Enabled)[] entries)
    {
        var menu = new ContextMenu { PlacementTarget = button, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        foreach (var (label, handler, enabled) in entries)
        {
            if (label == "移到回收站" && menu.Items.Count > 0) menu.Items.Add(new Separator());
            var item = new MenuItem { Header = label, IsEnabled = enabled };
            item.Click += handler;
            menu.Items.Add(item);
        }
        button.ContextMenu = menu;
        menu.Closed += (_, _) =>
        {
            if (ReferenceEquals(button.ContextMenu, menu)) button.ContextMenu = null;
        };
        menu.IsOpen = true;
    }

    private void FolderActions(object sender, RoutedEventArgs e)
    {
        if (catalog is null) return;
        bool canEdit = folderId != catalog.RootId;
        Menu(FolderMenuButton, ("重命名目录", RenameFolder, canEdit), ("移动目录", MoveFolder, canEdit),
            ("移到回收站", RecycleFolder, canEdit));
    }

    private void EntryActions(object sender, RoutedEventArgs e)
    {
        if (picked is not { } entry) return;
        var actions = new List<(string Label, RoutedEventHandler Handler, bool Enabled)>();
        if (entry.IsNote) actions.Add((entry.IsPinned ? "取消置顶" : "置顶", ToggleNotePin, true));
        else actions.Add(("修改显示名称", RenameEntry, true));
        actions.Add(("移动到目录", MoveEntry, true));
        actions.Add(("移到回收站", RecycleEntry, true));
        Menu(EntryMenuButton, [.. actions]);
    }

    private async void RenameFolder(object sender, RoutedEventArgs e)
    {
        if (catalog?.Folders.FirstOrDefault(item => item.Id == folderId) is not { } folder) return;
        string? name = TextPrompt("重命名目录", "目录名称", folder.Name);
        if (name is not null)
            await ChangeWorkspace(opened => opened.RenameFolderAsync(folder.Id, name), "目录名称已更新。", rebuildFolders: true);
    }

    private async void MoveFolder(object sender, RoutedEventArgs e)
    {
        if (catalog is null || folderId == catalog.RootId) return;
        Guid id = folderId;
        Guid? destination = FolderPrompt("移动目录", id);
        if (destination is Guid parent)
            await ChangeWorkspace(opened => opened.MoveFolderAsync(id, parent), "目录已移动。", rebuildFolders: true);
    }

    private async void RenameEntry(object sender, RoutedEventArgs e)
    {
        if (picked is not { IsNote: false } entry) return;
        string? name = TextPrompt("修改显示名称", "显示名称", entry.Title);
        if (name is not null)
            await ChangeWorkspace(opened => opened.RenameEntryAsync(entry.Id, name), "显示名称已更新。", rebuildFolders: false);
    }

    private async void MoveEntry(object sender, RoutedEventArgs e)
    {
        Guid[] entries = SelectedEntryIds();
        if (entries.Length == 0 || organizing) return;
        Guid? destination = FolderPrompt(entries.Length == 1 ? "移动到目录" : $"移动 {entries.Length} 个条目");
        if (destination is Guid folder && (folder != folderId || ShowingSearch))
            await MoveSelectedEntries(entries, folder);
    }

    private Task MoveSelectedEntries(Guid[] entries, Guid folder, Guid? anchor = null, bool after = false)
    {
        bool fromSearch = ShowingSearch;
        return OrganizeAsync(async opened =>
        {
            Guid[] moving = entries;
            if (fromSearch)
            {
                var alreadyThere = opened.ReadIndex().Entries.Where(entry => entry.FolderId == folder)
                    .Select(entry => entry.Id).ToHashSet();
                moving = entries.Where(id => !alreadyThere.Contains(id)).ToArray();
                if (moving.Length == 0) return "所选条目已在目标目录。";
            }
            await opened.MoveEntriesAsync(moving, folder, anchor, after);
            return !fromSearch && folder == folderId ? "条目顺序已更新。" : $"已移动 {moving.Length} 个条目。";
        }, rebuildFolders: false);
    }

    private string? TextPrompt(string title, string field, string initial)
    {
        var input = new TextBox { Text = initial, MaxLength = 240, MinHeight = 36 };
        System.Windows.Automation.AutomationProperties.SetName(input, field);
        var (dialog, confirm) = PromptWindow(title, field, input, 440, 208,
            title == "新建目录" ? "创建目录" : "保存名称");
        confirm.IsEnabled = !string.IsNullOrWhiteSpace(input.Text);
        input.TextChanged += (_, _) => confirm.IsEnabled = !string.IsNullOrWhiteSpace(input.Text);
        dialog.Loaded += (_, _) => { input.Focus(); input.SelectAll(); };
        return dialog.ShowDialog() == true ? input.Text : null;
    }

    private Guid? FolderPrompt(string title, Guid? excluded = null)
    {
        if (catalog is null) return null;
        var snapshot = catalog;
        var descendants = snapshot.Folders.Where(f => f.ParentId.HasValue).ToLookup(f => f.ParentId!.Value);
        var box = new DockPanel();
        var location = new TextBlock { Style = (Style)FindResource("Caption"), Margin = new(0, 8, 0, 0),
            TextWrapping = TextWrapping.NoWrap, TextTrimming = TextTrimming.CharacterEllipsis };
        DockPanel.SetDock(location, Dock.Bottom);
        box.Children.Add(location);
        var options = new TreeView { BorderThickness = new Thickness(0), Background = (Brush)FindResource("Surface"), Padding = new Thickness(4) };
        options.Resources[typeof(TreeViewItem)] = FindResource("FolderRow");
        ScrollViewer.SetHorizontalScrollBarVisibility(options, ScrollBarVisibility.Disabled);
        System.Windows.Automation.AutomationProperties.SetName(options, "目标目录");
        box.Children.Add(new Border { BorderBrush = (Brush)FindResource("Rule"), BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8), Background = (Brush)FindResource("Surface"), Child = options });
        var (dialog, confirm) = PromptWindow(title, "目标目录", box, 468, 418, "移动到这里");
        options.SelectedItemChanged += (_, args) =>
        {
            string? path = (args.NewValue as TreeViewItem)?.ToolTip as string;
            location.Text = path ?? "";
            location.ToolTip = path;
            confirm.IsEnabled = path is not null;
        };
        var root = FolderNode(snapshot.Folders.Single(f => f.Id == snapshot.RootId), "");
        options.Items.Add(root);
        root.IsExpanded = true;
        root.IsSelected = true;
        return dialog.ShowDialog() == true && options.SelectedItem is TreeViewItem { Tag: Guid id } ? id : null;

        TreeViewItem FolderNode(Folder folder, string parent)
        {
            string path = parent.Length == 0 ? folder.Name : $"{parent} / {folder.Name}";
            var item = new TreeViewItem { Header = folder.Name, Tag = folder.Id, ToolTip = path };
            foreach (var child in descendants[folder.Id].Where(f => f.Id != excluded).OrderBy(f => f.Order))
                item.Items.Add(FolderNode(child, path));
            return item;
        }
    }

    private (Window Dialog, Button Confirm) PromptWindow(string title, string label, FrameworkElement input,
        double width, double height, string confirmLabel, bool destructive = false, string cancelLabel = "取消")
    {
        var dialog = new Window { Owner = this, Title = title, Width = width, Height = height,
            Icon = Icon, ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner };
        var panel = new DockPanel { Background = (Brush)FindResource("Surface") };
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var footer = new Border { Background = (Brush)FindResource("Paper"), BorderBrush = (Brush)FindResource("Rule"),
            BorderThickness = new Thickness(0, 1, 0, 0), Padding = new Thickness(19, 12, 19, 12), Child = actions };
        DockPanel.SetDock(footer, Dock.Bottom);
        var cancel = new Button { Content = cancelLabel, IsCancel = true, IsDefault = destructive, MinWidth = 74, Margin = new(0, 0, 8, 0) };
        var confirm = new Button { Content = confirmLabel, IsDefault = !destructive, MinWidth = 88,
            Style = (Style)FindResource(destructive ? "DangerButton" : "Primary") };
        confirm.Click += (_, _) => dialog.DialogResult = true;
        actions.Children.Add(cancel);
        actions.Children.Add(confirm);
        panel.Children.Add(footer);
        var body = new DockPanel { Margin = new Thickness(19, 15, 19, 15) };
        var header = new TextBlock { Text = label, FontSize = 15, FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, 8), TextWrapping = TextWrapping.Wrap,
            TextTrimming = TextTrimming.CharacterEllipsis, MaxHeight = 44, ToolTip = label };
        DockPanel.SetDock(header, Dock.Top);
        body.Children.Add(header);
        body.Children.Add(input);
        panel.Children.Add(body);
        dialog.Content = panel;
        if (destructive) dialog.Loaded += (_, _) => cancel.Focus();
        return (dialog, confirm);
    }

    private async void ImportFiles(object sender, RoutedEventArgs e)
    {
        if (session is null || transferCancellation is not null || organizing || ShowingTrash) return;
        var suffixes = string.Join(';', Attachments.Extensions.Order().Select(ext => "*" + ext));
        var dialog = new OpenFileDialog { Title = "导入图片和文件", Filter = $"受支持的文件|{suffixes}|全部文件|*.*",
            CheckFileExists = true, Multiselect = true };
        if (dialog.ShowDialog(this) == true) await ImportPaths(dialog.FileNames, folderId);
    }

    private async Task ImportPaths(string[] paths, Guid destination, bool rebuildFolders = false)
    {
        if (session is null || transferCancellation is not null || organizing || ShowingTrash) return;
        int epoch = uiEpoch;
        ImportSummary? result = null;
        await Transfer(async (opened, token, progress) =>
        {
            result = await opened.ImportPathsAsync(destination, paths, token, progress);
            string summary = $"已导入 {result.Files} 个文件";
            if (result.Folders > 0) summary += $"、{result.Folders} 个目录";
            if (result.Skipped > 0) summary += $"，跳过 {result.Skipped} 项";
            return summary + "。";
        }, rebuildFolders);
        if (uiEpoch == epoch && result is { Skipped: > 0 })
            MessageBox.Show(this, string.Join(Environment.NewLine, result.Details), "部分文件或目录未能导入",
                MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private async void ExportEntry(object sender, RoutedEventArgs e)
    {
        if (session is not { } opened || picked is not { } entry || transferCancellation is not null) return;
        try
        {
            string filename = entry.IsNote ? SafeFileName(opened.DisplayTitle(entry)) + ".md" : entry.OriginalName!;
            string extension = entry.IsNote ? ".md" : entry.Extension!;
            if (ChooseTarget("导出条目", filename, $"文件|*{extension}|全部文件|*.*", extension) is not { } target) return;
            await Transfer(async (vault, token, progress) =>
            {
                await vault.ExportAsync(entry.Id, target, token);
                return "已导出条目。";
            });
        }
        catch (Exception ex) { DeskStatus.Text = ex.Message; }
    }

    private async void ExportBackup(object sender, RoutedEventArgs e)
    {
        if (session is null || transferCancellation is not null) return;
        try
        {
            string fallback = $"Secret-{DateTime.Now:yyyyMMdd-HHmmss}.secretbackup";
            if (ChooseTarget("导出整库加密备份", fallback, "Secret 加密备份|*.secretbackup", ".secretbackup") is not { } target) return;
            await Transfer(async (vault, token, progress) =>
            {
                await vault.BackupAsync(target, token, progress);
                return "整库加密备份已导出。";
            });
        }
        catch (Exception ex) { DeskStatus.Text = ex.Message; }
    }

    private string? ChooseTarget(string title, string name, string filter, string extension)
    {
        var dialog = new SaveFileDialog { Title = title, FileName = name, Filter = filter,
            DefaultExt = extension, AddExtension = true, OverwritePrompt = false };
        string? target = null;
        dialog.FileOk += (_, args) =>
        {
            try
            {
                string path = platform.CanonicalPath(dialog.FileName);
                if (platform.InspectFile(path).HasValue) throw new PublishConflictException();
                target = path;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                args.Cancel = true;
                MessageBox.Show(this, ex.Message, "选择保存位置", MessageBoxButton.OK, MessageBoxImage.Information);
            }
        };
        return dialog.ShowDialog(this) == true ? target : null;
    }

    private static string SafeFileName(string input)
    {
        char[] invalid = Path.GetInvalidFileNameChars();
        string result = string.Concat(input.Select(c => invalid.Contains(c) ? '＿' : c)).TrimEnd('.', ' ');
        if (result.Length == 0) return "备忘录";
        string key = result.Split('.')[0].ToUpperInvariant();
        if (key is "CON" or "PRN" or "AUX" or "NUL" ||
            (key.Length == 4 && (key.StartsWith("COM", StringComparison.Ordinal) || key.StartsWith("LPT", StringComparison.Ordinal))
             && key[3] is >= '1' and <= '9'))
            result = "_" + result;
        return result.Length <= 160 ? result : result[..160];
    }

    private async Task Transfer(Func<VaultSession, CancellationToken, IProgress<TransferProgress>, Task<string>> command,
        bool rebuildFolders = false)
    {
        if (session is not { } opened || transferCancellation is not null) return;
        using var cancellation = new CancellationTokenSource();
        transferCancellation = cancellation;
        int epoch = uiEpoch;
        ImportButton.IsEnabled = BackupButton.IsEnabled = ExportButton.IsEnabled = false;
        TransferProgress.IsIndeterminate = true;
        TransferProgress.Visibility = CancelTransfer.Visibility = Visibility.Visible;
        CancelTransfer.IsEnabled = true;
        DeskStatus.Text = "正在处理…";
        var progress = new Progress<TransferProgress>(report =>
        {
            if (uiEpoch != epoch || transferCancellation != cancellation || cancellation.IsCancellationRequested) return;
            TransferProgress.IsIndeterminate = report.Total <= 0;
            if (report.Total > 0) TransferProgress.Value = 100d * report.Completed / report.Total;
            DeskStatus.Text = report.Total > 0 ? $"{report.Detail}  {report.Completed}/{report.Total}" : report.Detail;
        });
        try
        {
            string message = await command(opened, cancellation.Token, progress);
            if (uiEpoch == epoch) DeskStatus.Text = message;
        }
        catch (OperationCanceledException) { if (uiEpoch == epoch) DeskStatus.Text = "操作已取消。"; }
        catch (Exception ex) { if (uiEpoch == epoch) DeskStatus.Text = ex.Message; }
        finally
        {
            if (transferCancellation == cancellation) transferCancellation = null;
            if (uiEpoch == epoch)
            {
                ImportButton.IsEnabled = BackupButton.IsEnabled = ExportButton.IsEnabled = true;
                TransferProgress.Visibility = CancelTransfer.Visibility = Visibility.Collapsed;
                RefreshWorkspace(rebuildFolders);
            }
        }
    }

    private void CancelFileOperation(object sender, RoutedEventArgs e)
    {
        if (transferCancellation is not { } pending) return;
        CancelTransfer.IsEnabled = false;
        DeskStatus.Text = "正在收尾…";
        pending.Cancel();
    }

    private void RetryNoteSave(object sender, RoutedEventArgs e) => SaveTick(sender, e);

    private async void SaveTick(object? sender, EventArgs e)
    {
        autosave.Stop();
        if (savingNotes || closingWindow || session is not { } opened || !opened.HasUnsaved) return;
        savingNotes = true;
        bool saved = false;
        int epoch = uiEpoch;
        try
        {
            RetrySave.IsEnabled = false;
            UpdateNoteSaveStatus(saving: true);
            if (transferCancellation is null) DeskStatus.Text = "正在保存…";
            await opened.SaveAsync();
            saved = true;
            if (uiEpoch == epoch)
            {
                RefreshWorkspace(rebuildFolders: false);
                SaveAlert.Visibility = Visibility.Collapsed;
                SaveErrorDetail.Text = "";
                string status = opened.HasUnsaved ? "等待保存…" : "已保存";
                UpdateNoteSaveStatus();
                if (transferCancellation is null) DeskStatus.Text = status;
            }
        }
        catch (Exception ex)
        {
            if (uiEpoch == epoch) ShowSaveFailure(ex.Message);
        }
        finally
        {
            savingNotes = false;
            RetrySave.IsEnabled = true;
            if (saved && uiEpoch == epoch && !closingWindow && opened.HasUnsaved) autosave.Start();
        }
    }

    private void ShowSaveFailure(string message)
    {
        SaveErrorDetail.Text = $"修改仍保留在本次会话中。{message}";
        SaveAlert.Visibility = Visibility.Visible;
        UpdateNoteSaveStatus();
        if (transferCancellation is null) DeskStatus.Text = "保存失败";
    }
}
