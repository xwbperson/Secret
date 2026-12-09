using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Secret.App;
using Secret.Core;
using Secret.Windows;

internal static partial class Program
{
    private static void PressKey(UIElement element, Key key)
    {
        element.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(element)!,
            Environment.TickCount, key) { RoutedEvent = Keyboard.PreviewKeyDownEvent });
    }

    private static void VerifyEditorRecovery(MainWindow window, string root, WindowsVaultPlatform platform)
    {
        T Find<T>(string name) where T : FrameworkElement => (T)window.FindName(name);
        static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Click(Find<Button>("LockButton"));
        Wait(() => Find<Grid>("Gate").IsVisible);
        string vault = Path.Combine(root, "gui-restored");
        var service = new VaultService(new NativeCrypto(), platform);
        Guid note, otherNote;
        var seed = service.Open(vault, Password);
        try
        {
            var paragraphs = Enumerable.Range(1, 1996).Select(i => new NoteBlock(BlockKind.Paragraph, $"第 {i} 段"));
            var group = new NoteBlock(BlockKind.Bullet, "父项", Children: [
                new(BlockKind.Task, "尾部待办", false, [new(BlockKind.Bullet, "随待办移动的子项")]),
                new(BlockKind.Bullet, "尾部同级")]);
            note = seed.CreateNoteAsync(seed.ReadIndex().RootId).GetAwaiter().GetResult();
            seed.Edit(note, new("长备忘录", new NoteDocument(1, [.. paragraphs, group])));
            otherNote = seed.CreateNoteAsync(seed.ReadIndex().RootId).GetAwaiter().GetResult();
            seed.Edit(otherNote, new("另一篇已保存", NoteDocument.Empty));
        }
        finally { seed.LockAsync().GetAwaiter().GetResult(); }
        Find<PasswordBox>("PasswordInput").Password = Encoding.UTF8.GetString(Password);
        Click(Find<Button>("ConfirmGate"));
        Wait(() => Find<Grid>("Desk").IsVisible);
        var entries = Find<ListBox>("EntryList");
        var longEntry = entries.Items.Cast<object>().Single(row => RowEntry(row).Id == note);
        entries.SelectedItem = longEntry;
        entries.SelectedItems.Add(entries.Items.Cast<object>().First(row => row != longEntry));
        var multiple = entries.SelectedItems.Cast<object>().ToArray();
        Click(Find<Button>("GlobalSearchButton"));
        PressKey(Find<TextBox>("SearchInput"), Key.Escape);
        Check(multiple.Length == 2 && multiple.All(entries.SelectedItems.Contains) && Find<StackPanel>("MultiEntryPanel").IsVisible,
            "从目录多选进入搜索后按 Esc 返回原来的选择");
        entries.UnselectAll();
        entries.SelectedItem = longEntry;
        var body = Find<ListBox>("BlockHost");
        Wait(() => body.IsVisible && body.Items.Count == 2000);
        window.UpdateLayout();
        int realized = Descendants<TextBox>(body).Count();
        Check(realized is > 0 and < 100, "两千段备忘录首次打开仅创建视口附近的输入框");
        var listSource = entries.ItemsSource;
        SetText(Input(0), "开头的修改");
        var last = Input(1999);
        SetText(last, "尾部同级已改");
        last.Select(2, 3);
        Click(Find<Button>("GlobalSearchButton"));
        PressKey(Find<TextBox>("SearchInput"), Key.Escape);
        Check(entries.SelectedItem == longEntry && body.IsVisible && last.IsKeyboardFocused &&
              last.SelectedText == "同级已", "从长备忘录退出搜索，恢复尾部段落、光标与选区");
        var task = Input(1997);
        var container = (ListBoxItem)body.ItemContainerGenerator.ContainerFromIndex(1997);
        var checkbox = Descendants<CheckBox>(container).Single();
        checkbox.SetCurrentValue(CheckBox.IsCheckedProperty, true);
        task.Focus();
        Click(Find<Button>("OutdentButton"));
        Check(body.Items.Count == 2000 && Input(1997).Text == "尾部同级已改" &&
              Input(1998).Text == "尾部待办" && Input(1999).Text == "随待办移动的子项",
            "长备忘录取消缩进时完整移动子树并保留后续同级项");
        var lastChild = Input(1999);
        lastChild.CaretIndex = lastChild.Text.Length;
        PressKey(lastChild, Key.Enter);
        Check(body.Items.Count == 2001 && Keyboard.FocusedElement is TextBox newBox &&
              newBox.DataContext == body.Items[2000], "在虚拟化编辑区末尾按回车后光标进入新行");
        SetText(Input(2000), "新子项");
        Wait(() => Find<TextBlock>("NoteSaveState").Text == "已保存");
        Check(ReferenceEquals(listSource, entries.ItemsSource) && entries.SelectedItem == longEntry,
            "自动保存后保留目录列表及当前选择");

        var title = Find<TextBox>("NoteTitle");
        string catalog = Path.Combine(vault, "catalog.enc");
        using (File.Open(catalog, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            SetText(title, "关闭失败后保留的草稿");
            RespondToClose(discard: false);
            Check(Find<Grid>("Desk").IsVisible && Find<Border>("SaveAlert").IsVisible &&
                  title.Text == "关闭失败后保留的草稿", "关闭时保存失败可以返回编辑，保留草稿并显示重试入口");
            entries.SelectedItem = entries.Items.Cast<object>().Single(row => RowEntry(row).Id == otherNote);
            Wait(() => title.Text == "另一篇已保存");
            Check(!title.CanUndo && Find<TextBlock>("NoteSaveState").Text == "已保存" && Find<Border>("SaveAlert").IsVisible,
                "切换备忘录后清空上一标题的撤销历史，已提交文章显示自己的保存状态");
            entries.SelectedItem = longEntry;
            Wait(() => title.Text == "关闭失败后保留的草稿");
            Check(Find<TextBlock>("NoteSaveState").Text == "有修改尚未保存", "返回失败的草稿仍显示该篇的待保存状态");
        }
        Click(Find<Button>("RetrySave"));
        Wait(() => Find<TextBlock>("NoteSaveState").Text == "已保存" && !Find<Border>("SaveAlert").IsVisible);
        using (File.Open(catalog, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            title.Text = "明确放弃的草稿";
            RespondToClose(discard: true);
            Wait(() => !window.IsVisible);
        }
        var reopened = service.Open(vault, Password);
        try
        {
            var saved = reopened.ReadNoteAsync(note).GetAwaiter().GetResult();
            var blocks = saved.Body.Blocks;
            Check(saved.Title == "关闭失败后保留的草稿", "保存恢复后可提交草稿，明确退出后保留最近成功的版本");
            Check(blocks.Length == 1998 && blocks[0].Text == "开头的修改" &&
                  blocks[^2].Children is [{ Text: "尾部同级已改" }] &&
                  blocks[^1] is { Kind: BlockKind.Task, Checked: true, Children: [{ Text: "随待办移动的子项" }, { Text: "新子项" }] },
                "重开工作区后核对长备忘录首尾、待办勾选、嵌套顺序与新增段落");
        }
        finally { reopened.LockAsync().GetAwaiter().GetResult(); }

        TextBox Input(int index)
        {
            body.ScrollIntoView(body.Items[index]);
            body.UpdateLayout();
            var item = (ListBoxItem)body.ItemContainerGenerator.ContainerFromIndex(index);
            var input = Descendants<TextBox>(item).Single();
            input.Focus();
            return input;
        }

        static void SetText(TextBox input, string text)
        {
            input.SelectAll();
            input.SelectedText = text;
        }

        void RespondToClose(bool discard)
        {
            bool answered = false, safeDefault = false;
            var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(20) };
            timer.Tick += (_, _) =>
            {
                var dialog = window.OwnedWindows.Cast<Window>().FirstOrDefault(w => w.IsVisible && w.Title == "关闭工作区");
                if (dialog is null) return;
                timer.Stop();
                var buttons = Descendants<Button>(dialog).ToArray();
                var exit = buttons.Single(b => Equals(b.Content, "仍然退出"));
                safeDefault = buttons.Any(b => Equals(b.Content, "返回编辑") && b.IsCancel && b.IsDefault) &&
                              !exit.IsDefault && !Find<Grid>("Desk").IsVisible;
                answered = true;
                if (discard) Click(exit);
                else dialog.Close();
            };
            timer.Start();
            try
            {
                window.Close();
                Wait(() => answered);
            }
            finally { timer.Stop(); }
            Check(safeDefault, discard ? "仍然退出需要明确选择放弃" : "保存失败时遮挡工作区，默认返回编辑");
        }
    }
}
