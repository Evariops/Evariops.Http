using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Evariops.Http.Tls;

/// <summary>
/// The sessions that clients may go on with, for a certificate (RFC 9846, 4.7.1): one that does is not shown the certificate again, and the server signs nothing. The
/// server keeps none of them. A client is given its own, sealed by a key that nobody else has, and brings it back.
/// </summary>
/// <remarks>
/// The keys are in the memory of the process and nowhere else: to another, or once it is started again, a session is unknown, and the client makes a whole handshake. One
/// seals for as long as a session lasts, and opens for as long again.
/// </remarks>
internal sealed class Sessions(TimeProvider clock) : IDisposable
{
    /// <summary>How long a client may wait before it goes on with a session.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromHours(2);

    /// <summary>How long one may go on after the other, until the server has to prove again who it is.</summary>
    public static readonly TimeSpan MostAge = TimeSpan.FromHours(24);

    private const int Name = 16, Nonce = TlsCipher.Nonce, Time = sizeof(long), Tag = TlsCipher.Tag;
    private const int Text = Time + Time + KeySchedule.MostHash;

    /// <summary>The bytes of a session, as a client has it.</summary>
    public const int Length = Name + Nonce + Text + Tag;

    private sealed class Key(TlsCryptography cryptography, long made) : IDisposable
    {
        public readonly long Made = made;
        public readonly byte[] Name = RandomNumberGenerator.GetBytes(Sessions.Name);
        public readonly TlsCipher Cipher = MakeCipher(cryptography);

        private static TlsCipher MakeCipher(TlsCryptography cryptography)
        {
            Span<byte> key = stackalloc byte[TlsProfile.KeyLength];
            RandomNumberGenerator.Fill(key);
            TlsCipher cipher = cryptography.NewCipher(key);
            CryptographicOperations.ZeroMemory(key);
            return cipher;
        }

        public void Dispose() => Cipher.Dispose();
    }

    private readonly Lock _hold = new(); // a key serves one connection at a time, for a microsecond
    private Key? _current, _previous;

    /// <summary>What a session is told that began now, with a whole handshake.</summary>
    public long Now => clock.GetTimestamp();

    /// <summary>Takes another key when the time has come, by the algorithms of who asks: what it seals is the same by any.</summary>
    private Key Current(TlsCryptography cryptography)
    {
        TimeSpan age = _current is null ? TimeSpan.MaxValue : clock.GetElapsedTime(_current.Made);
        if (age < Lifetime)
            return _current!;
        _previous?.Dispose();
        _previous = _current;
        if (age >= 2 * Lifetime)
        {
            _previous?.Dispose(); // nothing that it sealed is of use
            _previous = null;
        }

        return _current = new Key(cryptography, clock.GetTimestamp());
    }

    /// <summary>Writes a session for a client, in <see cref="Length"/> bytes. Gives for how long it is good.</summary>
    /// <param name="cryptography">By whose algorithms.</param>
    /// <param name="secret">The secret of the session.</param>
    /// <param name="since">When the server last proved who it is.</param>
    /// <param name="session">Where it goes.</param>
    public TimeSpan Seal(TlsCryptography cryptography, ReadOnlySpan<byte> secret, long since, Span<byte> session)
    {
        Span<byte> text = stackalloc byte[Text];
        BinaryPrimitives.WriteInt64LittleEndian(text, since);
        BinaryPrimitives.WriteInt64LittleEndian(text[Time..], clock.GetTimestamp());
        secret.CopyTo(text[(2 * Time)..]);
        Span<byte> name = session[..Name], nonce = session.Slice(Name, Nonce);
        RandomNumberGenerator.Fill(nonce);
        lock (_hold)
        {
            Key key = Current(cryptography);
            key.Name.CopyTo(name);
            key.Cipher.Seal(nonce, text, session.Slice(Name + Nonce, Text), session.Slice(Name + Nonce + Text, Tag), name);
        }

        CryptographicOperations.ZeroMemory(text);
        TimeSpan left = MostAge - clock.GetElapsedTime(since);
        return left < Lifetime ? left : Lifetime;
    }

    /// <summary>Whether a client brings back a session that is still good. Its secret has <see cref="KeySchedule.MostHash"/> bytes.</summary>
    public bool TryOpen(TlsCryptography cryptography, ReadOnlySpan<byte> session, Span<byte> secret, out long since)
    {
        since = 0;
        if (session.Length != Length)
            return false;
        ReadOnlySpan<byte> name = session[..Name], nonce = session.Slice(Name, Nonce);
        Span<byte> text = stackalloc byte[Text];
        lock (_hold)
        {
            Current(cryptography); // forgets those whose time is over
            Key? key = name.SequenceEqual(_current!.Name) ? _current : _previous is not null && name.SequenceEqual(_previous.Name) ? _previous : null;
            if (key is null || !key.Cipher.TryOpen(nonce, session.Slice(Name + Nonce, Text), session[^Tag..], text, name))
                return false;
        }

        since = BinaryPrimitives.ReadInt64LittleEndian(text);
        long made = BinaryPrimitives.ReadInt64LittleEndian(text[Time..]);
        text[(2 * Time)..].CopyTo(secret);
        CryptographicOperations.ZeroMemory(text);
        return clock.GetElapsedTime(made) < Lifetime && clock.GetElapsedTime(since) < MostAge;
    }

    public void Dispose()
    {
        lock (_hold)
        {
            _current?.Dispose();
            _previous?.Dispose();
        }
    }
}
