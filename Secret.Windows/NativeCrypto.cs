using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Secret.Core;

[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.UseDllDirectoryForDependencies | DllImportSearchPath.System32)]

namespace Secret.Windows;

public sealed unsafe class NativeCrypto : IVaultCrypto
{
    public NativeCrypto()
    {
        if (SodiumInit() < 0 || StateBytes() is 0 or > 4096)
            throw new CryptographicException("无法初始化本机加密库。");
    }

    public void DerivePassword(ReadOnlySpan<byte> password, ReadOnlySpan<byte> salt, Span<byte> key)
    {
        if (salt.Length != 16 || key.Length != 32) throw new CryptographicException("密钥派生的参数无效。");
        fixed (byte* p = password)
        fixed (byte* s = salt)
        fixed (byte* k = key)
        {
            if (Argon2(3, 65536, 4, p, (nuint)password.Length, s, (nuint)salt.Length, k, (nuint)key.Length) != 0)
                throw new CryptographicException("Argon2id 密钥派生失败。");
        }
    }

    public byte[] Seal(ReadOnlySpan<byte> key, ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> message, ReadOnlySpan<byte> associated)
    {
        Validate(key, nonce);
        byte[] result = new byte[checked(message.Length + 16)];
        fixed (byte* c = result)
        fixed (byte* m = message)
        fixed (byte* a = associated)
        fixed (byte* n = nonce)
        fixed (byte* k = key)
        {
            if (Encrypt(c, out ulong count, m, (ulong)message.Length, a, (ulong)associated.Length, null, n, k) != 0 ||
                count != (ulong)result.Length)
                throw new CryptographicException("内容加密失败。");
        }
        return result;
    }

    public byte[] Open(ReadOnlySpan<byte> key, ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> ciphertext, ReadOnlySpan<byte> associated)
    {
        Validate(key, nonce);
        if (ciphertext.Length < 16) throw new CryptographicException("密文长度无效。");
        byte[] result = new byte[ciphertext.Length - 16];
        fixed (byte* m = result)
        fixed (byte* c = ciphertext)
        fixed (byte* a = associated)
        fixed (byte* n = nonce)
        fixed (byte* k = key)
        {
            if (Decrypt(m, out ulong count, null, c, (ulong)ciphertext.Length, a, (ulong)associated.Length, n, k) != 0 ||
                count != (ulong)result.Length)
            {
                CryptographicOperations.ZeroMemory(result);
                throw new CryptographicException("密文认证失败。");
            }
        }
        return result;
    }

    private static void Validate(ReadOnlySpan<byte> key, ReadOnlySpan<byte> nonce)
    {
        if (key.Length != 32 || nonce.Length != 24) throw new CryptographicException("密钥或 nonce 无效。");
    }

    public IEncryptStream StartEncryption(ReadOnlySpan<byte> key) => new Encryptor(key);
    public IDecryptStream StartDecryption(ReadOnlySpan<byte> key, ReadOnlySpan<byte> header) => new Decryptor(key, header);

    private abstract class Cipher : IDisposable
    {
        protected readonly byte[] State = new byte[checked((int)StateBytes())];
        public void Dispose() => CryptographicOperations.ZeroMemory(State);
    }

    private sealed class Encryptor : Cipher, IEncryptStream
    {
        private readonly byte[] header = new byte[24];
        public ReadOnlyMemory<byte> Header => header;

        internal Encryptor(ReadOnlySpan<byte> key)
        {
            Validate(key, header);
            fixed (byte* s = State)
            fixed (byte* h = header)
            fixed (byte* k = key)
            {
                if (InitPush(s, h, k) != 0)
                {
                    Dispose();
                    throw new CryptographicException("无法创建加密流。");
                }
            }
        }

        public int Encrypt(ReadOnlySpan<byte> message, Span<byte> ciphertext, ReadOnlySpan<byte> associated, bool final)
        {
            if (ciphertext.Length < message.Length + 17) throw new ArgumentException("加密缓冲区过小。");
            fixed (byte* s = State)
            fixed (byte* m = message)
            fixed (byte* c = ciphertext)
            fixed (byte* a = associated)
            {
                if (Push(s, c, out ulong count, m, (ulong)message.Length, a, (ulong)associated.Length,
                    final ? (byte)3 : (byte)0) != 0) throw new CryptographicException("加密分块写入失败。");
                return checked((int)count);
            }
        }
    }

