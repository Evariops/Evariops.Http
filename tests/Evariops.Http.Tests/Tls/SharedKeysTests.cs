using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Evariops.Http.Tls;

namespace Evariops.Http.Tests.Tls;

/// <summary>The keys that all the connections of a server have in common: any number of threads use them at once, while they are taken, renewed and forgotten, and nobody waits.</summary>
public sealed class SharedKeysTests
{
    private static readonly TimeSpan s_guard = TimeSpan.FromSeconds(60);

    private sealed class Clock : TimeProvider
    {
        private long _now = 1_000_000;

        public override long GetTimestamp() => Volatile.Read(ref _now);

        public override long TimestampFrequency => 1000;

        public void Pass(TimeSpan time) => Interlocked.Add(ref _now, (long)time.TotalMilliseconds);
    }

    /// <summary>Who makes ciphers, and with what: none is ever made of a key that is gone.</summary>
    private sealed class Counting : TlsCryptography
    {
        public int Made, Gone, OfNothing;

        internal override TlsCipher NewCipher(ReadOnlySpan<byte> key)
        {
            Interlocked.Increment(ref Made);
            if (!key.ContainsAnyExcept((byte)0))
                Interlocked.Increment(ref OfNothing);
            return new Cipher(this, UnderTest.Cryptography.NewCipher(key));
        }

        private sealed class Cipher(Counting all, TlsCipher inner) : TlsCipher
        {
            private int _users;

            private void Enter()
            {
                if (Interlocked.Increment(ref _users) != 1)
                    throw new InvalidOperationException("Two threads use it.");
            }

            public override void Seal(ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> text, Span<byte> into, Span<byte> tag, ReadOnlySpan<byte> shown)
            {
                Enter();
                inner.Seal(nonce, text, into, tag, shown);
                Interlocked.Decrement(ref _users);
            }

            public override bool TryOpen(ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> sealedText, ReadOnlySpan<byte> tag, Span<byte> text, ReadOnlySpan<byte> shown)
            {
                Enter();
                bool isOpen = inner.TryOpen(nonce, sealedText, tag, text, shown);
                Interlocked.Decrement(ref _users);
                return isOpen;
            }

            public override void Dispose()
            {
                Interlocked.Increment(ref all.Gone);
                inner.Dispose();
            }
        }

        public override bool Supports(TlsKeyExchanges keyExchanges) => throw new NotSupportedException();
        internal override string Lacks => throw new NotSupportedException();
        internal override TlsBlock NewBlock(ReadOnlySpan<byte> key) => throw new NotSupportedException();
        internal override TlsHash NewHash(HashAlgorithmName hash) => throw new NotSupportedException();
        internal override TlsSigner NewSigner(X509Certificate2 certificate, TlsSignature signature) => throw new NotSupportedException();
        internal override void Hmac(HashAlgorithmName hash, ReadOnlySpan<byte> key, ReadOnlySpan<byte> bytes, Span<byte> into) => throw new NotSupportedException();
        internal override void Extract(HashAlgorithmName hash, ReadOnlySpan<byte> secret, ReadOnlySpan<byte> salt, Span<byte> into) => throw new NotSupportedException();
        internal override void Expand(HashAlgorithmName hash, ReadOnlySpan<byte> secret, ReadOnlySpan<byte> info, Span<byte> into) => throw new NotSupportedException();
        internal override bool TryEncapsulate(MLKemAlgorithm algorithm, ReadOnlySpan<byte> theirs, Span<byte> ciphertext, Span<byte> secret) => throw new NotSupportedException();
        internal override bool TryAgreeX25519(ReadOnlySpan<byte> theirs, Span<byte> ours, Span<byte> secret) => throw new NotSupportedException();
    }

