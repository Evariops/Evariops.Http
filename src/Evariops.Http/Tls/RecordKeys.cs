using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Evariops.Http.Tls;

/// <summary>What a record is said to hold, by its first byte or, once it is protected, by its last one (RFC 9846, 5.1).</summary>
internal static class RecordType
{
    public const byte ChangeCipherSpec = 20, Alert = 21, Handshake = 22, Application = 23;
}

/// <summary>
/// One way of a connection over TCP, under one secret after the other: what makes a record of a text, and a text of a record (RFC 9846, 5.2). The records are
/// counted, and none can be left out, said again or changed.
/// </summary>
internal sealed class RecordKeys : IDisposable
{
    /// <summary>The bytes before what a record holds, and the most that this may be, in clear and protected.</summary>
    public const int Header = 5, MostText = 1 << 14, MostProtected = MostText + 1 + Tag;

    /// <summary>What a protected record has beside its text.</summary>
    public const int Overhead = Header + 1 + Tag;

    /// <summary>The records after which a key is worn: AES-GCM is sure up to 2^24.5 of them (RFC 9846, 5.5).</summary>
    public const long MostRecords = 1 << 24;

    private const int Tag = TlsCipher.Tag, Nonce = TlsCipher.Nonce;

    private readonly TlsCryptography _cryptography;
    private readonly byte[] _secret, _iv = new byte[Nonce];
    private TlsCipher _cipher;

    public RecordKeys(TlsCryptography cryptography, ReadOnlySpan<byte> secret)
    {
        _cryptography = cryptography;
        _secret = secret.ToArray();
        _cipher = MakeCipher();
    }

    /// <summary>The records made or opened with the key of now.</summary>
    public long Count { get; private set; }

    private TlsCipher MakeCipher()
    {
        Span<byte> key = stackalloc byte[TlsSuite.KeyLength];
        KeySchedule.ExpandLabel(_cryptography, TlsSuite.Hash, _secret, "key"u8, default, key);
        KeySchedule.ExpandLabel(_cryptography, TlsSuite.Hash, _secret, "iv"u8, default, _iv);
        TlsCipher cipher = _cryptography.NewCipher(key);
        CryptographicOperations.ZeroMemory(key);
        return cipher;
    }

    /// <summary>Goes on with the next key, which tells nothing of this one (RFC 9846, 7.2).</summary>
    public void Update()
    {
        Span<byte> next = stackalloc byte[_secret.Length];
        KeySchedule.ExpandLabel(_cryptography, TlsSuite.Hash, _secret, "traffic upd"u8, default, next);
        next.CopyTo(_secret);
        CryptographicOperations.ZeroMemory(next);
        _cipher.Dispose();
        _cipher = MakeCipher();
        Count = 0;
    }

    /// <summary>The number of the record, in what the secret gives.</summary>
    private void WriteNonce(Span<byte> into)
    {
        _iv.CopyTo(into);
        Span<byte> number = into[(Nonce - sizeof(long))..];
        BinaryPrimitives.WriteInt64BigEndian(number, BinaryPrimitives.ReadInt64BigEndian(number) ^ Count);
    }

    /// <summary>Whether a text is made a record of from where it is, though it ends elsewhere.</summary>
    public bool TakesTwo => _cipher.TakesTwo;

    /// <summary>The most bytes of the second piece of a text.</summary>
    public const int MostEnd = 64;

    /// <summary>Makes a record of <paramref name="text"/>, in as many bytes as it has and <see cref="Overhead"/>.</summary>
    public void Seal(byte type, ReadOnlySpan<byte> text, Span<byte> record) => Seal(type, text, default, record);

    /// <summary>The same for a text that ends elsewhere, with a few bytes.</summary>
    public void Seal(byte type, ReadOnlySpan<byte> text, ReadOnlySpan<byte> end, Span<byte> record)
    {
        Span<byte> nonce = stackalloc byte[Nonce], rest = stackalloc byte[MostEnd + 1];
        end.CopyTo(rest);
        rest[end.Length] = type;
        Begin(record, nonce);
        _cipher.SealTwo(nonce, text, rest[..(end.Length + 1)], record[Header..], record[..Header]);
    }

    /// <summary>The same for a text that is there already, behind <see cref="Header"/> bytes, with room behind it for the rest.</summary>
    public void Seal(byte type, Span<byte> record)
    {
        Span<byte> nonce = stackalloc byte[Nonce], inner = record[Header..^Tag];
        inner[^1] = type;
        Begin(record, nonce);
        _cipher.Seal(nonce, inner, inner, record[^Tag..], record[..Header]);
    }

    /// <summary>The same for a text in memory of ours, which <paramref name="text"/> has one byte more of: what that says is put back.</summary>
    public void SealOurs(byte type, Span<byte> text, Span<byte> record)
    {
        Span<byte> nonce = stackalloc byte[Nonce];
        byte behind = text[^1];
        text[^1] = type;
        Begin(record, nonce);
        _cipher.Seal(nonce, text, record[Header..^Tag], record[^Tag..], record[..Header]);
        text[^1] = behind;
    }

    private void Begin(Span<byte> record, Span<byte> nonce)
    {
        record[0] = RecordType.Application; // whatever it holds
        BinaryPrimitives.WriteUInt16BigEndian(record[1..], 0x0303);
        BinaryPrimitives.WriteUInt16BigEndian(record[3..], (ushort)(record.Length - Header));
        WriteNonce(nonce);
        Count++; // before it is made: one that fails has had its number
    }

    /// <summary>Opens a whole record into <paramref name="text"/>, which has room for as many bytes. Gives how many it holds, and of what.</summary>
    /// <exception cref="TlsException">It is not the one that the other end made after the last.</exception>
    public int Open(ReadOnlySpan<byte> record, Span<byte> text, out byte type) => Open(record[..Header], record[Header..], text, out type);

    /// <summary>The same for a record whose header lies elsewhere. What it holds may lie where its text goes, and nothing of it does then if this fails.</summary>
    public int Open(ReadOnlySpan<byte> header, ReadOnlySpan<byte> held, Span<byte> text, out byte type)
    {
        int length = held.Length - Tag;
        if (length < 0)
            throw new TlsException(TlsAlert.BadRecordMac, "A record is too short to be one.");
        Span<byte> nonce = stackalloc byte[Nonce], inner = text[..length];
        WriteNonce(nonce);
        if (!_cipher.TryOpen(nonce, held[..length], held[^Tag..], inner, header))
            throw new TlsException(TlsAlert.BadRecordMac, "A record is not of this connection, or not in its place.");

        Count++;
        int last = inner.LastIndexOfAnyExcept((byte)0); // behind it, zeros that only make the record longer
        if (last < 0)
            throw new TlsException(TlsAlert.UnexpectedMessage, "A record does not say what it holds.");
        type = inner[last];
        return last;
    }

    public void Dispose()
    {
        CryptographicOperations.ZeroMemory(_secret);
        _cipher.Dispose();
    }
}
