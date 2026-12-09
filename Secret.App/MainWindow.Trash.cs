using System.Windows;
using System.Windows.Controls;
using Secret.Core;

namespace Secret.App;

public partial class MainWindow
{
    private sealed record TrashRow(RecycledItem Item)
    {
        public string Title => Item.Name;
        public string GlyphKind => Item.IsFolder ? "Folder" : WorkspaceView.GlyphFor(Item.Entries[0]);
        public string When => Item.DeletedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
        public string Detail
        {
            get
            {
                string kind = Item.IsFolder ? "目录" : Item.Entries[0].IsNote ? "备忘录" : "附件";
                return $"{kind}  ·  原位置 {Item.OriginalLocation}";
            }
        }
    }

    private bool organizing;
    private bool ShowingTrash => TrashPanel.Visibility == Visibility.Visible;

    private void OpenTrash(object sender, RoutedEventArgs args)
    {
        if (session is null || ShowingTrash || organizing) return;
        if (ShowingSearch) HideSearch();
        if (FolderTree.SelectedItem is TreeViewItem selected) selected.IsSelected = false;
        EntryList.UnselectAll();
        SetTrashView(true);
        RefreshWorkspace(rebuildFolders: false);
        if (TrashList.HasItems) TrashList.Focus();
    }

    private void SetTrashView(bool visible)
    {
        TrashPanel.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        if (!visible) TrashList.ItemsSource = null;
        UpdateWorkspaceMode();
    }

    private void CloseTrash(object sender, RoutedEventArgs args)
    {
        if (!ShowingTrash || organizing) return;
        SetTrashView(false);
        RefreshWorkspace(rebuildFolders: true);
    }

    private void TrashPanelSizeChanged(object sender, SizeChangedEventArgs args)
    {
        if (TrashList is not null) TrashList.Tag = args.NewSize.Width < 710 ? "Compact" : null;
    }

    private void UpdateWorkspaceMode()
    {
        FolderEntriesPane.Visibility = EntryDivider.Visibility = DocumentPane.Visibility =
            ShowingTrash || ShowingSearch ? Visibility.Collapsed : Visibility.Visible;
        UpdateOrganizeControls();
    }

    private void RefreshTrash(Catalog index)
    {
        var selected = TrashList.SelectedItems.OfType<TrashRow>().Select(row => row.Item.Id).ToHashSet();
        var rows = index.Trash.Reverse().Select(item => new TrashRow(item)).ToArray();
        TrashList.ItemsSource = rows;
        foreach (var row in rows)
            if (selected.Contains(row.Item.Id)) TrashList.SelectedItems.Add(row);
        if (TrashList.SelectedItems.Count == 0 && rows.Length > 0) TrashList.SelectedIndex = 0;
        TrashEmptyState.Visibility = rows.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateOrganizeControls();
    }

    private void TrashSelectionChanged(object sender, SelectionChangedEventArgs args) => UpdateOrganizeControls();

    private void UpdateOrganizeControls()
    {
        WorkspaceArea.IsEnabled = !organizing;
        GlobalSearchButton.IsEnabled = !organizing;
        WorkspaceTools.IsEnabled = FolderCommands.IsEnabled = !ShowingTrash && !ShowingSearch && !organizing;
        UpdateSearchActions();
        int selected = TrashList.SelectedItems.Count;
        RestoreTrashButton.IsEnabled = PurgeTrashButton.IsEnabled = !organizing && selected > 0;
        TrashCount.Text = ShowingTrash
            ? $"{TrashList.Items.Count} 项" + (selected > 1 ? $"  ·  已选 {selected} 项" : "") : "";
    }

    private async void ToggleNotePin(object sender, RoutedEventArgs args)
    {
        if (picked is not { IsNote: true } entry) return;
        bool pinned = !entry.IsPinned;
        await ChangeWorkspace(opened => opened.SetNotePinnedAsync(entry.Id, pinned),
            pinned ? "备忘录已置顶。" : "已取消置顶。", rebuildFolders: false);
        if (EntryList.SelectedItem is ItemRow row && row.Entry.Id == entry.Id) EntryList.ScrollIntoView(row);
    }

    private async void RecycleEntry(object sender, RoutedEventArgs args)
    {
        Guid[] entries = SelectedEntryIds();
        if (entries.Length > 0) await RecycleSelectedEntries(entries);
    }

    private Task RecycleSelectedEntries(Guid[] entries) => OrganizeAsync(async opened =>
    {
        await opened.RecycleEntriesAsync(entries);
        return $"已将 {entries.Length} 个条目移到回收站。";
    }, rebuildFolders: false);

    private async void RecycleFolder(object sender, RoutedEventArgs args)
    {
        if (catalog?.Folders.FirstOrDefault(folder => folder.Id == folderId) is { ParentId: not null } selected)
            await RecycleSelectedFolder(selected.Id);
    }

    private Task RecycleSelectedFolder(Guid id) => OrganizeAsync(async opened =>
    {
        await opened.RecycleFolderAsync(id);
        return "目录及其中的内容已移到回收站。";
    }, rebuildFolders: true);

    private async void RestoreTrashItem(object sender, RoutedEventArgs args)
    {
        var rows = TrashList.SelectedItems.OfType<TrashRow>().ToArray();
        if (rows.Length == 0) return;
        await OrganizeAsync(async opened =>
        {
            var restored = await opened.RestoreRecycledManyAsync(rows.Select(row => row.Item.Id));
            return restored.Length == 1
                ? $"已将「{restored[0].Name}」还原到 {restored[0].Location}。"
                : $"已还原 {restored.Length} 项。";
        }, rebuildFolders: rows.Any(row => row.Item.IsFolder));
    }

    private async void PurgeTrashItem(object sender, RoutedEventArgs args)
    {
        var rows = TrashList.SelectedItems.OfType<TrashRow>().ToArray();
        if (rows.Length == 0 || organizing) return;
        string title = rows.Length == 1 ? $"「{rows[0].Title}」" : $"选中的 {rows.Length} 项";
        int folders = rows.Sum(row => row.Item.Folders.Length);
        string details = folders > 0 ? "删除后无法从回收站还原，所选目录中的内容也会一并删除。" : "删除后无法从回收站还原。";
        var description = new TextBlock { Text = details, TextWrapping = TextWrapping.Wrap,
            Style = (Style)FindResource("Caption") };
        var (dialog, _) = PromptWindow("确认永久删除", $"永久删除{title}？", description,
            450, 225, "永久删除", destructive: true);
        if (dialog.ShowDialog() != true) return;

        await OrganizeAsync(async opened =>
        {
            await opened.PurgeRecycledManyAsync(rows.Select(row => row.Item.Id));
            return $"已从回收站永久删除 {rows.Length} 项。";
        }, rebuildFolders: false);
    }

    private async Task OrganizeAsync(Func<VaultSession, Task<string>> edit, bool rebuildFolders)
    {
        if (organizing || session is null) return;
        int epoch = uiEpoch;
        organizing = true;
        UpdateOrganizeControls();
        try { await ChangeWorkspace(edit, rebuildFolders); }
        finally
        {
            if (uiEpoch == epoch)
            {
                organizing = false;
                UpdateOrganizeControls();
            }
        }
    }
}
