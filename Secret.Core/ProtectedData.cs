using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Secret.Core;

internal sealed record WorkspaceHeader(Guid Id, byte[] Bytes)
{
    private const int PrefixLength = 80;
    internal const int Length = PrefixLength + 48;
    private static ReadOnlySpan<byte> Magic => "SECRETW1"u8;

    internal static (WorkspaceHeader Header, byte[] Key) Create(IVaultCrypto crypto, ReadOnlySpan<byte> password)
    {
        if (password.IsEmpty) throw new ArgumentException("请输入主密码。");
        Guid id = Guid.NewGuid();
        byte[] key = RandomNumberGenerator.GetBytes(32);
        byte[] bytes = new byte[Length];
        Magic.CopyTo(bytes);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(8), 1);
        id.TryWriteBytes(bytes.AsSpan(12));
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(28), 65536);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(32), 3);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(36), 4);
        RandomNumberGenerator.Fill(bytes.AsSpan(40, 16));
        RandomNumberGenerator.Fill(bytes.AsSpan(56, 24));
        Span<byte> wrapping = stackalloc byte[32];
        try
        {
            crypto.DerivePassword(password, bytes.AsSpan(40, 16), wrapping);
            crypto.Seal(wrapping, bytes.AsSpan(56, 24), key, bytes.AsSpan(0, PrefixLength)).CopyTo(bytes, PrefixLength);
            return (new(id, bytes), key);
        }
        catch { CryptographicOperations.ZeroMemory(key); throw; }
        finally { CryptographicOperations.ZeroMemory(wrapping); }
    }

    internal static WorkspaceHeader Parse(byte[] bytes)
    {
        if (bytes.Length != Length || !bytes.AsSpan(0, 8).SequenceEqual(Magic) ||
            BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(8)) != 1 ||
            BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(28)) != 65536 ||
            BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(32)) != 3 ||
            BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(36)) != 4)
            throw new InvalidDataException("工作区格式、版本或密码参数不受支持。");
        var id = new Guid(bytes.AsSpan(12, 16));
        if (id == Guid.Empty) throw new InvalidDataException("工作区标识无效。");
        return new(id, bytes);
    }

    internal byte[] Unlock(IVaultCrypto crypto, ReadOnlySpan<byte> password)
    {
        Span<byte> wrapping = stackalloc byte[32];
        try
        {
            crypto.DerivePassword(password, Bytes.AsSpan(40, 16), wrapping);
            return crypto.Open(wrapping, Bytes.AsSpan(56, 24), Bytes.AsSpan(PrefixLength), Bytes.AsSpan(0, PrefixLength));
        }
        catch (CryptographicException ex)
        {
            throw new UnauthorizedAccessException("主密码不正确，或工作区密钥头损坏。", ex);
        }
        finally { CryptographicOperations.ZeroMemory(wrapping); }
    }

    internal byte[] Subkey(ReadOnlySpan<byte> key, string purpose, Guid? id = null)
    {
        string context = $"Secret/workspace/v1/{Id:N}/{purpose}";
        if (id is Guid objectId) context += $"/{objectId:N}";
        byte[] result = new byte[32];
        HKDF.DeriveKey(HashAlgorithmName.SHA256, key, result, Bytes.AsSpan(40, 16), Encoding.UTF8.GetBytes(context));
        return result;
    }
}

internal static class ProtectedIo
{
    internal const int Chunk = 1024 * 1024;
    internal const int Overhead = 17;
    internal const int StreamHeader = 24;

    internal static int FrameCapacity(long plainLength)
    {
        if (plainLength < 0) throw new InvalidDataException("对象长度无效。");
        return (int)Math.Min(plainLength, Chunk);
    }

    internal static byte[] ReadLimited(Stream source, int max)
    {
        long remaining = source.Length - source.Position;
        if (remaining < 0 || remaining > max) throw new InvalidDataException("数据长度超出格式限制。");
        var buffer = new byte[(int)remaining];
        source.ReadExactly(buffer);
        return buffer;
    }

    internal static byte[] ReadBytes(Stream source, int count)
    {
        byte[] bytes = new byte[count];
        source.ReadExactly(bytes);
        return bytes;
    }

    internal static int ReadInt(Stream source)
    {
        Span<byte> buffer = stackalloc byte[4];
        source.ReadExactly(buffer);
        return BinaryPrimitives.ReadInt32LittleEndian(buffer);
    }

    internal static long ReadLong(Stream source)
    {
        Span<byte> buffer = stackalloc byte[8];
        source.ReadExactly(buffer);
        return BinaryPrimitives.ReadInt64LittleEndian(buffer);
    }

    internal static void WriteInt(Stream destination, int value)
    {
        Span<byte> buffer = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(buffer, value);
        destination.Write(buffer);
    }

    internal static void WriteLong(Stream destination, long value)
    {
        Span<byte> buffer = stackalloc byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(buffer, value);
        destination.Write(buffer);
    }

