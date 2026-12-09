using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Secret.Core;

namespace Secret.App;

public partial class MainWindow
{
    private readonly DispatcherTimer searchDelay;
    private CancellationTokenSource? searchCancellation;
    private HashSet<Guid>? searchTrashSelection;
    private sealed record EditPosition(Guid Note, EditorRow? Row, int Start, int Length);
    private EditPosition? searchEditPosition;
    private bool ShowingSearch => SearchPanel.Visibility == Visibility.Visible;

    private void OpenSearch(object sender, RoutedEventArgs args) => ShowSearch();

    private void ShowSearch()
    {
        if (session is null || organizing) return;
        if (!ShowingSearch)
        {
            if (ShowingTrash)
            {
                searchTrashSelection = TrashList.SelectedItems.OfType<TrashRow>().Select(row => row.Item.Id).ToHashSet();
                SetTrashView(false);
            }
            if (FolderTree.SelectedItem is TreeViewItem selected) selected.IsSelected = false;
            if (editing is Guid id)
            {
                var input = titleWasFocused ? NoteTitle : focusRow is { } row ? RealizedInput(row) : null;
                if (input is not null)
                    searchEditPosition = new(id, titleWasFocused ? null : focusRow, input.SelectionStart, input.SelectionLength);
            }
            else ClearSelection();
            string backLabel = searchTrashSelection is null ? "返回目录" : "返回回收站";
            CloseSearchButton.Content = backLabel;
            CloseSearchButton.ToolTip = $"{backLabel}（Esc）";
            SearchPanel.Visibility = Visibility.Visible;
            UpdateWorkspaceMode();
            ScheduleSearch(clearResults: true);
        }
        SearchInput.Focus();
        SearchInput.SelectAll();
    }

    private void CloseSearch(object sender, RoutedEventArgs args) => ReturnFromSearch();

    private void ReturnFromSearch()
    {
        if (!ShowingSearch || organizing) return;
        var trashSelection = searchTrashSelection;
        var position = searchEditPosition;
        HideSearch();
        if (trashSelection is not null) SetTrashView(true);
        RefreshWorkspace(rebuildFolders: true);
        if (trashSelection is not null)
        {
            TrashList.UnselectAll();
            foreach (var row in TrashList.Items.OfType<TrashRow>())
                if (trashSelection.Contains(row.Item.Id)) TrashList.SelectedItems.Add(row);
            TrashList.Focus();
        }
        else if (position is not null && position.Note == editing)
        {
            if (position.Row is { } row) FocusInput(row, position.Start, position.Length);
            else
            {
                NoteTitle.Focus();
                NoteTitle.Select(position.Start, position.Length);
            }
        }
        else GlobalSearchButton.Focus();
    }

    private void HideSearch(bool forgetQuery = false)
    {
        StopSearchWork();
        searchTrashSelection = null;
        searchEditPosition = null;
        SearchPanel.Visibility = Visibility.Collapsed;
        SearchList.ItemsSource = null;
        SearchCount.Text = "";
        SearchSelectedLabel.Visibility = Visibility.Collapsed;
        if (forgetQuery) SearchInput.Clear();
        UpdateWorkspaceMode();
    }

    private void StopSearchWork()
    {
        searchDelay.Stop();
        var previous = searchCancellation;
        searchCancellation = null;
        previous?.Cancel();
    }

    private void SearchTextChanged(object sender, TextChangedEventArgs args)
    {
        if (session is not null && ShowingSearch) ScheduleSearch(clearResults: true);
    }

    private void ScheduleSearch(bool clearResults)
    {
        StopSearchWork();
        bool empty = string.IsNullOrWhiteSpace(SearchInput.Text);
        if (clearResults || empty) SearchList.ItemsSource = null;
        SearchList.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
        SearchList.IsEnabled = false;
        SearchCount.Text = empty ? "" : "正在搜索…";
        SearchMessage.Text = "输入关键词后显示匹配的条目。";
        SearchMessage.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        UpdateSearchActions();
        if (!empty) searchDelay.Start();
    }

    private async void ExecuteSearch(object? sender, EventArgs args) => await RunSearch(focusResult: false);

