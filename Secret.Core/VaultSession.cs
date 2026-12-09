using System.Security.Cryptography;
using System.Text;

namespace Secret.Core;

public sealed record NoteRevision(string Title, NoteDocument Body);
public sealed record LockResult(int UnsavedNotes, string? Error);

public sealed partial class VaultSession : IAsyncDisposable
{
    private enum State { Open, Closing, Closed }
    private sealed record Draft(long Revision, NoteRevision Note);

    private readonly object gate = new();
    private readonly IVaultCrypto crypto;
    private readonly IVaultPlatform platform;
    private readonly IDisposable lease;
    private readonly VaultStore store;
    private readonly byte[] key;
    private readonly CancellationTokenSource active = new();
    private readonly Dictionary<Guid, Draft> drafts = [];
    private readonly Dictionary<Guid, long> savedRevisions = [];
    private readonly HashSet<Task> readers = [];
    private State state;
    private Catalog current;
    private long revision;
    private Task tail = Task.CompletedTask;
    private Task<LockResult>? closing;
    public string Root { get; }

    internal VaultSession(string root, WorkspaceHeader header, byte[] key, Catalog catalog,
        IVaultCrypto crypto, IVaultPlatform platform, IDisposable lease)
    {
        Root = root;
        current = catalog;
        this.crypto = crypto;
        this.platform = platform;
        this.lease = lease;
        this.key = key;
        store = new VaultStore(root, header, key, crypto, platform);
    }

    public Catalog ReadIndex()
    {
        lock (gate)
        {
            RequireOpen();
            return current with
            {
                Folders = [.. current.Folders],
                Entries = [.. current.Entries],
                Trash = current.Trash.Select(item => item with { Folders = [.. item.Folders], Entries = [.. item.Entries] }).ToArray()
            };
        }
    }

    public bool HasUnsaved
    {
        get { lock (gate) return drafts.Count != 0; }
    }

    public bool HasUnsavedNote(Guid id)
    {
        lock (gate) return drafts.ContainsKey(id);
    }

    public string DisplayTitle(Entry entry)
    {
        lock (gate)
        {
            RequireOpen();
            return drafts.TryGetValue(entry.Id, out var draft) ? draft.Note.Title : entry.Title;
        }
    }

    private void RequireOpen()
    {
        if (state != State.Open) throw new OperationCanceledException("工作区已锁定。");
    }

    private Task<T> EnqueueLocked<T>(Func<T> action)
    {
        var next = tail.ContinueWith(_ => action(), CancellationToken.None,
            TaskContinuationOptions.None, TaskScheduler.Default);
        tail = next;
        return next;
    }

    private Task<T> Mutate<T>(Func<T> action)
    {
        lock (gate)
        {
            RequireOpen();
            return EnqueueLocked(() =>
            {
                lock (gate) RequireOpen();
                return action();
            });
        }
    }

    private Task<T> ReaderLocked<T>(Func<CancellationToken, Task<T>> action, CancellationToken caller)
    {
        var token = CancellationTokenSource.CreateLinkedTokenSource(active.Token, caller);
        var task = Task.Run(() => action(token.Token));
        readers.Add(task);
        _ = task.ContinueWith(_ =>
        {
            lock (gate) readers.Remove(task);
            token.Dispose();
        }, TaskScheduler.Default);
        return task;
    }

    private void Commit(Action action, CancellationToken cancellation = default, bool closingSave = false)
    {
        lock (gate)
        {
            if (!closingSave || state != State.Closing) RequireOpen();
            cancellation.ThrowIfCancellationRequested();
            action();
        }
    }

    private void SetIndex(Catalog changed, CancellationToken token = default, bool closingSave = false,
        Action? after = null, Action? beforePublish = null)
    {
        changed = changed with { Sequence = checked(current.Sequence + 1) };
        store.ReplaceCatalog(changed, publish => Commit(() =>
        {
            beforePublish?.Invoke();
            publish();
            current = changed;
            after?.Invoke();
        }, token, closingSave));
    }

