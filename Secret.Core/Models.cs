using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Secret.Core;

public enum BlockKind { Paragraph, Bullet, Task }
public enum AttachmentKind { Image, Markdown, Text, Pdf, Office }

public sealed record NoteBlock(BlockKind Kind, string Text, bool? Checked = null, NoteBlock[]? Children = null);
public sealed record NoteDocument(int Version, NoteBlock[] Blocks)
{
    public static NoteDocument Empty { get; } = new(1, [new(BlockKind.Paragraph, "")]);
}

public sealed record Folder(Guid Id, Guid? ParentId, string Name, long Order);
public sealed record Entry(Guid Id, Guid FolderId, string Title, bool IsNote, Guid ObjectId,
    string? OriginalName, string? Extension, long Bytes, DateTimeOffset Imported, long Order)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsPinned { get; init; }
}

public sealed record RecycledItem(Guid Id, Guid ParentId, string OriginalLocation, DateTimeOffset DeletedAt,
    Folder[] Folders, Entry[] Entries)
{
    [JsonIgnore]
    public bool IsFolder => Folders.Length != 0;

    [JsonIgnore]
    public string Name => IsFolder ? Folders.First(folder => folder.Id == Id).Name : Entries[0].Title;
}

public sealed record Catalog(int Version, long Sequence, Guid RootId, Folder[] Folders, Entry[] Entries)
{
    public RecycledItem[] Trash { get; init; } = [];

    internal IEnumerable<Entry> StoredEntries() => Entries.Concat(Trash.SelectMany(item => item.Entries));
}

public static class Attachments
{
    private static readonly Dictionary<string, AttachmentKind> Types = new(StringComparer.OrdinalIgnoreCase)
    {
        [".jpg"] = AttachmentKind.Image, [".jpeg"] = AttachmentKind.Image, [".png"] = AttachmentKind.Image,
        [".gif"] = AttachmentKind.Image, [".webp"] = AttachmentKind.Image, [".bmp"] = AttachmentKind.Image,
        [".md"] = AttachmentKind.Markdown, [".txt"] = AttachmentKind.Text, [".json"] = AttachmentKind.Text,
        [".csv"] = AttachmentKind.Text, [".pdf"] = AttachmentKind.Pdf,
        [".doc"] = AttachmentKind.Office, [".docx"] = AttachmentKind.Office,
        [".ppt"] = AttachmentKind.Office, [".pptx"] = AttachmentKind.Office,
        [".xls"] = AttachmentKind.Office, [".xlsx"] = AttachmentKind.Office
    };

    public static IReadOnlyCollection<string> Extensions => Types.Keys;
    public static bool TryGetKind(string? extension, out AttachmentKind kind) =>
        Types.TryGetValue(extension ?? "", out kind);
}