    private async Task RunSearch(bool focusResult)
    {
        if (session is not { } opened || !ShowingSearch) return;
        StopSearchWork();
        string query = SearchInput.Text.Trim();
        if (query.Length == 0) return;

        using var cancellation = new CancellationTokenSource();
        searchCancellation = cancellation;
        int epoch = uiEpoch;
        SearchList.IsEnabled = false;
        SearchCount.Text = "正在搜索…";
        SearchMessage.Visibility = Visibility.Collapsed;
        UpdateSearchActions();
        try
        {
            var result = await opened.SearchAsync(query, cancellation.Token);
            if (!IsCurrent()) return;
            var selected = SearchList.SelectedItems.OfType<ItemRow>().Select(row => row.Entry.Id).ToHashSet();
            var rows = result.Select(hit => new ItemRow(hit.Entry, hit.Title,
                WorkspaceView.DescribeEntry(hit.Entry), hit.Location, OriginalNameMatch(hit.Entry, hit.Title, query))).ToArray();
            SearchList.ItemsSource = rows;
            foreach (var row in rows)
                if (selected.Contains(row.Entry.Id)) SearchList.SelectedItems.Add(row);
            SearchCount.Text = $"{rows.Length} 个结果";
            SearchMessage.Text = "没有匹配的条目";
            SearchMessage.Visibility = rows.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!IsCurrent()) return;
            SearchList.ItemsSource = null;
            SearchCount.Text = ex.Message;
            SearchMessage.Text = "搜索未完成";
            SearchMessage.Visibility = Visibility.Visible;
        }
        finally
        {
            if (IsCurrent())
            {
                searchCancellation = null;
                SearchList.IsEnabled = true;
                UpdateSearchActions();
                if (focusResult && SearchInput.IsKeyboardFocusWithin) FocusSearchResult();
            }
        }

        bool IsCurrent() => uiEpoch == epoch && ReferenceEquals(searchCancellation, cancellation) && ShowingSearch;
    }

    private void SearchSelectionChanged(object sender, SelectionChangedEventArgs args) => UpdateSearchActions();

    private void FocusSearchResult()
    {
        if (!SearchList.HasItems) return;
        if (SearchList.SelectedIndex < 0) SearchList.SelectedIndex = 0;
        var row = SearchList.SelectedItem;
        SearchList.ScrollIntoView(row);
        SearchList.UpdateLayout();
        (SearchList.ItemContainerGenerator.ContainerFromItem(row) as ListBoxItem)?.Focus();
    }

    private void UpdateSearchActions()
    {
        int count = ShowingSearch && SearchList.IsEnabled && !organizing ? SearchList.SelectedItems.Count : 0;
        OpenSearchResultButton.IsEnabled = count == 1;
        MoveSearchResultsButton.IsEnabled = RecycleSearchResultsButton.IsEnabled = count > 0;
        SearchSelectedLabel.Text = $"已选 {count} 项";
        SearchSelectedLabel.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private static string? OriginalNameMatch(Entry entry, string title, string query)
    {
        if (entry.OriginalName is not { } original || original.Equals(title, StringComparison.OrdinalIgnoreCase)) return null;
        return original.Contains(query, StringComparison.OrdinalIgnoreCase) ? $"原文件名  {original}" : null;
    }

    private void OpenSearchResult(object sender, RoutedEventArgs args) => OpenSelectedSearchResult();

    private void SearchResultDoubleClick(object sender, MouseButtonEventArgs args)
    {
        if (Ancestor<ListBoxItem>(args.OriginalSource as DependencyObject) is { Content: ItemRow })
        {
            args.Handled = true;
            OpenSelectedSearchResult();
        }
    }

    private void OpenSelectedSearchResult()
    {
        if (session is not { } opened || !ShowingSearch || organizing || !SearchList.IsEnabled ||
            SearchList.SelectedItems.Count != 1 || SearchList.SelectedItem is not ItemRow row) return;
        var entry = opened.ReadIndex().Entries.FirstOrDefault(item => item.Id == row.Entry.Id);
        if (entry is null)
        {
            ScheduleSearch(clearResults: true);
            return;
        }

        HideSearch();
        folderId = entry.FolderId;
        RefreshWorkspace(rebuildFolders: true, select: entry.Id);
        if (EntryList.SelectedItem is ItemRow selected)
            (EntryList.ItemContainerGenerator.ContainerFromItem(selected) as ListBoxItem)?.Focus();
    }

    private async void WorkspaceKeyDown(object sender, KeyEventArgs args)
    {
        if (session is null || organizing || closingWindow) return;
        if (args.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control)
        {
            args.Handled = true;
            ShowSearch();
        }
        else if (ShowingSearch && Keyboard.Modifiers == ModifierKeys.None)
        {
            if (args.Key == Key.Escape)
            {
                args.Handled = true;
                ReturnFromSearch();
            }
            else if (args.Key is Key.Enter or Key.Down && SearchInput.IsKeyboardFocusWithin)
            {
                args.Handled = true;
                if (SearchList.IsEnabled && SearchList.HasItems) FocusSearchResult();
                else await RunSearch(focusResult: true);
            }
            else if (args.Key == Key.Up && SearchList.SelectedItems.Count == 1 && SearchList.SelectedIndex == 0 && SearchList.IsKeyboardFocusWithin)
            {
                args.Handled = true;
                SearchInput.Focus();
            }
            else if (args.Key == Key.Enter && SearchList.IsKeyboardFocusWithin)
            {
                args.Handled = true;
                OpenSelectedSearchResult();
            }
        }
    }
}