    private sealed class Decryptor : Cipher, IDecryptStream
    {
        internal Decryptor(ReadOnlySpan<byte> key, ReadOnlySpan<byte> header)
        {
            Validate(key, header);
            fixed (byte* s = State)
            fixed (byte* h = header)
            fixed (byte* k = key)
            {
                if (InitPull(s, h, k) != 0)
                {
                    Dispose();
                    throw new CryptographicException("无法读取加密流头。");
                }
            }
        }

        public int Decrypt(ReadOnlySpan<byte> ciphertext, Span<byte> message, ReadOnlySpan<byte> associated, out bool final)
        {
            if (ciphertext.Length < 17 || message.Length < ciphertext.Length - 17)
                throw new CryptographicException("密文分块长度无效。");
            fixed (byte* s = State)
            fixed (byte* m = message)
            fixed (byte* c = ciphertext)
            fixed (byte* a = associated)
            {
                if (Pull(s, m, out ulong count, out byte tag, c, (ulong)ciphertext.Length, a,
                    (ulong)associated.Length) != 0 || tag is not (0 or 3) || count > (ulong)message.Length)
                    throw new CryptographicException("密文分块认证失败。");
                final = tag == 3;
                return checked((int)count);
            }
        }
    }

    private const string Sodium = "libsodium.dll";
    [DllImport(Sodium, EntryPoint = "sodium_init", CallingConvention = CallingConvention.Cdecl)]
    private static extern int SodiumInit();
    [DllImport("argon2.dll", EntryPoint = "argon2id_hash_raw", CallingConvention = CallingConvention.Cdecl)]
    private static extern int Argon2(uint time, uint memory, uint parallelism, byte* password, nuint passwordLength,
        byte* salt, nuint saltLength, byte* hash, nuint hashLength);
    [DllImport(Sodium, EntryPoint = "crypto_aead_xchacha20poly1305_ietf_encrypt", CallingConvention = CallingConvention.Cdecl)]
    private static extern int Encrypt(byte* output, out ulong outputLength, byte* message, ulong length, byte* associated,
        ulong associatedLength, byte* secretNonce, byte* nonce, byte* key);
    [DllImport(Sodium, EntryPoint = "crypto_aead_xchacha20poly1305_ietf_decrypt", CallingConvention = CallingConvention.Cdecl)]
    private static extern int Decrypt(byte* output, out ulong outputLength, byte* secretNonce, byte* ciphertext,
        ulong length, byte* associated, ulong associatedLength, byte* nonce, byte* key);
    [DllImport(Sodium, EntryPoint = "crypto_secretstream_xchacha20poly1305_statebytes", CallingConvention = CallingConvention.Cdecl)]
    private static extern nuint StateBytes();
    [DllImport(Sodium, EntryPoint = "crypto_secretstream_xchacha20poly1305_init_push", CallingConvention = CallingConvention.Cdecl)]
    private static extern int InitPush(byte* state, byte* header, byte* key);
    [DllImport(Sodium, EntryPoint = "crypto_secretstream_xchacha20poly1305_init_pull", CallingConvention = CallingConvention.Cdecl)]
    private static extern int InitPull(byte* state, byte* header, byte* key);
    [DllImport(Sodium, EntryPoint = "crypto_secretstream_xchacha20poly1305_push", CallingConvention = CallingConvention.Cdecl)]
    private static extern int Push(byte* state, byte* ciphertext, out ulong count, byte* message, ulong length,
        byte* associated, ulong associatedLength, byte tag);
    [DllImport(Sodium, EntryPoint = "crypto_secretstream_xchacha20poly1305_pull", CallingConvention = CallingConvention.Cdecl)]
    private static extern int Pull(byte* state, byte* message, out ulong count, out byte tag, byte* ciphertext, ulong length,
        byte* associated, ulong associatedLength);
}
