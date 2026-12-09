namespace Secret.Core;

public sealed partial class VaultSession
{
    public Task PlaceFolderAsync(Guid id, Guid parent, Guid? anchor = null, bool after = false) => Mutate(() =>
    {
        Folder source = FolderIn(id);
        if (source.ParentId is null) throw new ArgumentException("根目录不能移动。");
        for (Folder? cursor = FolderIn(parent); cursor is not null;
             cursor = cursor.ParentId is Guid next ? FolderIn(next) : null)
        {
            if (cursor.Id == id) throw new ArgumentException("目录不能移动到自身或下级目录。");
        }
        if (source.ParentId == parent && anchor is null) return true;

        UniqueFolder(parent, source.Name, id);
        var siblings = current.Folders.Where(folder => folder.ParentId == parent && folder.Id != id)
            .OrderBy(folder => folder.Order).ToList();
        InsertAt(siblings, [source with { ParentId = parent }], anchor, after, item => item.Id);
        var ordered = siblings.Select((folder, index) => folder with { Order = index + 1L }).ToDictionary(folder => folder.Id);
        var updated = current.Folders.Select(folder => ordered.GetValueOrDefault(folder.Id, folder)).ToArray();
        if (!updated.SequenceEqual(current.Folders)) SetIndex(current with { Folders = updated });
        return true;
    });

    public Task MoveEntriesAsync(IEnumerable<Guid> ids, Guid folder, Guid? anchor = null, bool after = false)
    {
        var selected = ids.ToHashSet();
        return Mutate(() =>
        {
            FolderIn(folder);
            Entry[] moving = EntriesIn(selected).OrderBy(entry => entry.Order).ToArray();
            if (anchor is Guid reference)
            {
                Entry sibling = EntryIn(reference);
                if (moving.Any(entry => entry.IsPinned != sibling.IsPinned))
                    throw new ArgumentException("请在置顶项或普通项各自的区域内排序。");
            }
            var siblings = current.Entries.Where(entry => entry.FolderId == folder && !selected.Contains(entry.Id))
                .OrderBy(entry => entry.Order).ToList();
            InsertAt(siblings, moving.Select(entry => entry with { FolderId = folder }), anchor, after, entry => entry.Id);
            var ordered = siblings.Select((entry, index) => entry with { Order = index + 1L }).ToDictionary(entry => entry.Id);
            var updated = current.Entries.Select(entry => ordered.GetValueOrDefault(entry.Id, entry)).ToArray();
            if (!updated.SequenceEqual(current.Entries)) SetIndex(current with { Entries = updated });
            return true;
        });
    }

    private Entry[] EntriesIn(HashSet<Guid> selected)
    {
        if (selected.Count == 0) throw new ArgumentException("请先选择条目。");
        Entry[] entries = current.Entries.Where(entry => selected.Contains(entry.Id)).ToArray();
        if (entries.Length != selected.Count) throw new IOException("部分选中的条目已不可用。");
        return entries;
    }

    private static void InsertAt<T>(List<T> siblings, IEnumerable<T> moving, Guid? anchor, bool after, Func<T, Guid> id)
    {
        if (anchor is not Guid reference)
        {
            siblings.AddRange(moving);
            return;
        }
        int position = siblings.FindIndex(item => id(item) == reference);
        if (position < 0) throw new IOException("排序位置已不可用。");
        siblings.InsertRange(after ? position + 1 : position, moving);
    }
}
