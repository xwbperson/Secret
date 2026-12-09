using System.Security.Cryptography;

namespace Secret.Core;

internal static class BackupArchive
{
    private static ReadOnlySpan<byte> Magic => "SECRETB1"u8;
    private const int BackupVersion = 1;

    internal static void Write(Stream destination, VaultStore store, Catalog catalog, IVaultCrypto crypto,
        byte[] key, CancellationToken token, IProgress<TransferProgress>? progress)
    {
        byte[] publicHeader = BuildHeader(store.Header);
        destination.Write(publicHeader);
        byte[] backupKey = store.Header.Subkey(key, "backup/1");
        try
        {
            using var encrypted = new ProtectedWriter(destination, crypto, backupKey, publicHeader);
            byte[] frozenIndex = store.EncodeCatalog(catalog);
            encrypted.WriteByte(1);
            ProtectedIo.WriteInt(encrypted, frozenIndex.Length);
            encrypted.Write(frozenIndex);
            Entry[] entries = catalog.StoredEntries().ToArray();
            ProtectedIo.WriteInt(encrypted, entries.Length);
            long completed = 0;
            foreach (Entry item in entries)
            {
                token.ThrowIfCancellationRequested();
                using var file = VaultStore.OpenObjectFile(store.ObjectPath(item.ObjectId));
                store.ValidateObject(item, file, token);
                file.Position = 0;
                encrypted.WriteByte(2);
                encrypted.Write(item.ObjectId.ToByteArray());
                ProtectedIo.WriteLong(encrypted, file.Length);
                ProtectedIo.CopyExactly(file, encrypted, file.Length, token);
                progress?.Report(new(++completed, entries.Length, "正在写入加密备份"));
            }
            token.ThrowIfCancellationRequested();
            encrypted.Complete();
        }
        finally { CryptographicOperations.ZeroMemory(backupKey); }
    }

    internal static (WorkspaceHeader Header, byte[] Public) ReadHeader(Stream input)
    {
        byte[] prefix = ProtectedIo.ReadBytes(input, 8);
        if (!prefix.AsSpan().SequenceEqual(Magic) || ProtectedIo.ReadInt(input) != BackupVersion ||
            ProtectedIo.ReadInt(input) != WorkspaceHeader.Length)
            throw new InvalidDataException("这不是受支持的 Secret 备份。");
        var header = WorkspaceHeader.Parse(ProtectedIo.ReadBytes(input, WorkspaceHeader.Length));
        return (header, BuildHeader(header));
    }

    internal static Catalog Restore(Stream input, byte[] publicHeader, VaultStore store, IVaultCrypto crypto,
        byte[] key, CancellationToken token, IProgress<TransferProgress>? progress)
    {
        byte[] backupKey = store.Header.Subkey(key, "backup/1");
        try
        {
            using var encrypted = new ProtectedReader(input, crypto, backupKey, publicHeader, token);
            if (encrypted.ReadByte() != 1) throw new InvalidDataException("备份缺少加密索引。");
            int indexLength = ProtectedIo.ReadInt(encrypted);
            if (indexLength < 40 || indexLength > Documents.CatalogLimit + 40)
                throw new InvalidDataException("备份索引长度无效。");
            byte[] index = ProtectedIo.ReadBytes(encrypted, indexLength);
            Catalog catalog = store.DecodeCatalog(index);
            int count = ProtectedIo.ReadInt(encrypted);
            var remaining = catalog.StoredEntries().ToDictionary(entry => entry.ObjectId);
            if (count != remaining.Count) throw new InvalidDataException("备份对象数与索引不符。");
            Directory.CreateDirectory(Path.Combine(store.Root, "objects"));
            for (int i = 0; i < count; i++)
            {
                token.ThrowIfCancellationRequested();
                if (encrypted.ReadByte() != 2) throw new InvalidDataException("备份对象记录无效。");
                var id = new Guid(ProtectedIo.ReadBytes(encrypted, 16));
                long length = ProtectedIo.ReadLong(encrypted);
                if (!remaining.Remove(id, out var entry) || length != ExpectedLength(entry.Bytes))
                    throw new InvalidDataException("备份包含重复、未知或长度不匹配的内容对象。");
                string path = store.ObjectPath(id);
                using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    ProtectedIo.CopyExactly(encrypted, file, length, token);
                    file.Flush(flushToDisk: true);
                }
                using (var file = VaultStore.OpenObjectFile(path)) store.ValidateObject(entry, file, token);
                progress?.Report(new(i + 1, count, "正在认证并恢复工作区"));
            }
            ProtectedIo.RequireEnd(encrypted);
            token.ThrowIfCancellationRequested();
            VaultStore.WriteNew(Path.Combine(store.Root, "workspace.header"), store.Header.Bytes);
            VaultStore.WriteNew(Path.Combine(store.Root, "catalog.enc"), index);
            return catalog;
        }
        finally { CryptographicOperations.ZeroMemory(backupKey); }
    }

    private static long ExpectedLength(long plain)
    {
        try
        {
            return checked(ProtectedIo.StreamHeader + plain + (plain / ProtectedIo.Chunk + 1) * (4 + ProtectedIo.Overhead));
        }
        catch (OverflowException ex) { throw new InvalidDataException("备份对象长度超出范围。", ex); }
    }

    private static byte[] BuildHeader(WorkspaceHeader header)
    {
        using var buffer = new MemoryStream();
        buffer.Write(Magic);
        ProtectedIo.WriteInt(buffer, BackupVersion);
        ProtectedIo.WriteInt(buffer, WorkspaceHeader.Length);
        buffer.Write(header.Bytes);
        return buffer.ToArray();
    }
}
