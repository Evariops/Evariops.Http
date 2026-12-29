using System.Buffers.Binary;
using System.Security.Cryptography;
using Evariops.Http.Tls13;
using static Evariops.Http.Conformance.TlsWire;

namespace Evariops.Http.Conformance;

/// <summary>What the messages of TLS are written with.</summary>
internal static class TlsWire
{
    public const int ServerName = 0, Groups = 10, Schemes = 13, Protocols = 16, Padding = 21, PreSharedKey = 41, EarlyData = 42, Versions = 43, PskModes = 45, Shares = 51, Quic = 57;

    public static byte[] Short(int value) => [(byte)(value >> 8), (byte)value];

    public static byte[] Vector(params byte[] bytes) => [.. Short(bytes.Length), .. bytes];

    public static byte[] ShortVector(params byte[] bytes) => [(byte)bytes.Length, .. bytes];

    public static byte[] Message(byte type, params byte[] body) => [type, (byte)(body.Length >> 16), (byte)(body.Length >> 8), (byte)body.Length, .. body];

    public static byte[] Share(int group, byte[] key) => [.. Short(group), .. Vector(key)];

    /// <summary>A record that is not protected.</summary>
    public static byte[] Clear(byte type, params byte[] text) => [type, 3, 3, .. Vector(text)];
}

/// <summary>A hello that is right, for a test to make it wrong in one thing.</summary>
internal sealed class Hello : IDisposable
{
    /// <summary>The group of the profile, one that it has not, and the bytes of the key that are numbers of ML-KEM.</summary>
    public readonly int Group, OtherGroup, Numbers;
    public int Version = 0x0303;
    public byte[] Session = [], Suites = [0x13, 0x02], Compressions = [0], Behind = [];
    public readonly byte[] Random = RandomNumberGenerator.GetBytes(32);
    public readonly byte[] Key;
    public List<(int Type, byte[] Data)>? Extensions;
    private readonly MLKem _key;
    private readonly bool _isStrict;

    public Hello(bool isStrict)
    {
        (Group, OtherGroup, Numbers) = isStrict ? (0x0202, 0x11EC, 1536) : (0x11EC, 0x0202, 1152);
        _isStrict = isStrict;
        _key = MLKem.GenerateKey(isStrict ? MLKemAlgorithm.MLKem1024 : MLKemAlgorithm.MLKem768);
        Key = isStrict ? _key.ExportEncapsulationKey() : [.. _key.ExportEncapsulationKey(), 9, .. new byte[31]]; // RFC 7748: the key of a secret that is 1
        Extensions =
        [
            (Versions, ShortVector(3, 4)),
            (Groups, Vector(Short(Group))),
            (Schemes, isStrict ? Vector(9, 4, 9, 5, 9, 6) : Vector(4, 3, 8, 4, 5, 3)),
            (Shares, Vector(TlsWire.Share(Group, Key))),
        ];
    }

    /// <summary>Another extension of a type in the place of the first, or behind the others; without data, none of that type.</summary>
    public Hello With(int type, byte[]? data)
    {
        int at = Extensions!.FindIndex(e => e.Type == type);
        if (data is null)
            Extensions.RemoveAt(at);
        else if (at >= 0)
            Extensions[at] = (type, data);
        else
            Extensions.Add((type, data));
        return this;
    }

    public Hello Also(int type, params byte[] data)
    {
        Extensions!.Add((type, data));
        return this;
    }

    public byte[] ToMessage() =>
        Message(1, [.. Short(Version), .. Random, .. ShortVector(Session), .. Vector(Suites), .. ShortVector(Compressions),
            .. Extensions is null ? [] : Vector([.. Extensions.SelectMany(static e => (byte[])[.. Short(e.Type), .. Vector(e.Data)])]), .. Behind]);

    /// <summary>The secret that the server's answer makes with <see cref="Key"/>. That of X25519 is the server's own key: the secret of the client is 1.</summary>
    public byte[] Share(byte[] answer) => _isStrict ? _key.Decapsulate(answer) : [.. _key.Decapsulate(answer[..^32]), .. answer[^32..]];

    public void Dispose() => _key.Dispose();
}

/// <summary>
/// A client that says what a test wants, right or wrong, under the keys that it agrees on with the server: it has the key schedule of the server, that another
/// client is there to check (the tests of the server), and records of its own.
/// </summary>
internal sealed class TlsClient(bool isStrict) : IDisposable
{
    /// <summary>One way of the connection.</summary>
    private sealed class Protection(byte[] secret)
    {
        private byte[] _secret = secret;
        private long _count;

        private byte[] Expand(string label, int length)
        {
            var bytes = new byte[length];
            KeySchedule.ExpandLabel(HashAlgorithmName.SHA384, _secret, System.Text.Encoding.ASCII.GetBytes(label), default, bytes);
            return bytes;
        }

