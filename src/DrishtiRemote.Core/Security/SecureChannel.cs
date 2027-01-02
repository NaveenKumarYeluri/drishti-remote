using System.Buffers.Binary;
using System.Security.Cryptography;

namespace DrishtiRemote.Core.Security;

/// <summary>
/// Authenticated encryption for one session direction pair. Uses AES-256-GCM with an
/// implicit nonce (4 zero bytes + 8-byte big-endian counter). Transport is ordered, so
/// both peers must observe frames in exactly the same order; replay/out-of-order frames fail.
/// </summary>
public sealed class SecureChannel : IDisposable
{
    public const int KeySize = 32;
    public const int NonceSize = 12;
    public const int TagSize = 16;

    private readonly AesGcm _encryptor;
    private readonly AesGcm _decryptor;
    private readonly object _sealLock = new();
    private readonly object _openLock = new();
    private ulong _sendCounter;
    private ulong _receiveCounter;
    private bool _disposed;

    public SecureChannel(byte[] sendKey, byte[] receiveKey)
    {
        if (sendKey is null || sendKey.Length != KeySize)
        {
            throw new ArgumentException($"Send key must be {KeySize} bytes.", nameof(sendKey));
        }

        if (receiveKey is null || receiveKey.Length != KeySize)
        {
            throw new ArgumentException($"Receive key must be {KeySize} bytes.", nameof(receiveKey));
        }

        _encryptor = new AesGcm(sendKey, TagSize);
        _decryptor = new AesGcm(receiveKey, TagSize);
    }

    /// <summary>Creates matched channel instances for both ends from the SRP-derived directional keys.</summary>
    public static (SecureChannel Controller, SecureChannel Host) CreatePair(byte[] controllerToHostKey, byte[] hostToControllerKey)
    {
        return (
            new SecureChannel(controllerToHostKey, hostToControllerKey),
            new SecureChannel(hostToControllerKey, controllerToHostKey));
    }

    public long SendCounter => (long)Interlocked.Read(ref _sendCounter);

    public long ReceiveCounter => (long)Interlocked.Read(ref _receiveCounter);

    public int SealedLength(int plaintextLength) => checked(plaintextLength + TagSize);

    public byte[] Seal(ReadOnlySpan<byte> plaintext)
    {
        lock (_sealLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_sendCounter == ulong.MaxValue)
            {
                throw new InvalidOperationException("Secure channel nonce space exhausted.");
            }

            var counter = _sendCounter;
            Span<byte> nonce = stackalloc byte[NonceSize];
            BuildNonce(counter, nonce);

            var output = new byte[plaintext.Length + TagSize];
            _encryptor.Encrypt(
                nonce,
                plaintext,
                output.AsSpan(0, plaintext.Length),
                output.AsSpan(plaintext.Length, TagSize),
                associatedData: ReadOnlySpan<byte>.Empty);
            _sendCounter = counter + 1;
            return output;
        }
    }

    public byte[] Open(ReadOnlySpan<byte> sealedData)
    {
        if (sealedData.Length < TagSize)
        {
            throw new CryptographicException("Encrypted frame is too short.");
        }

        lock (_openLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_receiveCounter == ulong.MaxValue)
            {
                throw new InvalidOperationException("Secure channel nonce space exhausted.");
            }

            var counter = _receiveCounter;
            Span<byte> nonce = stackalloc byte[NonceSize];
            BuildNonce(counter, nonce);

            var cipherLength = sealedData.Length - TagSize;
            var plaintext = new byte[cipherLength];
            try
            {
                _decryptor.Decrypt(
                    nonce,
                    sealedData[..cipherLength],
                    sealedData[cipherLength..],
                    plaintext,
                    associatedData: ReadOnlySpan<byte>.Empty);
            }
            catch (CryptographicException ex)
            {
                throw new CryptographicException("Encrypted frame failed authentication or was replayed/out of order.", ex);
            }

            _receiveCounter = counter + 1;
            return plaintext;
        }
    }

    private static void BuildNonce(ulong counter, Span<byte> nonce)
    {
        nonce.Clear();
        BinaryPrimitives.WriteUInt64BigEndian(nonce[4..], counter);
    }

    public void Dispose()
    {
        lock (_sealLock)
        {
            lock (_openLock)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                _encryptor.Dispose();
                _decryptor.Dispose();
            }
        }
    }
}