    /// <summary>A session that is given is taken back for as long as it lasts, though the key that sealed it is another's turn every hundredth of a second, and only then.</summary>
    [Fact]
    public async Task Sessions_are_given_and_taken_while_their_keys_change()
    {
        const int Threads = 8;
        var clock = new Clock();
        var counting = new Counting();
        var sessions = new Sessions(clock);
        long given = 0, lost = 0, wrong = 0;
        using var stop = new CancellationTokenSource();
        Task[] clients = [.. Enumerable.Range(0, Threads).Select(seed => Task.Factory.StartNew(() =>
        {
            byte[] secret = new byte[KeySchedule.MostHash], session = new byte[Sessions.Length], back = new byte[KeySchedule.MostHash];
            var random = new Random(seed);
            while (!stop.IsCancellationRequested)
            {
                random.NextBytes(secret);
                long since = sessions.Now;
                sessions.Seal(counting, secret, since, session);
                Interlocked.Increment(ref given);
                bool isBack = sessions.TryOpen(counting, session, back, out long began);
                if (isBack ? began != since || !back.AsSpan().SequenceEqual(secret) : clock.GetElapsedTime(since) < Sessions.Lifetime)
                    Interlocked.Increment(ref wrong);
                if (!isBack)
                    Interlocked.Increment(ref lost);
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default))];
        for (int i = 0; i < 300; i++)
        {
            clock.Pass(i % 10 == 0 ? 2 * Sessions.Lifetime : Sessions.Lifetime); // as if nobody had come for so long, now and then
            await Task.Delay(1, TestContext.Current.CancellationToken);
        }

        await stop.CancelAsync();
        await Task.WhenAll(clients).WaitAsync(s_guard, TestContext.Current.CancellationToken);
        Assert.Equal((0, 0), (wrong, counting.OfNothing));
        Assert.True(given > 1000 && lost < given / 2, $"{lost} of {given} were lost");
        sessions.Dispose();
        Assert.Equal(counting.Made, counting.Gone); // with each key, all that was made of it
        Assert.Throws<ObjectDisposedException>(() => sessions.Seal(counting, new byte[KeySchedule.MostHash], sessions.Now, new byte[Sessions.Length]));
    }

    /// <summary>A certificate that is renewed leaves the one from before to the collector, for handshakes may have it: nothing is left of its keys then.</summary>
    [Fact]
    public void The_keys_of_who_is_forgotten_are_gone_with_him()
    {
        WatchedCryptography watched = new();
        byte[] secret = SecretOfForgotten(watched);
        for (int i = 0; i < 10 && secret.AsSpan().ContainsAnyExcept((byte)0); i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }

        Assert.Equal(new byte[TlsSuite.KeyLength], secret);

        [MethodImpl(MethodImplOptions.NoInlining)]
        static byte[] SecretOfForgotten(WatchedCryptography watched)
        {
            var sessions = new Sessions(TimeProvider.System);
            sessions.Seal(watched, new byte[KeySchedule.MostHash], sessions.Now, new byte[Sessions.Length]);
            byte[] its = SecretOf(KeysOf(sessions).Current!);
            Assert.True(its.AsSpan().ContainsAnyExcept((byte)0));
            return its;
        }
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_keys")]
    private static extern ref Sessions.Keys KeysOf(Sessions sessions);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_secret")]
    private static extern ref byte[] SecretOf(Sessions.Key key);

    /// <summary>Connections sign at once by one certificate, each with what it signs with to itself.</summary>
    [Theory]
    [InlineData("ML-DSA-87")]
    [InlineData("P-384")]
    [InlineData("RSA-2048")]
    public async Task Many_sign_at_once(string kind)
    {
        using var identity = new TestIdentity(key: kind);
        ServerIdentity server = identity.Server.Identity;
        using X509Certificate2 certificate = X509CertificateLoader.LoadCertificateFromFile(identity.CertificateFile);
        await Task.WhenAll(Enumerable.Range(0, Environment.ProcessorCount + 2).Select(signer => Task.Factory.StartNew(() =>
        {
            byte[] content = new byte[100], signature = new byte[8192];
            content[0] = (byte)signer;
            for (int i = 0; i < 12; i++)
            {
                int length = server.Sign(UnderTest.Cryptography, content, signature);
                Assert.True(IsOf(certificate, content, signature.AsSpan(0, length)));
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default))).WaitAsync(s_guard, TestContext.Current.CancellationToken);
    }

#pragma warning disable SYSLIB5006 // it was experimental in .NET 10, and is not in .NET 11
    private static bool IsOf(X509Certificate2 certificate, byte[] content, ReadOnlySpan<byte> signature)
    {
        using MLDsa? lattice = certificate.GetMLDsaPublicKey();
        using ECDsa? point = certificate.GetECDsaPublicKey();
        using RSA? numbers = certificate.GetRSAPublicKey();
        return lattice?.VerifyData(content, signature) ?? point?.VerifyData(content, signature, HashAlgorithmName.SHA384, DSASignatureFormat.Rfc3279DerSequence)
            ?? numbers!.VerifyData(content, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pss);
    }
#pragma warning restore SYSLIB5006

    /// <summary>However many have it renewed at once, and whatever its files are meanwhile, it ends with what they hold, and is whole at any time.</summary>
    [Fact]
    public async Task Many_renew_a_certificate_at_once()
    {
        using var identity = new TestIdentity(TlsSignature.EcdsaP384);
        TlsCertificate certificate = identity.ToCertificate();
        for (int round = 0; round < 10; round++)
        {
            (string text, string key) = identity.Make();
            await Task.WhenAll(Enumerable.Range(0, 4).Select(who => Task.Run(() =>
            {
                if (who == 0)
                {
                    File.WriteAllText(identity.CertificateFile, text);
                    File.WriteAllText(identity.KeyFile, key);
                }

                for (int i = 0; i < 5; i++)
                {
                    try
                    {
                        if (who == 1)
                            certificate.Follow();
                        else
                            certificate.Renew();
                    }
                    catch (Exception e) when (who != 0 && e is CryptographicException or IOException)
                    {
                        // One of the two was not there yet
                    }

                    Assert.NotEmpty(certificate.Identity.Message);
                }
            }, TestContext.Current.CancellationToken))).WaitAsync(s_guard, TestContext.Current.CancellationToken);
            using X509Certificate2 last = X509Certificate2.CreateFromPem(text);
            Assert.True(certificate.Identity.Message.AsSpan().IndexOf(last.RawData) > 0);
        }
    }
}
