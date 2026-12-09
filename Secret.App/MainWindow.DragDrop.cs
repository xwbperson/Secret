using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using Secret.Core;

namespace Secret.App;

public partial class MainWindow
{
    private const string WorkspaceDragFormat = "Secret.WorkspaceMove";
    private enum DropCue { Into, Before, After, Recycle }

    private sealed record WorkspaceDrag(Guid? FolderId, Guid[] Entries, bool? Pinned, int Epoch)
    {
        public string Token { get; } = Guid.NewGuid().ToString("N");
    }

    private sealed record DragPress(Point Start, WorkspaceDrag Drag, ItemRow? DeferredClick);
    private sealed record WorkspaceDropTarget(Guid FolderId, Guid? Anchor, DropCue Cue, FrameworkElement Element);

    private WorkspaceDrag? runningDrag;
    private DragPress? dragPress;
    private WorkspaceDropTarget? markedTarget;
    private AdornerLayer? markerLayer;
    private DropMarker? dropMarker;
    private long lastDragScroll;

    private void WorkspaceDragStart(object sender, MouseButtonEventArgs args)
    {
        dragPress = null;
        if (session is null || organizing || ShowingTrash || Keyboard.Modifiers != ModifierKeys.None || args.ClickCount != 1)
            return;

        var hit = args.OriginalSource as DependencyObject;
        if (Ancestor<ScrollBar>(hit) is not null || Ancestor<ToggleButton>(hit) is not null) return;
        Point start = args.GetPosition(this);
        if (sender == FolderTree && Ancestor<TreeViewItem>(hit) is { Tag: Guid folder } && folder != catalog?.RootId)
        {
            dragPress = new(start, new(folder, [], null, uiEpoch), null);
        }
        else if (sender is ListBox list && list == CurrentEntryList && list.IsEnabled &&
                 Ancestor<ListBoxItem>(hit) is { Content: ItemRow row } container)
        {
            var selection = list.SelectedItems.OfType<ItemRow>().ToArray();
            bool group = container.IsSelected && selection.Length > 1;
            Guid[] ids = group ? selection.Select(item => item.Entry.Id).ToArray() : [row.Entry.Id];
            bool? pinned = group && selection.Any(item => item.Entry.IsPinned != row.Entry.IsPinned)
                ? null : row.Entry.IsPinned;
            dragPress = new(start, new(null, ids, pinned, uiEpoch), group ? row : null);
            if (group) args.Handled = true;
        }
    }

    private void WorkspaceDragRelease(object sender, MouseButtonEventArgs args)
    {
        var pending = dragPress;
        dragPress = null;
        if (pending?.DeferredClick is not { } row || sender is not ListBox list ||
            list != CurrentEntryList || !list.Items.Contains(row)) return;
        list.UnselectAll();
        list.SelectedItem = row;
        (list.ItemContainerGenerator.ContainerFromItem(row) as ListBoxItem)?.Focus();
    }

