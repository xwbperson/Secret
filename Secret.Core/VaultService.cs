using System.Security.Cryptography;

namespace Secret.Core;

public sealed class VaultService(IVaultCrypto crypto, IVaultPlatform platform)
{
    public VaultSession Create(string directory, ReadOnlySpan<byte> password, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        string root = platform.CanonicalWorkspacePath(directory);
        using var stage = platform.StageDirectory(root);
        var (header, key) = WorkspaceHeader.Create(crypto, password);
        IDisposable? lease = null;
        try
        {
            lease = platform.AcquireWorkspace(header.Id);
            Guid rootId = Guid.NewGuid();
            var index = new Catalog(1, 0, rootId, [new(rootId, null, "工作区", 0)], []);
            new VaultStore(stage.Path, header, key, crypto, platform).Initialize(index);
            token.ThrowIfCancellationRequested();
            stage.Publish();
            return new(root, header, key, index, crypto, platform, lease);
        }
        catch
        {
            lease?.Dispose();
            CryptographicOperations.ZeroMemory(key);
            throw;
        }
    }

    public VaultSession Open(string directory, ReadOnlySpan<byte> password, CancellationToken token = default)
    {
        string root = platform.CanonicalWorkspacePath(directory);
        WorkspaceHeader header = VaultStore.ReadHeader(root);
        var lease = platform.AcquireWorkspace(header.Id);
        byte[]? key = null;
        try
        {
            var current = VaultStore.ReadHeader(root);
            if (!header.Bytes.SequenceEqual(current.Bytes)) throw new IOException("工作区在打开前发生变化。");
            token.ThrowIfCancellationRequested();
            key = header.Unlock(crypto, password);
            token.ThrowIfCancellationRequested();
            var store = new VaultStore(root, header, key, crypto, platform);
            Catalog index = store.ReadCatalog();
            store.VerifyObjectPaths(index);
            store.CollectOrphans(index);
            return new(root, header, key, index, crypto, platform, lease);
        }
        catch
        {
            lease.Dispose();
            if (key is not null) CryptographicOperations.ZeroMemory(key);
            throw;
        }
    }

    public PreparedRestore PrepareRestore(string backup, string directory, ReadOnlySpan<byte> password,
        CancellationToken token = default, IProgress<TransferProgress>? progress = null)
    {
        string root = platform.CanonicalWorkspacePath(directory);
        using var file = new FileStream(backup, FileMode.Open, FileAccess.Read, FileShare.Read);
        token.ThrowIfCancellationRequested();
        var (header, publicHeader) = BackupArchive.ReadHeader(file);
        byte[] key = header.Unlock(crypto, password);
        IStagedDirectory? stage = null;
        try
        {
            token.ThrowIfCancellationRequested();
            stage = platform.StageDirectory(root);
            var store = new VaultStore(stage.Path, header, key, crypto, platform);
            Catalog index = BackupArchive.Restore(file, publicHeader, store, crypto, key, token, progress);
            return new PreparedRestore(root, stage, header, key, index, crypto, platform);
        }
        catch
        {
            stage?.Dispose();
            CryptographicOperations.ZeroMemory(key);
            throw;
        }
    }
}

public sealed class PreparedRestore : IDisposable
{
    private readonly string root;
    private readonly WorkspaceHeader header;
    private readonly Catalog catalog;
    private readonly IVaultCrypto crypto;
    private readonly IVaultPlatform platform;
    private IStagedDirectory? stage;
    private byte[]? key;

    internal PreparedRestore(string root, IStagedDirectory stage, WorkspaceHeader header, byte[] key,
        Catalog catalog, IVaultCrypto crypto, IVaultPlatform platform)
    {
        this.root = root;
        this.stage = stage;
        this.header = header;
        this.key = key;
        this.catalog = catalog;
        this.crypto = crypto;
        this.platform = platform;
    }

    public VaultSession Publish(CancellationToken token = default)
    {
        if (stage is null || key is null) throw new ObjectDisposedException(nameof(PreparedRestore));
        token.ThrowIfCancellationRequested();
        var lease = platform.AcquireWorkspace(header.Id);
        try
        {
            token.ThrowIfCancellationRequested();
            stage.Publish();
            var session = new VaultSession(root, header, key, catalog, crypto, platform, lease);
            key = null;
            stage.Dispose();
            stage = null;
            return session;
        }
        catch { lease.Dispose(); throw; }
    }

    public void Dispose()
    {
        if (key is not null) CryptographicOperations.ZeroMemory(key);
        stage?.Dispose();
        key = null;
        stage = null;
    }
}
