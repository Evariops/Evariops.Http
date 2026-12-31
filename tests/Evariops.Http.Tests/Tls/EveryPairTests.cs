using System.Net;
using System.Text;
using Evariops.Http.Tests.Quic;
using Evariops.Http.Tls;
using static Evariops.Http.Tests.Http3.Http3Client;

namespace Evariops.Http.Tests.Tls;

public sealed class EveryPairOpenSslTests() : EveryPairTests(isAwsLc: false);

public sealed class EveryPairAwsLcTests() : EveryPairTests(isAwsLc: true);

/// <summary>Any key exchange goes with any certificate, as TLS 1.3 has it: each of the nine, with a client that is not ours, over TCP and over QUIC.</summary>
public abstract class EveryPairTests(bool isAwsLc)
{
    private readonly TlsCryptography _cryptography = isAwsLc ? UnderTest.AwsLc : UnderTest.Cryptography;

    private static CancellationToken Cancelled => TestContext.Current.CancellationToken;

    /// <summary>Those that are to be had here: without .NET 11, the system has one alone.</summary>
    private (TlsKeyExchanges Its, string Name)[] Exchanges => Array.FindAll<(TlsKeyExchanges Its, string Name)>(
        [(TlsKeyExchanges.MLKem1024, "MLKEM1024"), (TlsKeyExchanges.X25519MLKem768, "X25519MLKEM768"), (TlsKeyExchanges.X25519, "X25519")], e => _cryptography.Supports(e.Its));

    [Theory]
    [InlineData("ML-DSA-87")]
    [InlineData("P-384")]
    [InlineData("RSA-2048")]
    public async Task Any_key_exchange_goes_with_any_certificate(string key)
    {
        using var identity = new TestIdentity(key: key);
        foreach ((TlsKeyExchanges its, string name) in Exchanges)
        {
            // Over TCP, and again with the session that it got
            using var first = new OpenSslClient(identity.CertificateFile, name);
            await AgreeAsync(first, new TlsEcho(identity.Server, cryptography: _cryptography, keyExchanges: its));
            Assert.Equal((name, false), (first.Group?.ToUpperInvariant(), first.IsResumed));
            using var again = new OpenSslClient(identity.CertificateFile, name);
            again.Resume(first);
            await AgreeAsync(again, new TlsEcho(identity.Server, cryptography: _cryptography, keyExchanges: its));
            Assert.True(again.IsResumed);

            await using HttpServer server = new HttpServer(new HttpServerOptions { Cryptography = _cryptography, Logger = null }).MapGet("/", static x => x.Response.Text("hello"u8))
                .ListenHttp3(new IPEndPoint(IPAddress.Loopback, 0), its, identity.ToCertificate());
            server.Start();
            await using OpenSslQuic client = await OpenSslQuic.ConnectAsync(server.Addresses[0], identity.CertificateFile, name);
            using OpenSslQuic.Stream stream = await client.OpenAsync();
            await stream.WriteAsync(Block(Request("GET", "/")), ends: true);
            Assert.Equal("hello", Encoding.ASCII.GetString(BodyOf(Read(await stream.ReadAllAsync()))));
        }
    }

    /// <summary>A certificate of RSA, for want of another, and nothing that a quantum computer could read later: that was not to be had while the one went with the other.</summary>
    [Fact]
    public async Task A_certificate_of_RSA_does_not_bring_X25519_alone_with_it()
    {
        Assert.SkipUnless(_cryptography.Supports(TlsKeyExchanges.X25519MLKem768), "The cryptography below has not all of this.");
        using var identity = new TestIdentity(TlsSignature.Rsa);
        using var old = new OpenSslClient(identity.CertificateFile, "X25519:P-256");
        var server = new TlsEcho(identity.Server, cryptography: _cryptography, keyExchanges: TlsKeyExchanges.X25519MLKem768);
        old.Shake();
        await server.SendAsync(old.Take());
        Assert.True(server is { Served.IsCompletedSuccessfully: true, IsAgreed: false });
        Assert.Equal([21, 3, 3, 0, 2, 2, (byte)TlsAlert.HandshakeFailure], server.TakeAnswer());
        using var browser = new OpenSslClient(identity.CertificateFile, "*X25519MLKEM768:*X25519:P-256");
        await AgreeAsync(browser, new TlsEcho(identity.Server, cryptography: _cryptography, keyExchanges: TlsKeyExchanges.X25519MLKem768));
        Assert.Equal("X25519MLKEM768", browser.Group, ignoreCase: true);
    }

    private static async Task AgreeAsync(OpenSslClient client, TlsEcho server)
    {
        for (int turn = 0; turn < 6 && !(client.Shake() & server.IsAgreed); turn++)
        {
            await server.SendAsync(client.Take());
            client.Receive(server.TakeAnswer());
        }

        Cancelled.ThrowIfCancellationRequested();
        Assert.True(server.IsAgreed);
        client.Write("from the client"u8.ToArray());
        await server.SendAsync(client.Take());
        client.Receive(server.TakeAnswer());
        Assert.Equal("from the client", Encoding.ASCII.GetString(client.Read()));
    }
}
