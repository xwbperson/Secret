using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Secret.Core;

namespace Secret.App;

public partial class MainWindow
{
    private sealed class EditorRow(BlockKind kind, string text, bool isChecked, int depth, Action edited) : INotifyPropertyChanged
    {
        public BlockKind Kind => kind;
        public string Text
        {
            get => text;
            set
            {
                if (text == value) return;
                text = value;
                Notify(nameof(Text));
                edited();
            }
        }
        public bool Checked
        {
            get => isChecked;
            set
            {
                if (isChecked == value) return;
                isChecked = value;
                Notify(nameof(Checked));
                edited();
            }
        }
        public int Depth
        {
            get => depth;
            set
            {
                if (depth == value) return;
                depth = value;
                Notify(nameof(RowMargin));
            }
        }
        public Thickness RowMargin => new(15 * Math.Min(15, Depth), 0, 0, 4);
        public event PropertyChangedEventHandler? PropertyChanged;

        public void SetKind(BlockKind target)
        {
            kind = target;
            isChecked = false;
            Notify(nameof(Kind));
            Notify(nameof(Checked));
        }

        public EditorRow Split(int at, int selectionLength)
        {
            var next = new EditorRow(kind, text[(at + selectionLength)..], false, depth, edited);
            text = text[..at];
            Notify(nameof(Text));
            return next;
        }

        private void Notify(string property) => PropertyChanged?.Invoke(this, new(property));
    }

    private ObservableCollection<EditorRow> rows = [];
    private Guid? editing;
    private EditorRow? focusRow;
    private bool settingEditor;
    private bool titleWasFocused;

    private void OpenEditor(Guid id, NoteRevision content, bool focusTitle)
    {
        var flat = new List<EditorRow>();
        Action edited = EditChanged;
        settingEditor = true;
        try
        {
            editing = id;
            ResetTitle(content.Title);
            Flatten(content.Body.Blocks, 0);
            if (flat.Count == 0) flat.Add(new(BlockKind.Paragraph, "", false, 0, edited));
            rows = new ObservableCollection<EditorRow>(flat);
            BlockHost.ItemsSource = rows;
            focusRow = rows[0];
            titleWasFocused = false;
            NotePanel.Visibility = Visibility.Visible;
            PreviewPanel.Visibility = Visibility.Collapsed;
            UpdateNoteCommands();
            UpdateNoteSaveStatus();
        }
        finally { settingEditor = false; }
        if (focusTitle)
        {
            NoteTitle.Focus();
            NoteTitle.SelectAll();
        }

        void Flatten(NoteBlock[] blocks, int depth)
        {
            foreach (var block in blocks)
            {
                flat.Add(new(block.Kind, block.Text, block.Checked == true, depth, edited));
                if (block.Children is { Length: > 0 }) Flatten(block.Children, depth + 1);
            }
        }
    }

    private void ClearEditor()
    {
        editing = null;
        focusRow = null;
        ResetTitle("");
        BlockHost.ItemsSource = null;
        rows.Clear();
        NoteSaveState.Text = "";
        NotePanel.Visibility = Visibility.Collapsed;
    }

    private void RowFocused(object sender, KeyboardFocusChangedEventArgs args)
    {
        titleWasFocused = false;
        if (sender is FrameworkElement { DataContext: EditorRow row }) FocusEditorRow(row);
    }

    private void TitleFocused(object sender, KeyboardFocusChangedEventArgs args) => titleWasFocused = true;

    private void RowKeyDown(object sender, KeyEventArgs args)
    {
        if (sender is TextBox { DataContext: EditorRow row } input) BlockKey(row, input, args);
    }

    private TextBox? RealizedInput(EditorRow row)
    {
        if (BlockHost.ItemContainerGenerator.ContainerFromItem(row) is ListBoxItem item &&
            item.Template?.FindName("RowPresenter", item) is ContentPresenter presenter)
            return presenter.ContentTemplate?.FindName("RowInput", presenter) as TextBox;
        return null;
    }

    private void FocusInput(EditorRow row, int? caret = null, int selectionLength = 0)
    {
        BlockHost.ScrollIntoView(row);
        BlockHost.UpdateLayout();
        if (RealizedInput(row) is not { } input) return;
        input.Focus();
        if (caret is int position) input.Select(position < 0 ? input.Text.Length : position, selectionLength);
        input.BringIntoView();
    }

    private void FocusEditorRow(EditorRow row)
    {
        if (ReferenceEquals(focusRow, row)) return;
        focusRow = row;
        UpdateNoteCommands();
    }

    private void UpdateNoteCommands()
    {
        var normal = (Style)FindResource("NoteCommand");
        var active = (Style)FindResource("ActiveNoteCommand");
        SetFormat(ParagraphFormat, BlockKind.Paragraph);
        SetFormat(BulletFormat, BlockKind.Bullet);
        SetFormat(TaskFormat, BlockKind.Task);
        bool isList = focusRow?.Kind is BlockKind.Bullet or BlockKind.Task;
        IndentButton.IsEnabled = isList;
        OutdentButton.IsEnabled = isList && focusRow!.Depth > 0;

        void SetFormat(Button button, BlockKind kind)
        {
            bool selected = focusRow?.Kind == kind;
            button.Style = selected ? active : normal;
            System.Windows.Automation.AutomationProperties.SetItemStatus(button, selected ? "当前格式" : "");
        }
    }

    private void UpdateNoteSaveStatus(bool saving = false)
    {
        if (editing is not Guid id || session is not { } opened) return;
        bool dirty = opened.HasUnsavedNote(id);
        bool showError = dirty && !saving && SaveAlert.Visibility == Visibility.Visible;
        NoteSaveState.Text = (dirty, saving, showError) switch
        {
            (false, _, _) => "已保存",
            (_, true, _) => "正在保存…",
            (_, _, true) => "有修改尚未保存",
            _ => "等待保存…"
        };
        NoteSaveState.Foreground = (Brush)FindResource(showError ? "Error" : "Muted");
    }