    internal static void CopyExactly(Stream source, Stream destination, long length, CancellationToken token,
        Action<int>? advance = null)
    {
        if (length < 0) throw new InvalidDataException("对象长度无效。");
        if (length == 0) return;
        byte[] buffer = ArrayPool<byte>.Shared.Rent((int)Math.Min(128 * 1024, length));
        try
        {
            while (length > 0)
            {
                token.ThrowIfCancellationRequested();
                int count = (int)Math.Min(length, buffer.Length);
                source.ReadExactly(buffer.AsSpan(0, count));
                destination.Write(buffer.AsSpan(0, count));
                length -= count;
                advance?.Invoke(count);
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
    }

    internal static void RequireEnd(Stream source)
    {
        if (source.ReadByte() != -1) throw new InvalidDataException("认证数据结束后存在多余内容。");
    }
}

internal sealed class ProtectedWriter : Stream
{
    private readonly Stream destination;
    private readonly IEncryptStream cipher;
    private readonly byte[] associated;
    private readonly byte[] plain;
    private readonly byte[] sealedBytes;
    private int used;
    private bool complete;

    internal ProtectedWriter(Stream destination, IVaultCrypto crypto, ReadOnlySpan<byte> key, byte[] associated,
        long plainLength = ProtectedIo.Chunk)
    {
        this.destination = destination;
        this.associated = associated;
        int capacity = ProtectedIo.FrameCapacity(plainLength);
        plain = new byte[capacity];
        sealedBytes = new byte[capacity + ProtectedIo.Overhead];
        cipher = crypto.StartEncryption(key);
        try { destination.Write(cipher.Header.Span); }
        catch { cipher.Dispose(); throw; }
    }

    private void Emit(bool final)
    {
        int count = cipher.Encrypt(plain.AsSpan(0, used), sealedBytes, associated, final);
        ProtectedIo.WriteInt(destination, count);
        destination.Write(sealedBytes.AsSpan(0, count));
        used = 0;
    }

    internal void Complete()
    {
        if (complete) throw new InvalidOperationException("加密流已经结束。");
        Emit(true);
        complete = true;
    }

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        if (complete) throw new InvalidOperationException("加密流已经结束。");
        if (plain.Length < ProtectedIo.Chunk && buffer.Length > plain.Length - used)
            throw new InvalidDataException("输入超过了声明的对象长度。");
        while (!buffer.IsEmpty)
        {
            int count = Math.Min(plain.Length - used, buffer.Length);
            buffer[..count].CopyTo(plain.AsSpan(used));
            used += count;
            buffer = buffer[count..];
            // A short block is always the final block, even when it fills its smaller buffer.
            if (used == ProtectedIo.Chunk) Emit(false);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            cipher.Dispose();
            CryptographicOperations.ZeroMemory(plain);
        }
        base.Dispose(disposing);
    }

    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));
    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() => destination.Flush();
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}

internal sealed class ProtectedReader : Stream
{
    private readonly Stream source;
    private readonly IDecryptStream cipher;
    private readonly byte[] associated;
    private readonly byte[] plain;
    private readonly byte[] sealedBytes;
    private int used;
    private int position;
    private bool final;
    private readonly CancellationToken token;

    internal ProtectedReader(Stream source, IVaultCrypto crypto, ReadOnlySpan<byte> key, byte[] associated,
        CancellationToken token, long plainLength = ProtectedIo.Chunk)
    {
        this.source = source;
        this.associated = associated;
        this.token = token;
        int capacity = ProtectedIo.FrameCapacity(plainLength);
        plain = new byte[capacity];
        sealedBytes = new byte[capacity + ProtectedIo.Overhead];
        cipher = crypto.StartDecryption(key, ProtectedIo.ReadBytes(source, ProtectedIo.StreamHeader));
    }

    private void ReadFrame()
    {
        token.ThrowIfCancellationRequested();
        int count = ProtectedIo.ReadInt(source);
        if (count < ProtectedIo.Overhead || count > sealedBytes.Length)
            throw new InvalidDataException("密文分块长度无效。");
        source.ReadExactly(sealedBytes.AsSpan(0, count));
        used = cipher.Decrypt(sealedBytes.AsSpan(0, count), plain, associated, out final);
        position = 0;
        if (!final && used != ProtectedIo.Chunk)
            throw new InvalidDataException("密文分块顺序无效。");
        if (final) ProtectedIo.RequireEnd(source);
    }

    public override int Read(Span<byte> buffer)
    {
        if (buffer.IsEmpty) return 0;
        if (position == used && !final) ReadFrame();
        int count = Math.Min(used - position, buffer.Length);
        plain.AsSpan(position, count).CopyTo(buffer);
        position += count;
        return count;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            cipher.Dispose();
            CryptographicOperations.ZeroMemory(plain);
        }
        base.Dispose(disposing);
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}