    private void WorkspaceDragMove(object sender, MouseEventArgs args)
    {
        if (args.LeftButton != MouseButtonState.Pressed)
        {
            dragPress = null;
            return;
        }
        if (dragPress is not { } press || sender is not UIElement source || session is null ||
            press.Drag.Epoch != uiEpoch || organizing || ShowingTrash) return;

        Point current = args.GetPosition(this);
        if (Math.Abs(current.X - press.Start.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(current.Y - press.Start.Y) < SystemParameters.MinimumVerticalDragDistance) return;

        dragPress = null;
        runningDrag = press.Drag;
        var data = new DataObject(WorkspaceDragFormat, press.Drag.Token);
        try { DragDrop.DoDragDrop(source, data, DragDropEffects.Move); }
        finally { ResetWorkspaceDrag(); }
    }

    private void WorkspaceDragOver(object sender, DragEventArgs args)
    {
        var target = EvaluateDrop(args, out var drag);
        MarkDrop(target, copying: drag is null);
        if (args.Handled && session is not null && !organizing && !ShowingTrash) ScrollDuringDrag(args);
    }

    private void WorkspaceDragLeave(object sender, DragEventArgs args) => MarkDrop(null);

    private async void WorkspaceDrop(object sender, DragEventArgs args)
    {
        var target = EvaluateDrop(args, out var drag);
        MarkDrop(null);
        if (target is null) return;

        if (drag is null)
        {
            if (args.Data.GetData(DataFormats.FileDrop, false) is string[] { Length: > 0 } files)
                await ImportPaths(files, target.FolderId, rebuildFolders: true);
        }
        else if (target.Cue == DropCue.Recycle)
        {
            if (drag.FolderId is Guid folder) await RecycleSelectedFolder(folder);
            else await RecycleSelectedEntries(drag.Entries);
        }
        else if (drag.FolderId is Guid directory)
        {
            await OrganizeAsync(async opened =>
            {
                await opened.PlaceFolderAsync(directory, target.FolderId, target.Anchor, target.Cue == DropCue.After);
                return "目录位置已更新。";
            }, rebuildFolders: true);
        }
        else await MoveSelectedEntries(drag.Entries, target.FolderId, target.Anchor, target.Cue == DropCue.After);
    }

    private WorkspaceDropTarget? EvaluateDrop(DragEventArgs args, out WorkspaceDrag? drag)
    {
        drag = null;
        bool internalFormat = args.Data.GetDataPresent(WorkspaceDragFormat, false);
        bool fileDrop = args.Data.GetDataPresent(DataFormats.FileDrop, false);
        if (!internalFormat && !fileDrop) return null;

        args.Handled = true;
        args.Effects = DragDropEffects.None;
        if (session is null || catalog is not { } index || !Desk.IsVisible || ShowingTrash || organizing) return null;
        if (internalFormat)
        {
            if (runningDrag is not { } current || current.Epoch != uiEpoch ||
                !Equals(args.Data.GetData(WorkspaceDragFormat, false), current.Token) ||
                !args.AllowedEffects.HasFlag(DragDropEffects.Move)) return null;
            drag = current;
        }
        else if (transferCancellation is not null || !args.AllowedEffects.HasFlag(DragDropEffects.Copy)) return null;

        var hit = args.OriginalSource as DependencyObject;
        var target = DropOnWorkspace(args, hit, drag, index);
        if (target is not null) args.Effects = drag is null ? DragDropEffects.Copy : DragDropEffects.Move;
        return target;
    }

    private WorkspaceDropTarget? DropOnWorkspace(DragEventArgs args, DependencyObject? hit, WorkspaceDrag? drag, Catalog index)
    {
        if (Ancestor<Button>(hit) == TrashButton)
            return drag is null ? null : new(folderId, null, DropCue.Recycle, TrashButton);
        if (Ancestor<ScrollBar>(hit) is not null) return null;

        if (Ancestor<TreeViewItem>(hit) is { Tag: Guid clicked } node &&
            index.Folders.FirstOrDefault(folder => folder.Id == clicked) is { } folder)
        {
            var header = (node.Template.FindName("FolderHeader", node) as FrameworkElement) ?? node;
            if (drag?.FolderId is not Guid moved) return new(clicked, null, DropCue.Into, header);
            if (clicked == moved) return null;

            Guid destination = clicked;
            Guid? anchor = null;
            DropCue cue = DropCue.Into;
            double ratio = args.GetPosition(header).Y / Math.Max(header.ActualHeight, 1);
            if (folder.ParentId is Guid parent && (ratio < .26 || ratio > .74))
            {
                destination = parent;
                anchor = clicked;
                cue = ratio < .26 ? DropCue.Before : DropCue.After;
            }
            if (!CanPlaceFolder(index, moved, destination, anchor)) return null;
            return new(destination, anchor, cue, header);
        }

        if (drag is null)
            return !ShowingSearch && IsWithin(hit, WorkspaceArea)
                ? new(folderId, null, DropCue.Into, IsWithin(hit, DocumentPane) ? DocumentPane : FolderEntriesPane)
                : null;
        if (ShowingSearch || drag.FolderId.HasValue || Ancestor<ListBox>(hit) != EntryList) return null;
        if (Ancestor<ListBoxItem>(hit) is not { Content: ItemRow row } item)
            return new(folderId, null, DropCue.Into, EntryList);
        if (drag.Entries.Contains(row.Entry.Id) || drag.Pinned != row.Entry.IsPinned) return null;
        DropCue position = args.GetPosition(item).Y < item.ActualHeight / 2 ? DropCue.Before : DropCue.After;
        return new(folderId, row.Entry.Id, position, item);
    }

    private static bool CanPlaceFolder(Catalog index, Guid moved, Guid destination, Guid? anchor)
    {
        var folders = index.Folders.ToDictionary(folder => folder.Id);
        if (!folders.TryGetValue(moved, out var source) || source.ParentId is null ||
            (anchor is null && destination == source.ParentId)) return false;
        for (Guid? parent = destination; parent is Guid id; parent = folders[id].ParentId)
            if (id == moved) return false;
        return !index.Folders.Any(folder => folder.ParentId == destination && folder.Id != moved &&
            string.Equals(folder.Name, source.Name, StringComparison.OrdinalIgnoreCase));
    }

    private void ScrollDuringDrag(DragEventArgs args)
    {
        var hit = args.OriginalSource as DependencyObject;
        ScrollViewer? scroll = Ancestor<ScrollViewer>(hit);
        if (scroll is null || (!IsWithin(scroll, CurrentEntryList) && !IsWithin(scroll, FolderTree))) return;
        long now = Environment.TickCount64;
        if (now - lastDragScroll < 85) return;
        double y = args.GetPosition(scroll).Y;
        if (y <= 16) scroll.LineUp();
        else if (y >= scroll.ActualHeight - 16) scroll.LineDown();
        else return;
        lastDragScroll = now;
    }

    private void MarkDrop(WorkspaceDropTarget? target, bool copying = false)
    {
        if (target == markedTarget) return;
        if (dropMarker is not null) markerLayer?.Remove(dropMarker);
        markedTarget = target;
        markerLayer = target is null ? null : AdornerLayer.GetAdornerLayer(target.Element);
        dropMarker = target is null || markerLayer is null ? null :
            new DropMarker(target.Element, target.Cue, (Brush)FindResource("Accent"), DropLabel(target, copying));
        if (dropMarker is not null) markerLayer!.Add(dropMarker);
    }

    private string DropLabel(WorkspaceDropTarget target, bool copying)
    {
        string folder = catalog?.Folders.FirstOrDefault(item => item.Id == target.FolderId)?.Name ?? "当前目录";
        return target.Cue switch
        {
            DropCue.Before => "放在前面",
            DropCue.After => "放在后面",
            DropCue.Recycle => "移到回收站",
            _ => copying ? $"导入到 {folder}" : $"移到 {folder}"
        };
    }

    private void ResetWorkspaceDrag()
    {
        dragPress = null;
        runningDrag = null;
        MarkDrop(null);
    }

    private static DependencyObject? ParentOf(DependencyObject current) =>
        current is Visual ? VisualTreeHelper.GetParent(current) : LogicalTreeHelper.GetParent(current);

    private static T? Ancestor<T>(DependencyObject? hit) where T : DependencyObject
    {
        for (; hit is not null; hit = ParentOf(hit))
            if (hit is T result) return result;
        return null;
    }

    private static bool IsWithin(DependencyObject? hit, DependencyObject element)
    {
        for (; hit is not null; hit = ParentOf(hit))
            if (hit == element) return true;
        return false;
    }

    private sealed class DropMarker : Adorner
    {
        private readonly DropCue cue;
        private readonly Pen pen;
        private readonly string label;

        public DropMarker(UIElement element, DropCue cue, Brush accent, string label) : base(element)
        {
            this.cue = cue;
            pen = new Pen(accent, 2);
            this.label = label;
            IsHitTestVisible = false;
        }

        protected override void OnRender(DrawingContext drawingContext)
        {
            Size area = AdornedElement.RenderSize;
            if (area.Width < 12 || area.Height < 6) return;
            if (cue is DropCue.Before or DropCue.After)
            {
                double y = cue == DropCue.Before ? 1 : area.Height - 1;
                drawingContext.DrawLine(pen, new Point(5, y), new Point(area.Width - 5, y));
            }
            else drawingContext.DrawRoundedRectangle(null, pen, new Rect(1, 1, area.Width - 2, area.Height - 2), 5, 5);

            double available = Math.Min(210, area.Width - 14);
            if (available < 34 || area.Height < 24) return;
            var caption = new FormattedText(label, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
                new Typeface("Segoe UI, Microsoft YaHei UI"), 12, Brushes.White,
                VisualTreeHelper.GetDpi(AdornedElement).PixelsPerDip)
            {
                MaxTextWidth = available - 14,
                MaxLineCount = 1,
                Trimming = TextTrimming.CharacterEllipsis
            };
            double width = caption.Width + 14;
            double height = caption.Height + 5;
            double yLabel = cue == DropCue.After ? area.Height - height - 3 : 3;
            drawingContext.DrawRoundedRectangle(pen.Brush, null, new Rect(7, yLabel, width, height), 4, 4);
            drawingContext.DrawText(caption, new Point(14, yLabel + 2));
        }
    }
}