    private void ResetTitle(string value)
    {
        NoteTitle.IsUndoEnabled = false;
        NoteTitle.Text = value;
        NoteTitle.IsUndoEnabled = true;
    }

    private void NoteTitleChanged(object sender, TextChangedEventArgs e) => EditChanged();

    private void NoteTitleKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || Keyboard.Modifiers != ModifierKeys.None || rows.Count == 0) return;
        e.Handled = true;
        FocusInput(rows[0]);
    }

    private void EditChanged()
    {
        if (settingEditor || session is not { } opened || editing is not Guid id) return;
        int index = 0;
        var document = new NoteDocument(1, Build(0));
        opened.Edit(id, new NoteRevision(NoteTitle.Text, document));
        UpdateNoteSaveStatus();
        if (transferCancellation is null) DeskStatus.Text = "等待保存…";
        autosave.Start();

        NoteBlock[] Build(int depth)
        {
            var blocks = new List<NoteBlock>();
            while (index < rows.Count && rows[index].Depth == depth)
            {
                EditorRow row = rows[index++];
                NoteBlock[] children = Build(depth + 1);
                blocks.Add(new(row.Kind, row.Text,
                    row.Kind == BlockKind.Task ? row.Checked : null, children.Length == 0 ? null : children));
            }
            return blocks.ToArray();
        }
    }

    private int SubtreeEnd(int start)
    {
        int end = start + 1;
        while (end < rows.Count && rows[end].Depth > rows[start].Depth) end++;
        return end;
    }

    private void BlockKey(EditorRow row, TextBox input, KeyEventArgs args)
    {
        if (args.Key != Key.Enter || Keyboard.Modifiers != ModifierKeys.None || editing is null) return;
        int i = rows.IndexOf(row);
        if (i < 0) return;
        args.Handled = true;
        if (row.Kind != BlockKind.Paragraph && row.Text.Length == 0)
        {
            MakeParagraph(row);
            FinishEditing(row);
            return;
        }
        var next = row.Split(input.SelectionStart, input.SelectionLength);
        rows.Insert(SubtreeEnd(i), next);
        FinishEditing(next, caret: 0);
    }

    private void ChangeBlockKind(object sender, RoutedEventArgs e)
    {
        if (editing is null || focusRow is not { } row || sender is not Button { Tag: string kind }) return;
        var target = Enum.Parse<BlockKind>(kind);
        if (row.Kind == target) return;
        if (target == BlockKind.Paragraph) MakeParagraph(row);
        else row.SetKind(target);
        FinishEditing(row);
    }

    private void MakeParagraph(EditorRow row)
    {
        while (row.Depth > 0) Outdent(row);
        int start = rows.IndexOf(row);
        int end = SubtreeEnd(start);
        for (int i = start + 1; i < end; i++) rows[i].Depth--;
        row.SetKind(BlockKind.Paragraph);
    }

    private void ChangeIndent(object sender, RoutedEventArgs e)
    {
        if (editing is null || focusRow is not { Kind: not BlockKind.Paragraph } row || sender is not Button { Tag: string direction })
            return;
        if (direction == "Out") Outdent(row);
        else
        {
            int start = rows.IndexOf(row);
            int previous = start - 1;
            while (previous >= 0 && rows[previous].Depth > row.Depth) previous--;
            if (previous < 0 || rows[previous].Depth != row.Depth || rows[previous].Kind == BlockKind.Paragraph)
            {
                DeskStatus.Text = "请先在同级的前一个位置添加项目符号或待办。";
                return;
            }
            int end = SubtreeEnd(start);
            if (rows.Skip(start).Take(end - start).Any(block => block.Depth >= 32))
            {
                DeskStatus.Text = "已达到列表缩进上限。";
                return;
            }
            for (int i = start; i < end; i++) rows[i].Depth++;
        }
        FinishEditing(row);
    }

    private void Outdent(EditorRow row)
    {
        if (row.Depth == 0) return;
        int start = rows.IndexOf(row);
        int end = SubtreeEnd(start);
        int parent = start - 1;
        while (rows[parent].Depth >= row.Depth) parent--;
        int parentEnd = SubtreeEnd(parent);
        int count = end - start;
        int destination = parentEnd - count;
        for (int offset = count - 1; offset >= 0; offset--)
        {
            rows[start + offset].Depth--;
            if (destination != start) rows.Move(start + offset, destination + offset);
        }
    }

    private void AddParagraph(object sender, RoutedEventArgs e)
    {
        if (editing is null) return;
        var row = new EditorRow(BlockKind.Paragraph, "", false, 0, EditChanged);
        rows.Add(row);
        FinishEditing(row, caret: 0);
    }

    private void RemoveBlock(object sender, RoutedEventArgs e)
    {
        if (editing is null || focusRow is not { } row) return;
        int start = rows.IndexOf(row);
        if (start < 0) return;
        int end = SubtreeEnd(start);
        for (int i = start + 1; i < end; i++) rows[i].Depth--;
        rows.RemoveAt(start);
        if (rows.Count == 0) rows.Add(new(BlockKind.Paragraph, "", false, 0, EditChanged));
        FinishEditing(rows[Math.Min(start, rows.Count - 1)]);
    }

    private void FinishEditing(EditorRow row, int caret = -1)
    {
        focusRow = row;
        FocusInput(row, caret);
        UpdateNoteCommands();
        EditChanged();
    }
}