internal static class Documents
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        MaxDepth = 112
    };

    internal const int NoteLimit = 16 * 1024 * 1024;
    internal const int CatalogLimit = 64 * 1024 * 1024;
    internal const int CatalogVersion = 2;

    internal static byte[] Encode<T>(T value) => JsonSerializer.SerializeToUtf8Bytes(value, Options);
    internal static T Decode<T>(ReadOnlySpan<byte> bytes)
    {
        try
        {
            return JsonSerializer.Deserialize<T>(bytes, Options) ??
                throw new InvalidDataException("工作区数据为空。");
        }
        catch (JsonException ex) { throw new InvalidDataException("工作区数据结构无法读取。", ex); }
    }

    internal static void ValidateNote(NoteDocument? note)
    {
        if (note?.Version != 1 || note.Blocks is null)
            throw new InvalidDataException("备忘录版本不受支持。");
        int count = 0;
        Visit(note.Blocks, 0);
        void Visit(NoteBlock[] blocks, int depth)
        {
            if (depth > 32) throw new InvalidDataException("备忘录列表层级过深。");
            foreach (var block in blocks)
            {
                if (++count > 100_000 || block is null || block.Text is null || !Enum.IsDefined(block.Kind)
                    || (block.Kind == BlockKind.Task) != block.Checked.HasValue
                    || (block.Kind == BlockKind.Paragraph && (depth > 0 || block.Children is { Length: > 0 })))
                    throw new InvalidDataException("备忘录段落或列表结构无效。");
                if (block.Children is { Length: > 0 } children) Visit(children, depth + 1);
            }
        }
    }

    internal static void ValidateCatalog(Catalog? catalog)
    {
        if (catalog is null || catalog.Version is not (1 or CatalogVersion) || catalog.Sequence < 0 ||
            catalog.Folders is null || catalog.Entries is null || catalog.Trash is null)
            throw new InvalidDataException("工作区索引版本或数据结构无效。");
        if (catalog.Version == 1 && (catalog.Trash.Length != 0 || catalog.Entries.Any(entry => entry is { IsPinned: true })))
            throw new InvalidDataException("旧版索引包含新版条目状态。");

        var allIds = new HashSet<Guid>();
        var objects = new HashSet<Guid>();
        var activeFolders = ValidateFolders(catalog.RootId, catalog.Folders, allIds);
        ValidateEntries(catalog.Entries, activeFolders, allIds, objects);

        foreach (var item in catalog.Trash)
        {
            if (item is null || item.Id == Guid.Empty || item.ParentId == Guid.Empty ||
                string.IsNullOrWhiteSpace(item.OriginalLocation) || item.Folders is null || item.Entries is null)
                throw new InvalidDataException("回收站索引记录无效。");

            if (item.IsFolder)
            {
                var folders = ValidateFolders(item.Id, item.Folders, allIds);
                if (folders.ContainsKey(item.ParentId))
                    throw new InvalidDataException("回收站目录不能包含自身的原父目录。");
                ValidateEntries(item.Entries, folders, allIds, objects);
            }
            else
            {
                if (item.Entries.Length != 1 || item.Entries[0] is not Entry entry ||
                    entry.Id != item.Id || entry.FolderId != item.ParentId)
                    throw new InvalidDataException("回收站条目记录无效。");
                ValidateEntry(entry, allIds, objects);
            }
        }
    }

    private static Dictionary<Guid, Folder> ValidateFolders(Guid rootId, Folder[] source, HashSet<Guid> allIds)
    {
        var folders = new Dictionary<Guid, Folder>();
        var names = new Dictionary<Guid, HashSet<string>>();
        foreach (var folder in source)
        {
            if (folder is null || folder.Id == Guid.Empty || string.IsNullOrWhiteSpace(folder.Name) ||
                folder.Order < 0 || !allIds.Add(folder.Id))
                throw new InvalidDataException("目录标识或名称无效。");
            folders.Add(folder.Id, folder);
            if (folder.ParentId is Guid parent)
            {
                if (!names.TryGetValue(parent, out var siblings))
                    names.Add(parent, siblings = new(StringComparer.OrdinalIgnoreCase));
                if (!siblings.Add(folder.Name)) throw new InvalidDataException("索引中有同级重名目录。");
            }
        }
        if (!folders.TryGetValue(rootId, out var root) || root.ParentId is not null)
            throw new InvalidDataException("索引根目录无效。");
        var connected = new HashSet<Guid> { root.Id };
        foreach (var folder in source)
        {
            var route = new HashSet<Guid>();
            var current = folder;
            while (!connected.Contains(current.Id))
            {
                if (!route.Add(current.Id) || current.ParentId is not Guid parent ||
                    !folders.TryGetValue(parent, out current!))
                    throw new InvalidDataException("目录索引存在断开或循环引用。");
            }
            connected.UnionWith(route);
        }
        return folders;
    }

    private static void ValidateEntries(Entry[] entries, Dictionary<Guid, Folder> folders,
        HashSet<Guid> allIds, HashSet<Guid> objects)
    {
        foreach (var entry in entries)
        {
            ValidateEntry(entry, allIds, objects);
            if (!folders.ContainsKey(entry.FolderId))
                throw new InvalidDataException("条目引用了无效的目录。");
        }
    }

    private static void ValidateEntry(Entry entry, HashSet<Guid> allIds, HashSet<Guid> objects)
    {
        if (entry is null || entry.Id == Guid.Empty || entry.FolderId == Guid.Empty || !allIds.Add(entry.Id) ||
            entry.ObjectId == Guid.Empty || !objects.Add(entry.ObjectId) || string.IsNullOrWhiteSpace(entry.Title) ||
            entry.Bytes < 0 || entry.Order < 0 || (entry.IsPinned && !entry.IsNote))
            throw new InvalidDataException("条目或其内容引用无效。");
        if (entry.IsNote)
        {
            if (entry.Bytes > NoteLimit || entry.OriginalName is not null || entry.Extension is not null)
                throw new InvalidDataException("备忘录对象信息无效。");
        }
        else if (string.IsNullOrEmpty(entry.OriginalName) || Path.GetFileName(entry.OriginalName) != entry.OriginalName ||
            !Attachments.TryGetKind(entry.Extension, out _) ||
            !string.Equals(Path.GetExtension(entry.OriginalName), entry.Extension, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("附件对象信息无效。");
    }
}

public static class NoteMarkdown
{
    public static string Render(string title, NoteDocument note)
    {
        Documents.ValidateNote(note);
        var output = new StringBuilder("# ").AppendLine(Escape(title.Replace('\n', ' ').Replace('\r', ' '))).AppendLine();
        bool priorList = false;
        foreach (var block in note.Blocks)
        {
            if (block.Kind == BlockKind.Paragraph)
            {
                if (priorList) output.AppendLine();
                output.AppendLine(Escape(block.Text)).AppendLine();
            }
            else ListItem(block, 0);
            priorList = block.Kind != BlockKind.Paragraph;
        }
        return output.ToString();

        void ListItem(NoteBlock block, int depth)
        {
            string pad = new(' ', depth * 2);
            string marker = block.Kind == BlockKind.Bullet ? "- " : block.Checked == true ? "- [x] " : "- [ ] ";
            string[] lines = Escape(block.Text).Split('\n');
            output.Append(pad).Append(marker).AppendLine(lines[0]);
            foreach (string line in lines.Skip(1)) output.Append(pad).Append("  ").AppendLine(line);
            if (block.Children is not null)
                foreach (var child in block.Children) ListItem(child, depth + 1);
        }
    }

    private static string Escape(string text)
    {
        var escaped = new StringBuilder();
        foreach (char c in text.Replace("\r\n", "\n").Replace('\r', '\n'))
        {
            if (c is >= '!' and <= '/' or >= ':' and <= '@' or >= '[' and <= '`' or >= '{' and <= '~') escaped.Append('\\');
            escaped.Append(c);
        }
        return escaped.ToString();
    }
}
