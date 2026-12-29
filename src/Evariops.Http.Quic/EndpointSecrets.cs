using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Evariops.Http.Quic;

/// <summary>
/// What an endpoint gives its clients that they cannot make themselves: the names of its connections, what shows that a client is at its address, and what ends a connection
/// that was forgotten. All of it comes from one key, and nothing is to be remembered.
/// </summary>
internal sealed class EndpointSecrets
{
    /// <summary>The bytes of the names that the server gives itself.</summary>
    public const int NameLength = sizeof(ulong);

    private const int Tag = 16, MostAddress = 32;
    private const byte OfName = 1, OfToken = 2; // what a hash is for, so that none passes for another

    private readonly byte[] _key = RandomNumberGenerator.GetBytes(32), _resetKey = RandomNumberGenerator.GetBytes(32);

    /// <summary>
    /// The name of a connection, from the one that its client gave it with its first packet: the same for each datagram that has that one, for a client may send several before
    /// it hears of ours. Nobody else can tell it beforehand.
    /// </summary>
    /// <param name="firstDestination">How the client names the server at first.</param>
    /// <param name="client">Its address, as the system has it.</param>
    public ulong NameOf(ReadOnlySpan<byte> firstDestination, ReadOnlySpan<byte> client)
    {
        Span<byte> hash = stackalloc byte[HMACSHA256.HashSizeInBytes];
        Hash(OfName, 0, client, firstDestination, hash);
        return BinaryPrimitives.ReadUInt64LittleEndian(hash);
    }

    /// <summary>What ends the connection of that name for its client, though the server knows nothing of it any more.</summary>
    public void WriteResetToken(Span<byte> to, ReadOnlySpan<byte> name) => OtherPackets.WriteResetToken(to, _resetKey, name);

    /// <summary>The bytes of what <see cref="WriteToken"/> makes.</summary>
    public static int TokenLength(ReadOnlySpan<byte> firstDestination) => sizeof(long) + Tag + firstDestination.Length;

    /// <summary>What a client brings back that was asked to begin again: when that was, and how it named the server at first.</summary>
    public void WriteToken(Span<byte> to, ReadOnlySpan<byte> firstDestination, ReadOnlySpan<byte> client, long now)
    {
        Span<byte> hash = stackalloc byte[HMACSHA256.HashSizeInBytes];
        Hash(OfToken, now, client, firstDestination, hash);
        BinaryPrimitives.WriteInt64LittleEndian(to, now);
        hash[..Tag].CopyTo(to[sizeof(long)..]);
        firstDestination.CopyTo(to[(sizeof(long) + Tag)..]);
    }

    /// <summary>Whether the client was given that, at the address where it is now, and lately. One from elsewhere is as good as none (RFC 9000, 8.1.3).</summary>
    public bool TryReadToken(ReadOnlySpan<byte> token, ReadOnlySpan<byte> client, long now, out ReadOnlySpan<byte> firstDestination)
    {
        const long Lasts = 10_000_000; // microseconds: it comes back at once
        firstDestination = default;
        if (token.Length is <= sizeof(long) + Tag or > sizeof(long) + Tag + PacketHeader.MostId)
            return false;
        long since = BinaryPrimitives.ReadInt64LittleEndian(token);
        ReadOnlySpan<byte> destination = token[(sizeof(long) + Tag)..];
        Span<byte> hash = stackalloc byte[HMACSHA256.HashSizeInBytes];
        Hash(OfToken, since, client, destination, hash);
        if (!CryptographicOperations.FixedTimeEquals(hash[..Tag], token.Slice(sizeof(long), Tag)) || now - since > Lasts)
            return false;
        firstDestination = destination;
        return true;
    }

    private void Hash(byte what, long time, ReadOnlySpan<byte> client, ReadOnlySpan<byte> destination, Span<byte> into)
    {
        Span<byte> all = stackalloc byte[1 + sizeof(long) + 1 + MostAddress + PacketHeader.MostId];
        ReadOnlySpan<byte> address = client[..Math.Min(client.Length, MostAddress)];
        all[0] = what;
        BinaryPrimitives.WriteInt64LittleEndian(all[1..], time);
        all[1 + sizeof(long)] = (byte)address.Length;
        int at = 1 + sizeof(long) + 1;
        address.CopyTo(all[at..]);
        at += address.Length;
        destination.CopyTo(all[at..]);
        HMACSHA256.HashData(_key, all[..(at + destination.Length)], into);
    }
}
