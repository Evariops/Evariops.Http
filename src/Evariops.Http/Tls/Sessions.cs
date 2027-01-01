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

    /// <summary>
    /// What seals, for as many connections at once as there are processors: each has a cipher of its own meanwhile. It is gone once nobody uses it any more, be that after its time: whoever comes then finds that it is
    /// over, and never a key of which nothing is left.
    /// </summary>
    internal sealed class Key
    {
        public readonly long Made;
        public readonly byte[] Name = RandomNumberGenerator.GetBytes(Sessions.Name);
        private readonly byte[] _secret = GC.AllocateUninitializedArray<byte>(TlsSuite.KeyLength, pinned: true); // where it stays, and nothing else is left of it
        private readonly Idle<TlsCipher> _ciphers = new();
        private int _users = 1; // the sessions themselves, until its time is over

        public Key(TlsCryptography cryptography, long made)
        {
            Made = made;
            RandomNumberGenerator.Fill(_secret);
            _ciphers.Give(cryptography.NewCipher(_secret));
        }

        /// <summary>Whether it may be used, until <see cref="Release"/>.</summary>
        private bool TryUse()
        {
            int users;
            do
            {
                users = Volatile.Read(ref _users);
                if (users == 0)
                    return false;
            }
            while (Interlocked.CompareExchange(ref _users, users + 1, users) != users);
            return true;
        }

        public void Release()
        {
            if (Interlocked.Decrement(ref _users) != 0)
                return;
            CryptographicOperations.ZeroMemory(_secret);
            _ciphers.Dispose();
            GC.SuppressFinalize(this);
        }

        /// <summary>The certificate was renewed, and the one from before left to the collector with all that it had: handshakes went on with it. The ciphers see to themselves likewise.</summary>
        ~Key() => CryptographicOperations.ZeroMemory(_secret);

        private TlsCipher Take(TlsCryptography cryptography) => _ciphers.Take() ?? cryptography.NewCipher(_secret);

        /// <summary>False: its time is over.</summary>
        public bool TrySeal(TlsCryptography cryptography, ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> text, Span<byte> into, Span<byte> tag)
        {
            if (!TryUse())
                return false;
            try
            {
                TlsCipher cipher = Take(cryptography);
                cipher.Seal(nonce, text, into, tag, Name);
                _ciphers.Give(cipher);
                return true;
            }
            finally
            {
                Release();
            }
        }

        /// <summary>False: its time is over, or it has not sealed this.</summary>
        public bool TryOpen(TlsCryptography cryptography, ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> sealedText, ReadOnlySpan<byte> tag, Span<byte> text)
        {
            if (!TryUse())
                return false;
            try
            {
                TlsCipher cipher = Take(cryptography);
                bool isOpen = cipher.TryOpen(nonce, sealedText, tag, text, Name);
                _ciphers.Give(cipher);
                return isOpen;
            }
            finally
            {
                Release();
            }
        }
    }

    /// <summary>The key that seals, and the one before it, that opens what it has sealed. Nobody changes them: others take their place at once.</summary>
    internal sealed class Keys(Key? current, Key? previous)
    {
        public readonly Key? Current = current, Previous = previous;
    }

    private static readonly Keys s_none = new(null, null), s_over = new(null, null);

    private Keys _keys = s_none;

    /// <summary>What a session is told that began now, with a whole handshake.</summary>
    public long Now => clock.GetTimestamp();

    /// <summary>Takes another key when the time has come, by the algorithms of who asks: what it seals is the same by any.</summary>
    private Keys KeysOfNow(TlsCryptography cryptography)
    {
        while (true)
        {
            Keys keys = Volatile.Read(ref _keys);
            ObjectDisposedException.ThrowIf(keys == s_over, this);
            TimeSpan age = keys.Current is null ? TimeSpan.MaxValue : clock.GetElapsedTime(keys.Current.Made);
            if (age < Lifetime)
                return keys;
            var next = new Keys(new Key(cryptography, clock.GetTimestamp()), age < 2 * Lifetime ? keys.Current : null); // or else nothing that it sealed is of use
            if (Interlocked.CompareExchange(ref _keys, next, keys) != keys)
            {
                next.Current!.Release(); // somebody else has seen that it is time
                continue;
            }

            keys.Previous?.Release();
            if (next.Previous is null)
                keys.Current?.Release();
            return next;
        }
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
        Key key;
        do
        {
            key = KeysOfNow(cryptography).Current!;
            key.Name.CopyTo(name);
        }
        while (!key.TrySeal(cryptography, nonce, text, session.Slice(Name + Nonce, Text), session.Slice(Name + Nonce + Text, Tag)));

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
        Keys keys = KeysOfNow(cryptography); // without those whose time is over
        Key? key = name.SequenceEqual(keys.Current!.Name) ? keys.Current : keys.Previous is not null && name.SequenceEqual(keys.Previous.Name) ? keys.Previous : null;
        if (key is null || !key.TryOpen(cryptography, nonce, session.Slice(Name + Nonce, Text), session[^Tag..], text))
            return false;

        since = BinaryPrimitives.ReadInt64LittleEndian(text);
        long made = BinaryPrimitives.ReadInt64LittleEndian(text[Time..]);
        text[(2 * Time)..].CopyTo(secret);
        CryptographicOperations.ZeroMemory(text);
        return clock.GetElapsedTime(made) < Lifetime && clock.GetElapsedTime(since) < MostAge;
    }

    public void Dispose()
    {
        Keys keys = Interlocked.Exchange(ref _keys, s_over);
        keys.Current?.Release();
        keys.Previous?.Release();
    }
}
