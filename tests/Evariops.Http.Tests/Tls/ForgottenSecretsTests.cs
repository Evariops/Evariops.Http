using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Evariops.Http.Quic;
using Evariops.Http.Tls;
using Microsoft.Win32.SafeHandles;

namespace Evariops.Http.Tests.Tls;

/// <summary>
/// Once a connection is over, nothing of its keys nor of its secrets is in the memory of the server: who would read that later, by a fault of another program or in a dump, could else read what was said before. All that
/// was made is noted, in another form, and looked for in the whole memory of the process.
/// </summary>
/// <remarks>.NET may move an array, and leaves what it held where it was until that is used again: there is no collection meanwhile here, and this says nothing of it.</remarks>
[Collection(nameof(Alone))]
public sealed class ForgottenSecretsTests
{
    private const ulong Mask = 0xA5C3_5A3C_96E1_7B2D;

    /// <summary>The first bytes of each secret, masked, for this not to be where they are found.</summary>
    private readonly HashSet<ulong> _made = [];

    private readonly List<ulong> _order = []; // in which they were made
    private readonly List<string> _where = [];

    private void Note(ReadOnlySpan<byte> secret)
    {
        ulong first = MemoryMarshal.Read<ulong>(secret) ^ Mask;
        if (_made.Add(first))
            _order.Add(first);
    }

    /// <summary>None is left. Or else, which, and where.</summary>
    private void IsNone(int left) => Assert.True(left == 0, $"{left} left: {string.Join("; ", _where)}");

    // ---- The memory ------------------------------------------------------------------------------------------------------------

    /// <summary>How many of the secrets are somewhere between two addresses, of what the process may write to. All of them begin where an array or a local may.</summary>
    private unsafe int CountLeft(long from, long to)
    {
        const int Room = 1 << 20, Page = 4096;
        var isMaybe = new bool[1 << 16]; // by some of its bits: most of the memory is none of them
        foreach (ulong one in _made)
            isMaybe[(ushort)(one ^ Mask)] = true;
        var found = new HashSet<ulong>();
        ulong* room = (ulong*)NativeMemory.Alloc(Room);
        try
        {
            using SafeFileHandle memory = File.OpenHandle("/proc/self/mem"), pages = File.OpenHandle("/proc/self/pagemap");
            Span<ulong> states = stackalloc ulong[Room / Page + 1];
            foreach (string line in File.ReadAllLines("/proc/self/maps"))
            {
                string[] words = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (words[1] != "rw-p")
                    continue;
                int dash = words[0].IndexOf('-', StringComparison.Ordinal);
                long at = long.Parse(words[0].AsSpan(0, dash), NumberStyles.HexNumber, CultureInfo.InvariantCulture), end = long.Parse(words[0].AsSpan(dash + 1), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                (at, end) = (Math.Max(at, from), Math.Min(end, to));
                for (int length; at < end; at += length)
                {
                    // Most of what .NET has was never written to
                    int read = RandomAccess.Read(pages, MemoryMarshal.AsBytes(states), at / Page * sizeof(ulong)) / sizeof(ulong);
                    if (read > 1 && !states[..read].ContainsAnyInRange(1UL << 62, ulong.MaxValue)) // neither there nor put aside
                    {
                        length = (read - 1) * Page;
                        continue;
                    }

                    try
                    {
                        length = RandomAccess.Read(memory, new Span<byte>(room, (int)Math.Min(Room, end - at)), at);
                    }
                    catch (IOException)
                    {
                        length = (int)(Page - at % Page); // it is gone meanwhile, or guards the end of a stack: the others are to be read
                        continue;
                    }

                    if (length == 0)
                        break;
                    for (int i = 0; i < length / sizeof(ulong); i++)
                    {
                        if (isMaybe[(ushort)room[i]] && _made.Contains(room[i] ^ Mask) && (nuint)(at + i * sizeof(ulong)) - (nuint)room >= Room)
                        {
                            found.Add(room[i] ^ Mask);
                            _where.Add($"number {_order.IndexOf(room[i] ^ Mask) + 1} of {_order.Count}, {(to == long.MaxValue ? $"in {words[^1]}" : $"{to - at - i * sizeof(ulong):N0} bytes below the first")}");
                        }
                    }
                }
            }
        }
        finally
        {
            NativeMemory.Clear(room, Room);
            NativeMemory.Free(room);
        }

        return found.Count;
    }

    /// <summary>
    /// Does something without a collection, and gives how many of the secrets that were made are left then, and how many were made. It is done by a thread of its own that stops there, for what is left on its stack not
    /// to be written over.
    /// </summary>
    /// <param name="does">What makes them.</param>
    /// <param name="onStack">Whether only the stack is looked at, for who has them still has them.</param>
    private unsafe (int Left, int Made) CountAfter(Action does, bool onStack = false)
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "Only Linux shows a process its own memory.");
        const int Stack = 1 << 20;
        (int Left, int Made)? least = null;
        for (int i = 0; i < 10; i++)
        {
            does(); // and the second time, nothing is to be compiled, which takes much of the stack
            _made.Clear();
            _order.Clear();
            _where.Clear();
            GC.Collect();
            Assert.True(GC.TryStartNoGCRegion(64 << 20));
            long top = 0;
            bool isDone = false, isSeen = false;
            ExceptionDispatchInfo? wrong = null;
            var thread = new Thread([MethodImpl(MethodImplOptions.AggressiveOptimization)] () => // or .NET would make its loop better while it waits, there where nothing is to be written
            {
                ulong here = 0; // which is where a secret may be too: all is read by eight bytes
                top = (long)&here;
                try
                {
                    does();
                }
                catch (Exception e)
                {
                    wrong = ExceptionDispatchInfo.Capture(e);
                }

                Volatile.Write(ref isDone, true);
                while (!Volatile.Read(ref isSeen)) // it calls nothing
                {
                }
            }, Stack);
            thread.Start();
            while (!Volatile.Read(ref isDone))
                Thread.Sleep(1);
            int left = onStack ? CountLeft(top - Stack, top) : CountLeft(0, long.MaxValue);
            Volatile.Write(ref isSeen, true);
            thread.Join();
            wrong?.Throw();
            if (System.Runtime.GCSettings.LatencyMode != System.Runtime.GCLatencyMode.NoGCRegion)
                continue; // something else of the process has taken more than that
            GC.EndNoGCRegion();
            if (least is null || left < least.Value.Left)
                least = (left, _made.Count);
            if (left == 0)
                break;
            // Or else the system has stopped the thread for a moment, and put all that the processor had on its stack. What the code leaves there, it leaves each time
        }

