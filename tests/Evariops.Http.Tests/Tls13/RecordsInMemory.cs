using System.Buffers.Binary;
using System.Security.Cryptography;
using Evariops.Http.Tls13;

namespace Evariops.Http.Tests.Tls13;

/// <summary>A handshake carried by the records of TCP (RFC 9846, 5), as few of their rules as a test needs: what the client sends goes in, and what it is sent comes out.</summary>
internal sealed class RecordsInMemory : IHandshakeCarrier, IDisposable
{
    private const byte ChangeCipherSpec = 20, Alert = 21, Handshake = 22, Application = 23;

    /// <summary>One way of a connection, under the keys of a level.</summary>
    private sealed class Protection
    {
        private readonly TlsSuite _suite;
        private readonly byte[] _key, _iv = new byte[12];
        private long _count;

        public Protection(TlsSuite suite, ReadOnlySpan<byte> secret)
        {
            _suite = suite;
            _key = new byte[suite == TlsSuite.Aes128GcmSha256 ? 16 : 32];
            KeySchedule.ExpandLabel(TlsSuites.HashOf(suite), secret, "key"u8, default, _key);
            KeySchedule.ExpandLabel(TlsSuites.HashOf(suite), secret, "iv"u8, default, _iv);
        }

        private byte[] NextNonce()
        {
            var nonce = new byte[12];
            BinaryPrimitives.WriteInt64BigEndian(nonce.AsSpan(4), _count++);
            for (int i = 0; i < 12; i++)
                nonce[i] ^= _iv[i];
            return nonce;
        }

        public byte[] Seal(byte type, ReadOnlySpan<byte> text)
        {
            byte[] inner = [.. text, type], sealed_ = new byte[inner.Length], tag = new byte[16];
            byte[] header = [Application, 3, 3, (byte)((inner.Length + 16) >> 8), (byte)(inner.Length + 16)];
            if (_suite == TlsSuite.ChaCha20Poly1305Sha256)
            {
                using var cipher = new ChaCha20Poly1305(_key);
                cipher.Encrypt(NextNonce(), inner, sealed_, tag, header);
            }
            else
            {
                using var cipher = new AesGcm(_key, 16);
                cipher.Encrypt(NextNonce(), inner, sealed_, tag, header);
            }

            return [.. header, .. sealed_, .. tag];
        }

        public (byte Type, byte[] Text) Open(ReadOnlySpan<byte> record)
        {
            var inner = new byte[record.Length - 5 - 16];
            if (_suite == TlsSuite.ChaCha20Poly1305Sha256)
            {
                using var cipher = new ChaCha20Poly1305(_key);
                cipher.Decrypt(NextNonce(), record[5..^16], record[^16..], inner, record[..5]);
            }
            else
            {
                using var cipher = new AesGcm(_key, 16);
                cipher.Decrypt(NextNonce(), record[5..^16], record[^16..], inner, record[..5]);
            }

            int end = Array.FindLastIndex(inner, static b => b != 0);
            return (inner[end], inner[..end]);
        }
    }

    private readonly List<byte> _toClient = [], _fromClient = [];
    private readonly Protection?[] _ofClient = new Protection?[3], _ofServer = new Protection?[3];

    public RecordsInMemory(ServerIdentity identity, params byte[][] protocols) => Server = new ServerHandshake(identity, protocols, this);

    public ServerHandshake Server { get; }

    /// <summary>What the client said, once the handshake was over.</summary>
    public List<byte> Received { get; } = [];

    /// <summary>How many hellos the server sent: 2, when it asked for another.</summary>
    public int Hellos { get; private set; }

    void IHandshakeCarrier.Send(TlsLevel level, ReadOnlySpan<byte> messages)
    {
        if (level == TlsLevel.Hello)
        {
            Hellos++;
            _toClient.AddRange([Handshake, 3, 3, (byte)(messages.Length >> 8), (byte)messages.Length, .. messages]);
            return;
        }

        for (; !messages.IsEmpty; messages = messages[Math.Min(messages.Length, 16_384)..])
            _toClient.AddRange(_ofServer[(int)level]!.Seal(Handshake, messages[..Math.Min(messages.Length, 16_384)]));
    }

    void IHandshakeCarrier.Enter(TlsLevel level, TlsSuite suite, ReadOnlySpan<byte> clientSecret, ReadOnlySpan<byte> serverSecret) =>
        (_ofClient[(int)level], _ofServer[(int)level]) = (new Protection(suite, clientSecret), new Protection(suite, serverSecret));

    public void Send(ReadOnlySpan<byte> text) => _toClient.AddRange(_ofServer[(int)TlsLevel.Application]!.Seal(Application, text));

    /// <summary>What goes to the client, which is given once.</summary>
    public byte[] Take()
    {
        byte[] taken = [.. _toClient];
        _toClient.Clear();
        return taken;
    }

    /// <summary>What the client sent, cut anywhere.</summary>
    public void Receive(ReadOnlySpan<byte> bytes)
    {
        _fromClient.AddRange(bytes);
        while (_fromClient.Count >= 5 && _fromClient.Count >= 5 + ((_fromClient[3] << 8) | _fromClient[4]))
        {
            byte[] record = [.. _fromClient.Take(5 + ((_fromClient[3] << 8) | _fromClient[4]))];
            _fromClient.RemoveRange(0, record.Length);
            if (record[0] == ChangeCipherSpec)
                continue; // it says nothing, for what lies between (RFC 9846, E.4)
            (byte type, byte[] text) = record[0] == Application ? _ofClient[(int)Server.Level]!.Open(record) : (record[0], record[5..]);
            switch (type)
            {
                case Handshake:
                    Server.Receive(Server.Level, text);
                    break;
                case Application:
                    Received.AddRange(text);
                    break;
                case Alert:
                    throw new IOException($"The client says {text[1]}.");
            }
        }
    }

    public void Dispose() => Server.Dispose();
}