    private Folder FolderIn(Guid id) =>
        current.Folders.FirstOrDefault(folder => folder.Id == id) ?? throw new IOException("目录已不可用。");

    private Entry EntryIn(Guid id) =>
        current.Entries.FirstOrDefault(item => item.Id == id) ?? throw new IOException("条目已不可用。");

    private static string NameOf(string input, string fallback = "")
    {
        string name = input.Trim().Replace('\r', ' ').Replace('\n', ' ');
        if (name.Length == 0) name = fallback;
        if (string.IsNullOrWhiteSpace(name) || name.Length > 240)
            throw new ArgumentException("名称不能为空，且最多 240 个字符。");
        return name;
    }

    private void UniqueFolder(Guid parent, string name, Guid exclude = default)
    {
        if (current.Folders.Any(folder => folder.ParentId == parent && folder.Id != exclude &&
            string.Equals(folder.Name, name, StringComparison.OrdinalIgnoreCase)))
            throw new IOException("当前目录下已有同名目录。");
    }

    public Task<Guid> CreateFolderAsync(Guid parent, string name) =>
        Mutate(() => AddFolder(parent, name, keepBoth: false, CancellationToken.None));

    private Guid AddFolder(Guid parent, string name, bool keepBoth, CancellationToken token)
    {
        FolderIn(parent);
        name = NameOf(name);
        if (keepBoth) name = AvailableFolderName(name, parent, current.Folders);
        else UniqueFolder(parent, name);
        var folder = new Folder(Guid.NewGuid(), parent, name, current.Sequence + 1);
        SetIndex(current with { Folders = [.. current.Folders, folder] }, token);
        return folder.Id;
    }

    public Task RenameFolderAsync(Guid id, string name) => Mutate(() =>
    {
        Folder folder = FolderIn(id);
        if (folder.ParentId is not Guid parent) throw new ArgumentException("根目录不能重命名。");
        name = NameOf(name);
        UniqueFolder(parent, name, id);
        SetIndex(current with { Folders = current.Folders.Select(f => f.Id == id ? f with { Name = name } : f).ToArray() });
        return true;
    });

    public Task MoveFolderAsync(Guid id, Guid parent) => PlaceFolderAsync(id, parent);

    public Task MoveEntryAsync(Guid id, Guid folder) => MoveEntriesAsync([id], folder);

    public Task RenameEntryAsync(Guid id, string title) => Mutate(() =>
    {
        Entry entry = EntryIn(id);
        if (entry.IsNote) throw new ArgumentException("请在备忘录编辑器中修改标题。");
        title = NameOf(title);
        SetIndex(current with { Entries = current.Entries.Select(e => e.Id == id ? e with { Title = title } : e).ToArray() });
        return true;
    });

    public Task SetNotePinnedAsync(Guid id, bool pinned) => Mutate(() =>
    {
        Entry entry = EntryIn(id);
        if (!entry.IsNote) throw new ArgumentException("只有备忘录可以置顶。");
        if (entry.IsPinned != pinned)
        {
            SetIndex(current with
            {
                Version = Documents.CatalogVersion,
                Entries = current.Entries.Select(item => item.Id == id ? item with { IsPinned = pinned } : item).ToArray()
            });
        }
        return true;
    });

    public Task<Guid> CreateNoteAsync(Guid folder) => Mutate(() =>
    {
        FolderIn(folder);
        Guid id = Guid.NewGuid();
        Guid objectId = Guid.NewGuid();
        byte[] content = Documents.Encode(NoteDocument.Empty);
        try
        {
            using var input = new MemoryStream(content, writable: false);
            store.WriteObject(objectId, input, content.Length, active.Token, publish => Commit(publish));
            var entry = new Entry(id, folder, "未命名备忘录", true, objectId, null, null, content.Length,
                DateTimeOffset.UtcNow, current.Sequence + 1);
            SetIndex(current with { Entries = [.. current.Entries, entry] });
            return id;
        }
        finally { CryptographicOperations.ZeroMemory(content); }
    });

