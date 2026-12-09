using System.ComponentModel;
using System.Globalization;
using Secret.Core;

namespace Secret.App;

internal sealed class ItemRow(Entry entry, string title, string detail, string? location = null, string? originalNameMatch = null)
    : INotifyPropertyChanged
{
    public Entry Entry { get; private set; } = entry;
    public string Title { get; private set; } = title;
    public string Detail { get; private set; } = detail;
    public string? Location { get; } = location;
    public string? OriginalNameMatch { get; } = originalNameMatch;
    public string GlyphKind => WorkspaceView.GlyphFor(Entry);
    public event PropertyChangedEventHandler? PropertyChanged;

    internal void Update(Entry current, string displayTitle)
    {
        if (!ReferenceEquals(Entry, current))
        {
            Entry = current;
            PropertyChanged?.Invoke(this, new(nameof(Entry)));
            string description = WorkspaceView.DescribeEntry(current);
            if (Detail != description)
            {
                Detail = description;
                PropertyChanged?.Invoke(this, new(nameof(Detail)));
            }
        }
        if (Title == displayTitle) return;
        Title = displayTitle;
        PropertyChanged?.Invoke(this, new(nameof(Title)));
    }
}

internal sealed class WorkspaceView : INotifyPropertyChanged
{
    public IReadOnlyList<ItemRow> Entries { get; private set; } = [];
    public string CountLabel => $"{Entries.Count} 个条目";
    public event PropertyChangedEventHandler? PropertyChanged;

    public bool ReadFolder(VaultSession session, Catalog catalog, Guid folder)
    {
        var ordered = catalog.Entries.Where(entry => entry.FolderId == folder)
            .OrderByDescending(entry => entry.IsPinned)
            .ThenBy(entry => entry.Order).ToArray();
        if (ordered.Length == Entries.Count && ordered.Select(e => e.Id).SequenceEqual(Entries.Select(row => row.Entry.Id)))
        {
            for (int i = 0; i < ordered.Length; i++)
                Entries[i].Update(ordered[i], session.DisplayTitle(ordered[i]));
            return false;
        }
        Entries = ordered.Select(entry => new ItemRow(entry, session.DisplayTitle(entry), DescribeEntry(entry))).ToArray();
        Notify();
        return true;
    }

    public void Clear()
    {
        Entries = [];
        Notify();
    }

    private void Notify()
    {
        PropertyChanged?.Invoke(this, new(nameof(Entries)));
        PropertyChanged?.Invoke(this, new(nameof(CountLabel)));
    }

    internal static string DescribeEntry(Entry entry)
    {
        if (entry.IsNote) return entry.IsPinned ? "置顶  ·  备忘录" : "备忘录";
        return $"{entry.Extension!.TrimStart('.').ToUpperInvariant()}  ·  {Bytes(entry.Bytes)}";
    }

    internal static string GlyphFor(Entry entry)
    {
        if (entry.IsNote) return "Note";
        if (!Attachments.TryGetKind(entry.Extension, out var kind)) return "File";
        return kind switch
        {
            AttachmentKind.Image => "Image",
            AttachmentKind.Pdf => "Pdf",
            AttachmentKind.Office => "Office",
            _ => "Text"
        };
    }

    internal static string Bytes(long length)
    {
        if (length < 1024) return $"{length.ToString(CultureInfo.CurrentCulture)} B";
        if (length < 1024 * 1024) return $"{(length / 1024d):0.#} KB";
        if (length < 1024L * 1024 * 1024) return $"{(length / 1048576d):0.#} MB";
        return $"{(length / 1073741824d):0.##} GB";
    }
}
