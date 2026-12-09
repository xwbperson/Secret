using System.Security.Cryptography;

namespace Secret.Core;

internal sealed class VaultStore(string root, WorkspaceHeader header, byte[] key,
    IVaultCrypto crypto, IVaultPlatform platform)
{
    internal string Root { get; } = root;
    internal WorkspaceHeader Header { get; } = header;
    private string IndexPath => Path.Combine(Root, "catalog.enc");
    private string ObjectsPath => Path.Combine(Root, "objects");

    internal string ObjectPath(Guid id) => Path.Combine(ObjectsPath, id.ToString("N"));

    internal static WorkspaceHeader ReadHeader(string root)
    {
        using var file = File.OpenRead(Path.Combine(root, "workspace.header"));
        return WorkspaceHeader.Parse(ProtectedIo.ReadLimited(file, WorkspaceHeader.Length));
    }

    internal Catalog ReadCatalog()
    {
        using var file = File.OpenRead(IndexPath);
        return DecodeCatalog(ProtectedIo.ReadLimited(file, Documents.CatalogLimit + 40));
    }

    internal Catalog DecodeCatalog(byte[] encrypted)
    {
        if (encrypted.Length < 40) throw new InvalidDataException("加密索引长度无效。");
        byte[] indexKey = Header.Subkey(key, "catalog");
        byte[]? bytes = null;
        try
        {
            bytes = crypto.Open(indexKey, encrypted.AsSpan(0, 24), encrypted.AsSpan(24), Header.Id.ToByteArray());
            var catalog = Documents.Decode<Catalog>(bytes);
            Documents.ValidateCatalog(catalog);
            return catalog;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(indexKey);
            if (bytes is not null) CryptographicOperations.ZeroMemory(bytes);
        }
    }

    internal byte[] EncodeCatalog(Catalog catalog)
    {
        Documents.ValidateCatalog(catalog);
        byte[] bytes = Documents.Encode(catalog);
        byte[] indexKey = Header.Subkey(key, "catalog");
        try
        {
            if (bytes.Length > Documents.CatalogLimit) throw new IOException("工作区索引达到容量上限。");
            byte[] nonce = RandomNumberGenerator.GetBytes(24);
            byte[] ciphertext = crypto.Seal(indexKey, nonce, bytes, Header.Id.ToByteArray());
            return [.. nonce, .. ciphertext];
        }
        finally
        {
            CryptographicOperations.ZeroMemory(indexKey);
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    internal void Initialize(Catalog catalog)
    {
        Directory.CreateDirectory(ObjectsPath);
        WriteNew(Path.Combine(Root, "workspace.header"), Header.Bytes);
        WriteNew(IndexPath, EncodeCatalog(catalog));
    }

    internal void ReplaceCatalog(Catalog catalog, Action<Action> commit)
    {
        FileStamp? expected = platform.InspectFile(IndexPath) ?? throw new IOException("工作区索引已不可用。");
        using var file = platform.StageFile(IndexPath, containsPlaintext: false);
        file.Content.Write(EncodeCatalog(catalog));
        Flush(file.Content);
        commit(() => file.Publish(expected));
    }

    internal void WriteObject(Guid id, Stream source, long length, CancellationToken token, Action<Action> commit)
    {
        string path = ObjectPath(id);
        using var output = platform.StageFile(path, containsPlaintext: false);
        byte[] objectKey = Header.Subkey(key, "object", id);
        try
        {
            using var stream = new ProtectedWriter(output.Content, crypto, objectKey, id.ToByteArray(), length);
            ProtectedIo.CopyExactly(source, stream, length, token);
            ProtectedIo.RequireEnd(source);
            stream.Complete();
            Flush(output.Content);
            commit(() => output.Publish(null));
        }
        finally { CryptographicOperations.ZeroMemory(objectKey); }
    }

    internal static FileStream OpenObjectFile(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.SequentialScan);

    internal void ReadObject(Entry entry, Stream output, CancellationToken token)
    {
        using var file = OpenObjectFile(ObjectPath(entry.ObjectId));
        ReadObjectFrom(entry, file, output, token);
    }

    private void ReadObjectFrom(Entry entry, Stream file, Stream output, CancellationToken token)
    {
        byte[] objectKey = Header.Subkey(key, "object", entry.ObjectId);
        try
        {
            using var reader = new ProtectedReader(file, crypto, objectKey, entry.ObjectId.ToByteArray(), token, entry.Bytes);
            ProtectedIo.CopyExactly(reader, output, entry.Bytes, token);
            ProtectedIo.RequireEnd(reader);
        }
        finally { CryptographicOperations.ZeroMemory(objectKey); }
    }

    internal byte[] ReadObjectInMemory(Entry entry, int budget, CancellationToken token)
    {
        if (entry.Bytes > budget) throw new InvalidDataException("该文件超出预览的内存预算，可以导出原件。");
        byte[] bytes = new byte[checked((int)entry.Bytes)];
        try
        {
            using var output = new MemoryStream(bytes, writable: true);
            ReadObject(entry, output, token);
            return bytes;
        }
        catch { CryptographicOperations.ZeroMemory(bytes); throw; }
    }

    internal NoteDocument ReadNote(Entry entry, CancellationToken token)
    {
        byte[] bytes = ReadObjectInMemory(entry, Documents.NoteLimit, token);
        try
        {
            var note = Documents.Decode<NoteDocument>(bytes);
            Documents.ValidateNote(note);
            return note;
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    internal void ValidateObject(Entry entry, Stream file, CancellationToken token)
    {
        if (entry.IsNote)
        {
            byte[] bytes = new byte[checked((int)entry.Bytes)];
            try
            {
                using var output = new MemoryStream(bytes, writable: true);
                ReadObjectFrom(entry, file, output, token);
                Documents.ValidateNote(Documents.Decode<NoteDocument>(bytes));
            }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }
        else ReadObjectFrom(entry, file, Stream.Null, token);
    }

    internal void VerifyObjectPaths(Catalog catalog)
    {
        if (!Directory.Exists(ObjectsPath)) throw new InvalidDataException("工作区缺少内容目录。");
        foreach (var entry in catalog.StoredEntries())
        {
            if (!File.Exists(ObjectPath(entry.ObjectId))) throw new InvalidDataException("工作区缺少索引引用的内容。");
        }
    }

    internal void CollectOrphans(Catalog catalog)
    {
        var reachable = catalog.StoredEntries().Select(e => e.ObjectId).ToHashSet();
        foreach (string path in Directory.EnumerateFiles(ObjectsPath, "*", SearchOption.TopDirectoryOnly))
        {
            string name = Path.GetFileName(path);
            if (Guid.TryParseExact(name, "N", out var id) && name == id.ToString("N") && !reachable.Contains(id))
            {
                try { File.Delete(path); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }

    internal static void WriteNew(string path, ReadOnlySpan<byte> bytes)
    {
        using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        file.Write(bytes);
        file.Flush(flushToDisk: true);
    }

    internal static void Flush(Stream stream)
    {
        if (stream is FileStream file) file.Flush(flushToDisk: true);
        else stream.Flush();
    }
}