    public Task<Guid> ImportAsync(Guid folder, string path, CancellationToken token = default) => Mutate(() =>
    {
        FolderIn(folder);
        string original = Path.GetFileName(path);
        string extension = Path.GetExtension(original);
        if (!Attachments.TryGetKind(extension, out _))
            throw new InvalidDataException("Secret 未支持这类文件后缀。");
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token, active.Token);
        var ct = cancellation.Token;
        ct.ThrowIfCancellationRequested();
        using var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.SequentialScan);
        long length = source.Length;
        Guid id = Guid.NewGuid();
        Guid objectId = Guid.NewGuid();
        string title = original;
        var titles = current.Entries.Where(e => e.FolderId == folder).Select(e => e.Title)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        for (int copy = 2; titles.Contains(title); copy++)
            title = $"{Path.GetFileNameWithoutExtension(original)} ({copy}){extension}";
        store.WriteObject(objectId, source, length, ct, publish => Commit(publish, ct));
        var entry = new Entry(id, folder, title, false, objectId, original, extension, length,
            DateTimeOffset.UtcNow, current.Sequence + 1);
        SetIndex(current with { Entries = [.. current.Entries, entry] }, ct);
        return id;
    });

    public void Edit(Guid id, NoteRevision draft)
    {
        lock (gate)
        {
            RequireOpen();
            if (!EntryIn(id).IsNote) throw new ArgumentException("附件使用只读预览。");
            drafts[id] = new Draft(++revision, draft);
        }
    }

    public Task<NoteRevision> ReadNoteAsync(Guid id, CancellationToken token = default)
    {
        lock (gate)
        {
            RequireOpen();
            if (drafts.TryGetValue(id, out var draft)) return Task.FromResult(draft.Note);
            Entry entry = EntryIn(id);
            if (!entry.IsNote) throw new ArgumentException("所选条目不是备忘录。");
            return ReaderLocked(ct => Task.FromResult(new NoteRevision(entry.Title, store.ReadNote(entry, ct))), token);
        }
    }

    public Task<byte[]> ReadPreviewAsync(Guid id, int memoryBudget, CancellationToken token = default)
    {
        lock (gate)
        {
            RequireOpen();
            Entry entry = EntryIn(id);
            return ReaderLocked(ct => Task.FromResult(store.ReadObjectInMemory(entry, memoryBudget, ct)), token);
        }
    }

    public Task SaveAsync()
    {
        lock (gate)
        {
            RequireOpen();
            var pending = drafts.ToArray();
            return EnqueueLocked(() =>
            {
                Save(pending, active.Token, isClosing: false);
                return true;
            });
        }
    }

    private void Save(KeyValuePair<Guid, Draft>[] pending, CancellationToken token, bool isClosing)
    {
        var errors = new List<Exception>();
        foreach (var (id, draft) in pending)
        {
            token.ThrowIfCancellationRequested();
            if (savedRevisions.GetValueOrDefault(id) >= draft.Revision) continue;
            try { SaveOne(id, draft, token, isClosing); }
            catch (Exception ex) when (ex is not OperationCanceledException) { errors.Add(ex); }
        }
        if (errors.Count != 0)
            throw new IOException($"有 {errors.Count} 篇备忘录无法保存。{errors[0].Message}", errors[0]);
    }

    private void SaveOne(Guid id, Draft draft, CancellationToken token, bool isClosing)
    {
        Entry entry = EntryIn(id);
        Documents.ValidateNote(draft.Note.Body);
        string title = NameOf(draft.Note.Title, "未命名备忘录");
        byte[] bytes = Documents.Encode(draft.Note.Body);
        try
        {
            if (bytes.Length > Documents.NoteLimit) throw new IOException("备忘录正文达到 16 MiB 上限。");
            Guid objectId = Guid.NewGuid();
            using var source = new MemoryStream(bytes, writable: false);
            store.WriteObject(objectId, source, bytes.Length, token, publish => Commit(publish, token, isClosing));
            var changed = entry with { ObjectId = objectId, Title = title, Bytes = bytes.Length };
            var index = current with { Entries = current.Entries.Select(e => e.Id == id ? changed : e).ToArray() };
            SetIndex(index, token, isClosing, () =>
            {
                savedRevisions[id] = draft.Revision;
                if (drafts.TryGetValue(id, out var newer) && newer.Revision == draft.Revision) drafts.Remove(id);
            });
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private bool IsWorkspacePath(string path)
    {
        string root = Root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Equals(root, StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    public Task ExportAsync(Guid id, string destination, CancellationToken token = default)
    {
        string path = platform.CanonicalPath(destination);
        if (IsWorkspacePath(path))
            throw new IOException("请将可读副本保存到工作区之外。");
        if (platform.InspectFile(path).HasValue) throw new PublishConflictException();
        lock (gate)
        {
            RequireOpen();
            var pending = drafts.Where(item => item.Key == id).ToArray();
            var snapshot = EnqueueLocked(() =>
            {
                using var ct = CancellationTokenSource.CreateLinkedTokenSource(active.Token, token);
                Save(pending, ct.Token, isClosing: false);
                return EntryIn(id);
            });
            return ReaderLocked(async ct =>
            {
                var entry = await snapshot.ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                using var output = platform.StageFile(path, containsPlaintext: true);
                if (entry.IsNote)
                {
                    var body = store.ReadNote(entry, ct);
                    byte[] bytes = Encoding.UTF8.GetBytes(NoteMarkdown.Render(entry.Title, body));
                    try { output.Content.Write(bytes); }
                    finally { CryptographicOperations.ZeroMemory(bytes); }
                }
                else store.ReadObject(entry, output.Content, ct);
                VaultStore.Flush(output.Content);
                Commit(() => output.Publish(null), ct);
                return true;
            }, token);
        }
    }

    public Task BackupAsync(string destination, CancellationToken token = default,
        IProgress<TransferProgress>? progress = null)
    {
        string path = platform.CanonicalPath(destination);
        if (!string.Equals(Path.GetExtension(path), ".secretbackup", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("备份应保存为 .secretbackup 文件。");
        if (platform.InspectFile(path).HasValue) throw new PublishConflictException();
        lock (gate)
        {
            RequireOpen();
            var pending = drafts.ToArray();
            var snapshot = EnqueueLocked(() =>
            {
                using var ct = CancellationTokenSource.CreateLinkedTokenSource(active.Token, token);
                Save(pending, ct.Token, isClosing: false);
                return current;
            });
            return ReaderLocked(async ct =>
            {
                var index = await snapshot.ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                using var output = platform.StageFile(path, containsPlaintext: false);
                BackupArchive.Write(output.Content, store, index, crypto, key, ct, progress);
                VaultStore.Flush(output.Content);
                Commit(() => output.Publish(null), ct);
                return true;
            }, token);
        }
    }

    public Task<LockResult> LockAsync()
    {
        lock (gate)
        {
            if (closing is not null) return closing;
            state = State.Closing;
            var pending = drafts.ToArray();
            var jobs = readers.ToArray();
            var commitNotes = EnqueueLocked(() =>
            {
                Save(pending, CancellationToken.None, isClosing: true);
                return true;
            });
            closing = Task.Run(async () =>
            {
                string? message = null;
                try
                {
                    await active.CancelAsync().ConfigureAwait(false);
                    try { await Task.WhenAll(jobs).ConfigureAwait(false); }
                    catch (Exception) { /* Original operation handles its own result. */ }
                    try { await commitNotes.ConfigureAwait(false); }
                    catch (Exception ex) { message = ex.Message; }
                    try { store.CollectOrphans(current); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { message ??= ex.Message; }
                }
                finally
                {
                    lock (gate) state = State.Closed;
                    CryptographicOperations.ZeroMemory(key);
                    active.Dispose();
                    lease.Dispose();
                }
                lock (gate)
                {
                    var result = new LockResult(drafts.Count, message);
                    drafts.Clear();
                    savedRevisions.Clear();
                    current = new Catalog(1, 0, Guid.Empty, [], []);
                    return result;
                }
            });
            return closing;
        }
    }

    public async ValueTask DisposeAsync() => await LockAsync().ConfigureAwait(false);
}
