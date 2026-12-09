namespace Secret.Core;

public interface IVaultCrypto
{
    void DerivePassword(ReadOnlySpan<byte> password, ReadOnlySpan<byte> salt, Span<byte> key);
    byte[] Seal(ReadOnlySpan<byte> key, ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> message, ReadOnlySpan<byte> associated);
    byte[] Open(ReadOnlySpan<byte> key, ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> ciphertext, ReadOnlySpan<byte> associated);
    IEncryptStream StartEncryption(ReadOnlySpan<byte> key);
    IDecryptStream StartDecryption(ReadOnlySpan<byte> key, ReadOnlySpan<byte> header);
}

public interface IEncryptStream : IDisposable
{
    ReadOnlyMemory<byte> Header { get; }
    int Encrypt(ReadOnlySpan<byte> message, Span<byte> ciphertext, ReadOnlySpan<byte> associated, bool final);
}

public interface IDecryptStream : IDisposable
{
    int Decrypt(ReadOnlySpan<byte> ciphertext, Span<byte> message, ReadOnlySpan<byte> associated, out bool final);
}

public readonly record struct FileStamp(ulong Volume, ulong Id, long Length, long LastWrite);

public sealed class PublishConflictException() : IOException("目标文件已存在或已发生变化，请重新选择保存位置。");

public sealed class VaultBusyException() : IOException("工作区正在被另一个 Secret 会话使用。");

public interface IVaultPlatform
{
    string CanonicalPath(string path);
    string CanonicalWorkspacePath(string path);
    IDisposable AcquireWorkspace(Guid workspace);
    FileStamp? InspectFile(string destination);
    IStagedFile StageFile(string destination, bool containsPlaintext);
    IStagedDirectory StageDirectory(string destination);
}

public interface IStagedFile : IDisposable
{
    Stream Content { get; }
    void Publish(FileStamp? expected);
}

public interface IStagedDirectory : IDisposable
{
    string Path { get; }
    void Publish();
}

public readonly record struct TransferProgress(long Completed, long Total, string Detail);
