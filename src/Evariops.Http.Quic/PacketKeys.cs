using System.Buffers.Binary;
using System.Security.Cryptography;
using Evariops.Http.Tls;

namespace Evariops.Http.Quic;

/// <summary>What hides the numbers of the packets of one way of a connection, and a few bits of their first byte (RFC 9001, 5.4): AES of what the packet holds.</summary>
internal sealed class HeaderKey : IDisposable
{
    private const int Block = 16;

    /// <summary>The bytes that a packet has at least from its number on.</summary>
    public const int LeastLength = PacketNumber.MostBytes + Block;

    private readonly Aes _aes = Aes.Create();
    private readonly ICryptoTransform _transform;
    private readonly byte[] _sample = new byte[Block], _mask = new byte[Block]; // the one form of AES in .NET that makes nothing anew takes arrays

    public HeaderKey(HashAlgorithmName hash, int keyLength, ReadOnlySpan<byte> secret)
    {
        var key = new byte[keyLength];
        KeySchedule.ExpandLabel(hash, secret, "quic hp"u8, default, key);
        _aes.Mode = CipherMode.ECB; // of one block, which is no message
        _aes.Padding = PaddingMode.None;
        _transform = _aes.CreateEncryptor(key, null);
        CryptographicOperations.ZeroMemory(key);
    }

    /// <summary>Hides what is shown, and shows what is hidden, but for which bytes are the number: those are told by the first byte once that is shown.</summary>
    private ReadOnlySpan<byte> Mask(ReadOnlySpan<byte> packet, int numberAt)
    {
        packet.Slice(numberAt + PacketNumber.MostBytes, Block).CopyTo(_sample);
        _transform.TransformBlock(_sample, 0, Block, _mask, 0);
        return _mask;
    }

    private static byte Hidden(byte first) => (first & PacketHeader.LongForm) != 0 ? (byte)0x0F : (byte)0x1F;

    public void Hide(Span<byte> packet, int numberAt, int numberLength)
    {
        ReadOnlySpan<byte> mask = Mask(packet, numberAt);
        packet[0] ^= (byte)(mask[0] & Hidden(packet[0]));
        for (int i = 0; i < numberLength; i++)
            packet[numberAt + i] ^= mask[1 + i];
    }

    /// <summary>Gives the bytes of the number, or 0: the packet is too short to be one.</summary>
    public int Show(Span<byte> packet, int numberAt)
    {
        if (packet.Length < numberAt + LeastLength)
            return 0;
        ReadOnlySpan<byte> mask = Mask(packet, numberAt);
        packet[0] ^= (byte)(mask[0] & Hidden(packet[0]));
        int numberLength = (packet[0] & 3) + 1;
        for (int i = 0; i < numberLength; i++)
            packet[numberAt + i] ^= mask[1 + i];
        return numberLength;
    }

    public void Dispose()
    {
        _transform.Dispose();
        _aes.Dispose();
    }
}

/// <summary>What protects the payload of the packets of one way, by AES-GCM (RFC 9001, 5.3). They are opened and sealed where they lie.</summary>
internal sealed class PayloadKey : IDisposable
{
    public const int Tag = 16;

    /// <summary>The packets that a key may seal, and those that a connection may fail to open (RFC 9001, 6.6).</summary>
    public const long MostSealed = 1L << 23, MostFailed = 1L << 52;

    private const int Nonce = 12;

    private readonly AesGcm _cipher;
    private readonly byte[] _iv = new byte[Nonce];

    public PayloadKey(HashAlgorithmName hash, int keyLength, ReadOnlySpan<byte> secret)
    {
        Span<byte> key = stackalloc byte[keyLength];
        KeySchedule.ExpandLabel(hash, secret, "quic key"u8, default, key);
        KeySchedule.ExpandLabel(hash, secret, "quic iv"u8, default, _iv);
        _cipher = new AesGcm(key, Tag);
        CryptographicOperations.ZeroMemory(key);
    }

    private void WriteNonce(Span<byte> into, long number)
    {
        _iv.CopyTo(into);
        Span<byte> last = into[(Nonce - sizeof(long))..];
        BinaryPrimitives.WriteInt64BigEndian(last, BinaryPrimitives.ReadInt64BigEndian(last) ^ number);
    }

    /// <param name="packet">The packet, whose last bytes are left for the tag.</param>
    /// <param name="payloadAt">Where its payload is: what is before is shown to all, and not to be changed.</param>
    /// <param name="number">Its number, that no other has under this key.</param>
    public void Seal(Span<byte> packet, int payloadAt, long number)
    {
        Span<byte> nonce = stackalloc byte[Nonce], text = packet[payloadAt..^Tag];
        WriteNonce(nonce, number);
        _cipher.Encrypt(nonce, text, text, packet[^Tag..], packet[..payloadAt]);
    }

    /// <summary>False when the packet was not made by this key and with this number, or was changed since.</summary>
    public bool TryOpen(Span<byte> packet, int payloadAt, long number)
    {
        if (packet.Length < payloadAt + Tag)
            return false;
        Span<byte> nonce = stackalloc byte[Nonce], text = packet[payloadAt..^Tag];
        WriteNonce(nonce, number);
        try
        {
            _cipher.Decrypt(nonce, text, packet[^Tag..], text, packet[..payloadAt]);
            return true;
        }
        catch (AuthenticationTagMismatchException)
        {
            return false;
        }
    }