        private (AesGcm Cipher, byte[] Nonce) Next()
        {
            byte[] nonce = Expand("iv", 12), number = new byte[12];
            BinaryPrimitives.WriteInt64BigEndian(number.AsSpan(4), _count++);
            return (new AesGcm(Expand("key", 32), 16), [.. nonce.Zip(number, static (a, b) => (byte)(a ^ b))]);
        }

        public void Update() => (_secret, _count) = (Expand("traffic upd", 48), 0);

        public byte[] Seal(byte[] inner, int version)
        {
            (AesGcm cipher, byte[] nonce) = Next();
            using (cipher)
            {
                byte[] made = new byte[inner.Length], tag = new byte[16], header = [23, .. Short(version), .. Short(inner.Length + 16)];
                cipher.Encrypt(nonce, inner, made, tag, header);
                return [.. header, .. made, .. tag];
            }
        }

        public (byte Type, byte[] Text) Open(ReadOnlySpan<byte> record)
        {
            (AesGcm cipher, byte[] nonce) = Next();
            using (cipher)
            {
                var inner = new byte[record.Length - 5 - 16];
                cipher.Decrypt(nonce, record[5..^16], record[^16..], inner, record[..5]);
                return (inner[^1], inner[..^1]); // the server does not pad
            }
        }
    }

    private readonly KeySchedule _keys = new(HashAlgorithmName.SHA384);
    private readonly byte[] _application = new byte[48];
    private Protection? _ours, _theirs;
    private byte[] _finish = [];

    public Hello Hello { get; } = new(isStrict);

    /// <summary>The records of the server, in their order, but for its flight and the updates of its keys, which say what they are.</summary>
    public List<(byte Type, byte[] Text)> Heard { get; } = [];

    /// <summary>A hello, in one record.</summary>
    public byte[] SayHello()
    {
        byte[] message = Hello.ToMessage();
        _keys.Add(message);
        return Clear(22, message);
    }

    public byte[] Seal(byte type, params byte[] text) => SealInner([.. text, type]);

    /// <summary>A record of all these bytes: the text, its type and what makes it longer.</summary>
    public byte[] SealInner(byte[] inner, int version = 0x0303) => _ours!.Seal(inner, version);

    /// <summary>The message that ends the handshake. What the client says from here on is under other keys.</summary>
    public byte[] Finish()
    {
        byte[] record = Seal(22, _finish);
        _ours = new Protection(_application);
        return record;
    }

    /// <summary>The same message, for a test to say it otherwise.</summary>
    public byte[] FinishMessage => _finish;

    /// <summary>Goes on with the next key, whether it says so or not.</summary>
    public void Update() => _ours!.Update();

    /// <summary>What a client says to go on with another key.</summary>
    public byte[] SayUpdate(bool asksServer)
    {
        byte[] record = Seal(22, 24, 0, 0, 1, (byte)(asksServer ? 1 : 0));
        Update();
        return record;
    }

    /// <summary>Whole records of the server.</summary>
    public void Hear(byte[] records)
    {
        for (int at = 0, length; at < records.Length; at += length)
        {
            length = 5 + BinaryPrimitives.ReadUInt16BigEndian(records.AsSpan(at + 3));
            Assert.InRange(length, 5 + 1, 5 + 16_384 + 1 + 16);
            Assert.Equal([3, 3], records[(at + 1)..(at + 3)]);
            byte[] record = records[at..(at + length)];
            (byte type, byte[] text) = record[0] == 23 ? _theirs!.Open(record) : (record[0], record[5..]);
            Heard.Add((type, text));
            if (type == 22)
                HearMessages(text);
        }
    }

    private void HearMessages(byte[] messages)
    {
        for (int at = 0, length; at < messages.Length; at += length)
        {
            length = 4 + ((messages[at + 1] << 16) | (messages[at + 2] << 8) | messages[at + 3]);
            byte[] message = messages[at..(at + length)];
            if (message[0] == 24)
            {
                Assert.Equal([24, 0, 0, 1, 0], messages); // the server asks for nothing
                _theirs!.Update();
                continue;
            }

            byte[] client = new byte[48], server = new byte[48];
            if (message[0] == 2)
            {
                bool asksAgain = message.AsSpan(6, 32).SequenceEqual(SHA256.HashData("HelloRetryRequest"u8));
                if (asksAgain)
                    _keys.ShortenHello();
                _keys.Add(message);
                if (asksAgain)
                    continue;
                _keys.EnterHandshake(Hello.Share(message[^(isStrict ? 1568 : 1120)..]), client, server); // its key is the last of its extensions
                (_ours, _theirs, _handshake) = (new Protection(client), new Protection(server), client);
                continue;
            }

            _keys.Add(message);
            if (message[0] != 20)
                continue;
            var proof = new byte[48];
            _keys.Finish(_handshake, proof);
            _finish = Message(20, proof);
            _keys.EnterApplication(_application, server);
            _theirs = new Protection(server);
        }
    }

    private byte[] _handshake = [];

    public void Dispose()
    {
        Hello.Dispose();
        _keys.Dispose();
    }
}