        if (least is { } sure)
            return sure;
        Assert.Skip("The process collects its memory all the time.");
        return default;
    }

    private WatchedCryptography Watched(bool isAwsLc) => new(isAwsLc ? UnderTest.AwsLc : TlsCryptography.OfSystem, Note);

    /// <summary>What is kept is found, and so what is not found is not there.</summary>
    [Fact]
    public void What_is_kept_is_found()
    {
        byte[] kept = GC.AllocateArray<byte>(48, pinned: true);
        Assert.Equal((1, 1), CountAfter(() =>
        {
            RandomNumberGenerator.Fill(kept);
            Note(kept);
        }));
        Assert.Equal((0, 1), CountAfter(() =>
        {
            RandomNumberGenerator.Fill(kept);
            Note(kept);
            CryptographicOperations.ZeroMemory(kept);
        }));
        GC.KeepAlive(kept);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void What_is_on_the_stack_is_found(bool isKept) => Assert.Equal((isKept ? 1 : 0, 1), CountAfter(() => Write(isKept), onStack: true));

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void Write(bool isKept)
    {
        Span<byte> local = stackalloc byte[48];
        RandomNumberGenerator.Fill(local);
        Note(local);
        if (!isKept)
            CryptographicOperations.ZeroMemory(local);
    }

    // ---- What has them ---------------------------------------------------------------------------------------------------------

    /// <summary>What has the keys of a connection over TCP, or over QUIC.</summary>
    private sealed class Carrier(TlsCryptography cryptography, bool overQuic) : IHandshakeCarrier
    {
        public readonly List<IDisposable> Keys = [];

        public void Send(TlsLevel level, ReadOnlySpan<byte> messages)
        {
        }

        public void Enter(TlsLevel level, ReadOnlySpan<byte> clientSecret, ReadOnlySpan<byte> serverSecret)
        {
            if (!overQuic)
                Keys.AddRange([new RecordKeys(cryptography, clientSecret), new RecordKeys(cryptography, serverSecret)]);
            else
                Keys.Add(level == TlsLevel.Handshake ? PacketKeys.OfHandshake(cryptography, clientSecret, serverSecret) : new ApplicationKeys(cryptography, clientSecret, serverSecret, updatesAfter: 2) { IsConfirmed = true });
        }
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_finished")]
    private static extern ref byte[] FinishOf(ServerHandshake handshake);

    /// <summary>A hello of a client that makes nothing of the answer, for the secrets are to be the server's alone.</summary>
    private static byte[] Hello(bool isCnsa)
    {
        using MLKem key = MLKem.GenerateKey(isCnsa ? MLKemAlgorithm.MLKem1024 : MLKemAlgorithm.MLKem768);
        byte[] share = isCnsa ? key.ExportEncapsulationKey() : [.. key.ExportEncapsulationKey(), 9, .. new byte[31]];
        byte[] group = isCnsa ? [2, 2] : [0x11, 0xEC];
        static byte[] Vector(params byte[] bytes) => [(byte)(bytes.Length >> 8), (byte)bytes.Length, .. bytes];
        byte[] extensions =
        [
            0, 43, .. Vector(2, 3, 4), 0, 10, .. Vector(Vector(group)), 0, 13, .. Vector(Vector(isCnsa ? [9, 6] : [5, 3])), 0, 51, .. Vector(Vector([.. group, .. Vector(share)])),
            0, 45, .. Vector(1, 1), 0, 16, .. Vector(Vector([2, .. "h3"u8])), 0, 57, .. Vector(),
        ];
        byte[] body = [3, 3, .. new byte[32], 0, .. Vector(0x13, 0x02), 1, 0, .. Vector(extensions)];
        return [1, 0, (byte)(body.Length >> 8), (byte)body.Length, .. body];
    }

    /// <summary>A handshake to its end, the sessions that it gives, and keys that change: once over, none of the thirty secrets or so is left.</summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public void A_connection_leaves_nothing(bool isCnsa, bool isAwsLc)
    {
        WatchedCryptography watched = Watched(isAwsLc);
        TlsSignature kind = isCnsa ? TlsSignature.MLDsa87 : TlsSignature.EcdsaP384;
        Assert.SkipUnless(watched.Supports(kind), "The cryptography below has not all of this.");
        byte[] hello = Hello(isCnsa);
        (int left, int made) = CountAfter(() =>
        {
            using var identity = new TestIdentity(kind);
            var carrier = new Carrier(watched, overQuic: true);
            using (var handshake = new ServerHandshake(new TlsOffer(identity.Exchanges, [identity.Server], ["h3"u8.ToArray()], watched), carrier, [1]))
            {
                handshake.Receive(TlsLevel.Hello, hello);
                handshake.Receive(TlsLevel.Handshake, [20, 0, 0, 48, .. FinishOf(handshake)]);
                Assert.True(handshake.IsOver);
            }

            var keys = (ApplicationKeys)carrier.Keys[^1];
            var packet = new byte[1 + 8 + 2 + 20 + PayloadKey.Tag];
            for (int number = 0; number < 5; number++)
            {
                packet[0] = 0x41;
                keys.Seal(packet, 1 + 8, 2, number);
                keys.Acknowledge(number);
            }

            carrier.Keys.ForEach(static k => k.Dispose());
        });
        Assert.InRange(made, 20, 60);
        IsNone(left);
    }

    /// <summary>A client that goes on with a session, whose secret is what the others come from.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_session_that_goes_on_leaves_nothing(bool isAwsLc)
    {
        WatchedCryptography watched = Watched(isAwsLc);
        (int left, int made) = CountAfter(() =>
        {
            HashAlgorithmName hash = HashAlgorithmName.SHA384;
            Span<byte> secret = stackalloc byte[48], key = stackalloc byte[48], next = stackalloc byte[48], proof = stackalloc byte[48], client = stackalloc byte[48], server = stackalloc byte[48];
            RandomNumberGenerator.Fill(secret);
            Note(secret);
            TlsCryptography.OfSystem.Extract(hash, secret, new byte[48], key);
            KeySchedule.ExpandLabel(TlsCryptography.OfSystem, hash, key, "res binder"u8, SHA384.HashData([]), next);
            KeySchedule.ExpandLabel(TlsCryptography.OfSystem, hash, next, "finished"u8, default, key);
            HMACSHA384.HashData(key, SHA384.HashData("hello"u8), proof);
            using (var keys = new KeySchedule(watched, hash))
            {
                keys.Add("hello"u8);
                Assert.True(keys.Resume(secret, proof));
                RandomNumberGenerator.Fill(secret);
                Note(secret);
                keys.EnterHandshake(secret, client, server);
                keys.EnterApplication(client, server);
                keys.EnterSessions();
                keys.MakeSession([0], client);
            }

            CryptographicOperations.ZeroMemory(secret);
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(next);
            CryptographicOperations.ZeroMemory(client);
            CryptographicOperations.ZeroMemory(server);
        });
        Assert.InRange(made, 12, 20);
        IsNone(left);
    }

    /// <summary>
    /// The keys of records, over TCP. Who takes the memory of a connection that goes on has its keys of now, and none that it had before (RFC 9846, 7.2 and F.1.2).
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Keys_that_were_changed_are_gone(bool isAwsLc)
    {
        WatchedCryptography watched = Watched(isAwsLc);
        RecordKeys? keys = null;
        int before = 0;
        (int left, int made) = CountAfter(() =>
        {
            Span<byte> secret = stackalloc byte[48], record = stackalloc byte[100];
            RandomNumberGenerator.Fill(secret);
            Note(secret);
            keys = new RecordKeys(watched, secret);
            CryptographicOperations.ZeroMemory(secret);
            for (int i = 0; i < 3; i++)
            {
                keys.Seal(RecordType.Application, new byte[10], record[..(10 + RecordKeys.Overhead)]);
                before = _made.Count;
                keys.Update();
            }
        });
        Assert.InRange(made - before, 1, 5);
        Assert.InRange(left, 1, made - before); // of the last keys, which are in use

        (left, _) = CountAfter(() =>
        {
            Span<byte> secret = stackalloc byte[48];
            RandomNumberGenerator.Fill(secret);
            Note(secret);
            keys = new RecordKeys(watched, secret);
            CryptographicOperations.ZeroMemory(secret);
            keys.Dispose();
        });
        IsNone(left);
    }

    /// <summary>A secret that is no longer to be, or is only on its way: what makes it cleans behind itself, each time, and whatever has it then.</summary>
    [Theory]
    [MemberData(nameof(Steps))]
    public void No_step_leaves_anything_on_the_stack(string step, bool isAwsLc)
    {
        WatchedCryptography watched = Watched(isAwsLc);
        HashAlgorithmName hash = HashAlgorithmName.SHA384;
        using var identity = new TestIdentity();
        byte[] secret = GC.AllocateArray<byte>(48, pinned: true), client = GC.AllocateArray<byte>(48, pinned: true), server = GC.AllocateArray<byte>(48, pinned: true), session = new byte[Sessions.Length],
            packet = new byte[100], hello = Hello(isCnsa: true);
        using var sessions = new Sessions(TimeProvider.System);
        var kept = new List<IDisposable>();
        T Keep<T>(T one) where T : IDisposable
        {
            kept.Add(one);
            return one;
        }

        // What is made before, and what is looked at
        KeySchedule Schedule(bool isAgreed)
        {
            KeySchedule keys = Keep(new KeySchedule(watched, hash));
            if (isAgreed)
                keys.EnterHandshake(secret, client, server);
            return keys;
        }

        (ServerHandshake, Carrier) Handshake()
        {
            var carrier = new Carrier(watched, overQuic: true);
            return (Keep(new ServerHandshake(new TlsOffer(identity.Exchanges, [identity.Server], ["h3"u8.ToArray()], watched), carrier, [1])), carrier);
        }

        Func<Action> prepare = step switch
        {
            "a block" => () => () => Keep(watched.NewBlock(secret.AsSpan(0, 32))),
            "the keys of records" => () => () => Keep(new RecordKeys(watched, secret)),
            "the next keys of records" => () => Keep(new RecordKeys(watched, secret)).Update,
            "a session that is given" => () => () => sessions.Seal(watched, secret, sessions.Now, session),
            "a session that comes back" => () =>
            {
                sessions.Seal(watched, secret, sessions.Now, session);
                return () => Assert.True(sessions.TryOpen(watched, session, client, out _));
            },
            "the key of the sessions" => () =>
            {
                Sessions others = Keep(new Sessions(TimeProvider.System));
                return () => Assert.False(others.TryOpen(watched, session, client, out _)); // which makes it
            },
            "the secrets of a session" => () =>
            {
                KeySchedule keys = Schedule(isAgreed: false);
                return () => Assert.False(keys.Resume(secret, server));
            },
            "the secrets of a handshake" => () =>
            {
                KeySchedule keys = Schedule(isAgreed: false);
                return () => keys.EnterHandshake(secret, client, server);
            },
            "the secrets of what is said" => () =>
            {
                KeySchedule keys = Schedule(isAgreed: true);
                return () => keys.EnterApplication(client, server);
            },
            "the secrets of what comes later" => () => Schedule(isAgreed: true).EnterSessions,
            "the end of a handshake" => () =>
            {
                KeySchedule keys = Schedule(isAgreed: true);
                return () => keys.Finish(secret, server);
            },
            "an answer to a hello" => () =>
            {
                (ServerHandshake handshake, Carrier carrier) = Handshake();
                kept.AddRange(carrier.Keys);
                return () => handshake.Receive(TlsLevel.Hello, hello);
            },
            "what a client gets once it has finished" => () =>
            {
                (ServerHandshake handshake, _) = Handshake();
                handshake.Receive(TlsLevel.Hello, hello);
                byte[] finish = [20, 0, 0, 48, .. FinishOf(handshake)];
                return () => handshake.Receive(TlsLevel.Handshake, finish);
            },
            "the keys of packets" => () => () => Keep(PacketKeys.OfHandshake(watched, secret, secret)),
            "the next keys of packets" => () =>
            {
                ApplicationKeys keys = Keep(new ApplicationKeys(watched, secret, secret, updatesAfter: 0) { IsConfirmed = true });
                FirstSentBy(keys) = PacketNumber.None; // the client has what was sent by it
                return () => keys.Seal(packet, 9, 2, 0);
            },
            _ => throw new ArgumentOutOfRangeException(nameof(step)),
        };
        RandomNumberGenerator.Fill(secret);
        Action next = static () => { };
        bool isLookedAt = false; // each other time, and then it makes nothing beside
        (int left, int made) = CountAfter(() =>
        {
            Action now = isLookedAt ? next : prepare();
            if (!isLookedAt)
                next = prepare();
            isLookedAt = !isLookedAt;
            Note(secret);
            now();
        }, onStack: true);
        kept.ForEach(static k => k.Dispose());
        Assert.InRange(made, 1, 40);
        IsNone(left);
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_firstSent")]
    private static extern ref long FirstSentBy(ApplicationKeys keys);

    public static MatrixTheoryData<string, bool> Steps => new(
        [
            "a block", "the keys of records", "the next keys of records", "a session that is given", "a session that comes back", "the key of the sessions", "the secrets of a session", "the secrets of a handshake", "the secrets of what is said",
            "the secrets of what comes later", "the end of a handshake", "an answer to a hello", "what a client gets once it has finished", "the keys of packets", "the next keys of packets",
        ], [false, true]);

    /// <summary>The keys that seal the sessions, that open more than one connection.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void The_keys_of_sessions_are_gone_with_the_certificate(bool isAwsLc)
    {
        WatchedCryptography watched = Watched(isAwsLc);
        Assert.Equal((0, 2), CountAfter(() =>
        {
            Span<byte> secret = stackalloc byte[KeySchedule.MostHash], session = stackalloc byte[Sessions.Length];
            RandomNumberGenerator.Fill(secret);
            Note(secret);
            using var sessions = new Sessions(TimeProvider.System);
            sessions.Seal(watched, secret, sessions.Now, session);
            CryptographicOperations.ZeroMemory(secret);
            Assert.True(sessions.TryOpen(watched, session, secret, out _));
            CryptographicOperations.ZeroMemory(secret);
        }));
    }
}