    public void Dispose() => _cipher.Dispose();
}

/// <summary>
/// The keys of the packets of a handshake, both ways: of the Initial, that everybody can have, or of the Handshake, that TLS gives. There is one pair for each, that is
/// used until the next is there.
/// </summary>
internal sealed class PacketKeys : IDisposable
{
    private readonly HeaderKey _theirHeader, _ourHeader;
    private readonly PayloadKey _theirs, _ours;

    private PacketKeys(HashAlgorithmName hash, int keyLength, ReadOnlySpan<byte> theirs, ReadOnlySpan<byte> ours)
    {
        (_theirHeader, _ourHeader) = (new HeaderKey(hash, keyLength, theirs), new HeaderKey(hash, keyLength, ours));
        (_theirs, _ours) = (new PayloadKey(hash, keyLength, theirs), new PayloadKey(hash, keyLength, ours));
    }

    /// <summary>
    /// Those of the Initial (RFC 9001, 5.2), from the name that the client first gave the server. They hide nothing: they show that who answers has seen what the client sent.
    /// AES-128 is what the RFC has for them, whatever TLS agrees on later.
    /// </summary>
    /// <param name="destination">The name.</param>
    /// <param name="isServer">Which end this is.</param>
    public static PacketKeys OfInitial(ReadOnlySpan<byte> destination, bool isServer = true)
    {
        ReadOnlySpan<byte> salt = [0x38, 0x76, 0x2C, 0xF7, 0xF5, 0x59, 0x34, 0xB3, 0x4D, 0x17, 0x9A, 0xE6, 0xA4, 0xC8, 0x0C, 0xAD, 0xCC, 0xBB, 0x7F, 0x0A];
        const int KeyLength = 16;
        HashAlgorithmName hash = HashAlgorithmName.SHA256;
        Span<byte> initial = stackalloc byte[SHA256.HashSizeInBytes], client = stackalloc byte[initial.Length], server = stackalloc byte[initial.Length];
        HKDF.Extract(hash, destination, salt, initial);
        KeySchedule.ExpandLabel(hash, initial, "client in"u8, default, client);
        KeySchedule.ExpandLabel(hash, initial, "server in"u8, default, server);
        return isServer ? new PacketKeys(hash, KeyLength, client, server) : new PacketKeys(hash, KeyLength, server, client);
    }

    /// <summary>Those of the Handshake, from the secrets of TLS.</summary>
    public static PacketKeys OfHandshake(ReadOnlySpan<byte> theirs, ReadOnlySpan<byte> ours) => new(TlsProfile.Hash, TlsProfile.KeyLength, theirs, ours);

    /// <summary>Makes a packet of what lies there, whose header was written and whose last <see cref="PayloadKey.Tag"/> bytes are left.</summary>
    /// <param name="packet">The packet. Its number and its payload have <see cref="PacketNumber.MostBytes"/> bytes at least, padding included.</param>
    /// <param name="numberAt">Where its number goes.</param>
    /// <param name="numberLength">The bytes of its number, as the header has it.</param>
    /// <param name="number">Its number.</param>
    public void Seal(Span<byte> packet, int numberAt, int numberLength, long number)
    {
        PacketHeader.WriteLength(packet, numberAt);
        PacketNumber.Write(packet.Slice(numberAt, numberLength), number);
        _ours.Seal(packet, numberAt + numberLength, number);
        _ourHeader.Hide(packet, numberAt, numberLength);
    }

    /// <summary>Opens a packet where it lies. False when the client did not make it: it is dropped then, and nobody is told.</summary>
    /// <param name="packet">The packet, and nothing of the next.</param>
    /// <param name="numberAt">Where its number is.</param>
    /// <param name="largest">The largest number that has come of these keys, or <see cref="PacketNumber.None"/>.</param>
    /// <param name="number">Its number.</param>
    /// <param name="payload">What it holds.</param>
    /// <exception cref="QuicException">The client made it, and not as it has to.</exception>
    public bool TryOpen(Span<byte> packet, int numberAt, long largest, out long number, out ReadOnlySpan<byte> payload)
    {
        const byte Reserved = 0x0C;
        number = PacketNumber.None;
        payload = default;
        int numberLength = _theirHeader.Show(packet, numberAt);
        if (numberLength == 0)
            return false;
        number = PacketNumber.Restore(packet.Slice(numberAt, numberLength), largest);
        int payloadAt = numberAt + numberLength;
        if (!_theirs.TryOpen(packet, payloadAt, number))
            return false;
        ThrowIfAny(packet[0], Reserved);
        payload = packet[payloadAt..^PayloadKey.Tag];
        return true;
    }

    /// <summary>Only asked of a packet that was opened: before, it would tell who made it up what is hidden (RFC 9001, 9.5).</summary>
    internal static void ThrowIfAny(byte first, byte reserved)
    {
        if ((first & reserved) != 0)
            throw new QuicException(QuicError.ProtocolViolation, "A packet has bits that nobody has given a meaning to.");
    }

    public void Dispose()
    {
        _theirHeader.Dispose();
        _ourHeader.Dispose();
        _theirs.Dispose();
        _ours.Dispose();
    }
}
