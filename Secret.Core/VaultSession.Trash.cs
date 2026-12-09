namespace Secret.Core;

public sealed record RecycledRestore(string Name, Guid FolderId, string Location);

public sealed partial class VaultSession
{
    public Task RecycleEntryAsync(Guid id) => RecycleEntriesAsync([id]);

    public Task RecycleEntriesAsync(IEnumerable<Guid> ids)
    {
        var selected = ids.ToHashSet();
        return Mutate(() =>
        {
            EntriesIn(selected);
            SaveBeforeRecycling(selected);
            var folders = current.Folders.ToDictionary(folder => folder.Id);
            var locations = new Dictionary<Guid, string>();
            DateTimeOffset deleted = DateTimeOffset.UtcNow;
            var items = EntriesIn(selected).Select(entry =>
            {
                if (!locations.TryGetValue(entry.FolderId, out string? location))
                    locations.Add(entry.FolderId, location = FolderLocation(entry.FolderId, folders));
                return new RecycledItem(entry.Id, entry.FolderId, location, deleted, [], [entry]);
            }).ToArray();
            PublishRecycling(items, [], selected);
            return true;
        });
    }

    public Task RecycleFolderAsync(Guid id) => Mutate(() =>
    {
        Folder folder = FolderIn(id);
        if (folder.ParentId is not Guid parent) throw new ArgumentException("工作区根目录不能移入回收站。");

        var children = current.Folders.ToLookup(item => item.ParentId);
        var folderIds = new HashSet<Guid>();
        var remaining = new Stack<Guid>();
        remaining.Push(id);
        while (remaining.TryPop(out Guid childId))
        {
            folderIds.Add(childId);
            foreach (var child in children[childId]) remaining.Push(child.Id);
        }

        var entryIds = current.Entries.Where(entry => folderIds.Contains(entry.FolderId)).Select(entry => entry.Id).ToHashSet();
        SaveBeforeRecycling(entryIds);
        Folder[] folders = current.Folders.Where(child => folderIds.Contains(child.Id))
            .Select(child => child.Id == id ? child with { ParentId = null } : child).ToArray();
        Entry[] entries = current.Entries.Where(entry => entryIds.Contains(entry.Id)).ToArray();
        string location = FolderLocation(parent, current.Folders.ToDictionary(child => child.Id));
        var item = new RecycledItem(id, parent, location, DateTimeOffset.UtcNow, folders, entries);
        PublishRecycling([item], folderIds, entryIds);
        return true;
    });

    private void SaveBeforeRecycling(HashSet<Guid> entryIds)
    {
        KeyValuePair<Guid, Draft>[] pending;
        lock (gate)
        {
            RequireOpen();
            pending = drafts.Where(item => entryIds.Contains(item.Key)).ToArray();
        }
        Save(pending, active.Token, isClosing: false);
    }

    private void PublishRecycling(RecycledItem[] items, HashSet<Guid> folderIds, HashSet<Guid> entryIds)
    {
        SetIndex(current with
        {
            Version = Documents.CatalogVersion,
            Folders = current.Folders.Where(folder => !folderIds.Contains(folder.Id)).ToArray(),
            Entries = current.Entries.Where(entry => !entryIds.Contains(entry.Id)).ToArray(),
            Trash = [.. current.Trash, .. items]
        }, beforePublish: () =>
        {
            if (drafts.Keys.Any(entryIds.Contains))
                throw new IOException("内容刚刚修改，请保存后重试移到回收站。");
        });
    }

    public async Task<RecycledRestore> RestoreRecycledAsync(Guid id) =>
        (await RestoreRecycledManyAsync([id]).ConfigureAwait(false))[0];

    public Task<RecycledRestore[]> RestoreRecycledManyAsync(IEnumerable<Guid> ids)
    {
        var selected = ids.ToHashSet();
        return Mutate(() =>
        {
            var items = RecycledIn(selected);
            var folders = current.Folders.ToList();
            var byId = folders.ToDictionary(folder => folder.Id);
            var entries = current.Entries.ToList();
            var restored = new List<RecycledRestore>();
            // A separately recycled item's parent can only have been recycled later.
            foreach (var item in items.Reverse())
            {
                Guid destination = byId.ContainsKey(item.ParentId) ? item.ParentId : current.RootId;
                string name = item.Name;
                if (item.IsFolder)
                {
                    name = AvailableFolderName(name, destination, folders);
                    foreach (var folder in item.Folders)
                    {
                        var child = folder.Id == item.Id ? folder with { ParentId = destination, Name = name } : folder;
                        folders.Add(child);
                        byId.Add(child.Id, child);
                    }
                    entries.AddRange(item.Entries);
                }
                else entries.Add(item.Entries[0] with { FolderId = destination });
                restored.Add(new(name, destination, FolderLocation(destination, byId)));
            }
            SetIndex(current with
            {
                Folders = folders.ToArray(),
                Entries = entries.ToArray(),
                Trash = current.Trash.Where(item => !selected.Contains(item.Id)).ToArray()
            });
            return restored.ToArray();
        });
    }

    public Task PurgeRecycledAsync(Guid id) => PurgeRecycledManyAsync([id]);

    public Task PurgeRecycledManyAsync(IEnumerable<Guid> ids)
    {
        var selected = ids.ToHashSet();
        return Mutate(() =>
        {
            RecycledIn(selected);
            // Lock and open collect unreferenced objects after active readers finish with their snapshots.
            SetIndex(current with { Trash = current.Trash.Where(item => !selected.Contains(item.Id)).ToArray() });
            return true;
        });
    }

    private RecycledItem[] RecycledIn(HashSet<Guid> selected)
    {
        if (selected.Count == 0) throw new ArgumentException("请先选择回收站条目。");
        RecycledItem[] items = current.Trash.Where(item => selected.Contains(item.Id)).ToArray();
        if (items.Length != selected.Count) throw new IOException("部分选中的回收站条目已不可用。");
        return items;
    }

    private static string FolderLocation(Guid id, IReadOnlyDictionary<Guid, Folder> folders)
    {
        var names = new Stack<string>();
        for (Guid? next = id; next is Guid folderId; next = folders[folderId].ParentId)
            names.Push(folders[folderId].Name);
        return string.Join(" / ", names);
    }

    private static string AvailableFolderName(string name, Guid parent, IEnumerable<Folder> folders)
    {
        var used = folders.Where(folder => folder.ParentId == parent).Select(folder => folder.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        string candidate = name;
        for (int copy = 2; used.Contains(candidate); copy++)
        {
            string suffix = $" ({copy})";
            int length = Math.Min(name.Length, 240 - suffix.Length);
            if (char.IsHighSurrogate(name[length - 1])) length--;
            candidate = name[..length] + suffix;
        }
        return candidate;
    }
}
