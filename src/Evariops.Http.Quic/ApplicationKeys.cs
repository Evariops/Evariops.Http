using System.Security.Cryptography;
using Evariops.Http.Tls;

namespace Evariops.Http.Quic;

/// <summary>
/// The keys of an open connection, both ways (RFC 9001, 6). Either end takes the next ones when it wants, and the other follows: a bit of each packet tells by which it was
/// made. They come from the ones before, and tell nothing of them.
/// </summary>
/// <remarks>
/// The numbers of the packets are hidden by the same key all along. Which key opens a packet is chosen by that bit and by its number, and never by trying: one that was made up
/// takes as long to fail, whatever it says.
/// </remarks>
internal sealed class ApplicationKeys : IDisposable
{
    private const byte Reserved = 0x18, PhaseBit = 0x04;

    /// <summary>One way: a key after the other.</summary>
    private sealed class Chain : IDisposable
    {
        private readonly TlsCryptography _cryptography;
        private readonly byte[] _secret; // of the next key that this makes

        public Chain(TlsCryptography cryptography, ReadOnlySpan<byte> secret)
        {
            _cryptography = cryptography;
            _secret = secret.ToArray();
            Header = new HeaderKey(cryptography, TlsProfile.Hash, TlsProfile.KeyLength, secret);
        }

        public HeaderKey Header { get; }

        public PayloadKey Next()
        {
            var key = new PayloadKey(_cryptography, TlsProfile.Hash, TlsProfile.KeyLength, _secret);
            Span<byte> next = stackalloc byte[_secret.Length];
            KeySchedule.ExpandLabel(_cryptography, TlsProfile.Hash, _secret, "quic ku"u8, default, next);
            next.CopyTo(_secret);
            CryptographicOperations.ZeroMemory(next);
            return key;
        }

        public void Dispose()
        {
            CryptographicOperations.ZeroMemory(_secret);
            Header.Dispose();
        }
    }

    private readonly Chain _fromClient, _toClient;
    private readonly long _updatesAfter;

    private bool _phase; // of the current keys, both ways
    private PayloadKey _theirs, _theirNext;
    private PayloadKey? _theirPrevious;
    private long _firstReceived = long.MaxValue; // the least number that the current key has opened
    private long _failed;

    private PayloadKey _ours;
    private long _sealed;                             // by the current key
    private long _firstSent = long.MaxValue;          // by it too
    private long _acknowledged = PacketNumber.None;

    /// <param name="cryptography">By whose algorithms.</param>
    /// <param name="theirs">The secret of what the client sends, from TLS.</param>
    /// <param name="ours">That of what it is sent.</param>
    /// <param name="updatesAfter">How many packets a key makes before this end takes the next by itself: half of what it may, for the client to have the time to follow.</param>
    public ApplicationKeys(TlsCryptography cryptography, ReadOnlySpan<byte> theirs, ReadOnlySpan<byte> ours, long updatesAfter = PayloadKey.MostSealed / 2)
    {
        _updatesAfter = updatesAfter;
        (_fromClient, _toClient) = (new Chain(cryptography, theirs), new Chain(cryptography, ours));
        (_theirs, _theirNext, _ours) = (_fromClient.Next(), _fromClient.Next(), _toClient.Next());
    }

    /// <summary>Whether the handshake is confirmed (RFC 9001, 4.1.2): this end takes no other key before.</summary>
    public bool IsConfirmed { get; set; }

    /// <summary>
    /// Whether the client uses the current keys, and the ones before are only kept for packets that are late. <see cref="Forget"/> is to be called three times as long after as
    /// a probe takes (RFC 9001, 6.5).
    /// </summary>
    public bool HasToForget => _theirPrevious is not null && _firstReceived != long.MaxValue;

    public void Forget()
    {
        _theirPrevious?.Dispose();
        _theirPrevious = null;
    }

    /// <summary>The client has received this packet, and maybe some before it.</summary>
    public void Acknowledge(long number) => _acknowledged = Math.Max(_acknowledged, number);

    /// <summary>
    /// Whether this end may take the next keys: the client has the current ones, for it has received what was made by them, and has had the time to forget the ones before.
    /// </summary>
    private bool MayUpdate => IsConfirmed && _theirPrevious is null && _firstSent <= _acknowledged;

    // ---- What is sent -----------------------------------------------------------------------------------------

    /// <summary>Makes a packet of what lies there, as <see cref="PacketKeys.Seal"/> does, by the key of now.</summary>
    /// <exception cref="QuicException">The key may make no more, and the client does not let it be changed.</exception>
    public void Seal(Span<byte> packet, int numberAt, int numberLength, long number)
    {
        if (_sealed >= _updatesAfter && MayUpdate)
            Update();
        if (_sealed >= PayloadKey.MostSealed)
            throw new QuicException(QuicError.AeadLimitReached, "The key has made as many packets as it is sure for.");
        if (_phase)
            packet[0] |= PhaseBit;
        PacketNumber.Write(packet.Slice(numberAt, numberLength), number);
        _ours.Seal(packet, numberAt + numberLength, number);
        _toClient.Header.Hide(packet, numberAt, numberLength);
        _sealed++;
        _firstSent = Math.Min(_firstSent, number);
    }

    /// <summary>Both ways change together. What the client still sends by the key before is opened until <see cref="Forget"/>.</summary>
    private void Update()
    {
        Forget();
        (_theirPrevious, _theirs, _theirNext) = (_theirs, _theirNext, _fromClient.Next());
        _firstReceived = long.MaxValue;
        _ours.Dispose();
        _ours = _toClient.Next();
        (_sealed, _firstSent) = (0, long.MaxValue);
        _phase = !_phase;
    }

    // ---- What is received ---------------------------------------------------------------------------------------

    /// <summary>Opens a packet where it lies, as <see cref="PacketKeys.TryOpen"/> does.</summary>
    /// <exception cref="QuicException">The client made it, and not as it has to; or so many came that it did not make that one might pass for its own.</exception>
    public bool TryOpen(Span<byte> packet, int numberAt, long largest, out long number, out ReadOnlySpan<byte> payload)
    {
        number = PacketNumber.None;
        payload = default;
        int numberLength = _fromClient.Header.Show(packet, numberAt);
        if (numberLength == 0)
            return false;
        number = PacketNumber.Restore(packet.Slice(numberAt, numberLength), largest);
        int payloadAt = numberAt + numberLength;

        // The bit is the same for the keys before and for the next ones. One from before has a number below all of the current key's
        PayloadKey key = ((packet[0] & PhaseBit) != 0) == _phase ? _theirs : _theirPrevious is not null && number < _firstReceived ? _theirPrevious : _theirNext;
        if (!key.TryOpen(packet, payloadAt, number))
        {
            if (++_failed > PayloadKey.MostFailed)
                throw new QuicException(QuicError.AeadLimitReached, "Too many packets came that the client did not make.");
            return false;
        }

        PacketKeys.ThrowIfAny(packet[0], Reserved);
        if (key == _theirNext)
        {
            if (_firstSent == long.MaxValue)
                throw new QuicException(QuicError.KeyUpdate, "The client changes its key again, and has not heard that the server followed.");
            Update();
        }

        if (key == _theirs)
            _firstReceived = Math.Min(_firstReceived, number);
        payload = packet[payloadAt..^PayloadKey.Tag];
        return true;
    }

    public void Dispose()
    {
        Forget();
        _theirs.Dispose();
        _theirNext.Dispose();
        _ours.Dispose();
        _fromClient.Dispose();
        _toClient.Dispose();
    }
}
