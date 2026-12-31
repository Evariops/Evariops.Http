using System.Buffers;
using System.IO.Pipelines;
using System.Text;
using Evariops.Http.Tls;

namespace Evariops.Http.Tests.Tls;

/// <summary>A server over TLS in memory: it gives back what it is told, until its client ends or breaks the protocol.</summary>
internal sealed class TlsEcho : WireInMemory
{
    /// <param name="identity">Who it is.</param>
    /// <param name="protocols">What it speaks above.</param>
    /// <param name="mostRecords">The records that it makes with a key.</param>
    /// <param name="cryptography">By whose algorithms, when it is not those that all tests have.</param>
    /// <param name="keyExchanges">Those that it takes, when they are not those that go with its certificate most often.</param>
    public TlsEcho(TlsCertificate identity, string[]? protocols = null, long mostRecords = RecordKeys.MostRecords, TlsCryptography? cryptography = null, TlsKeyExchanges? keyExchanges = null)
        : this([identity], protocols, mostRecords, cryptography, keyExchanges)
    {
    }

    /// <summary>One that has several certificates.</summary>
    public TlsEcho(TlsCertificate[] identities, string[]? protocols = null, long mostRecords = RecordKeys.MostRecords, TlsCryptography? cryptography = null, TlsKeyExchanges? keyExchanges = null) =>
        Served = ServeAsync(new TlsOffer(keyExchanges ?? identities.Usual(), identities, [.. (protocols ?? []).Select(Encoding.ASCII.GetBytes)], cryptography ?? UnderTest.Cryptography), mostRecords);

    /// <summary>Over once the connection is.</summary>
    public Task Served { get; }

    /// <summary>Whether the client and the server agreed.</summary>
    public bool IsAgreed { get; private set; }

    /// <summary>The protocol that they agreed on.</summary>
    public string Protocol { get; private set; } = "";

    /// <summary>What the server reads and writes, once they agree.</summary>
    public TlsPipe? Pipe { get; private set; }

    private async Task ServeAsync(TlsOffer offer, long mostRecords)
    {
        TlsPipe? tls = await TlsPipe.AcceptAsync(this, offer, mostRecords);
        if (tls is null)
            return;
        (IsAgreed, Protocol, Pipe) = (true, Encoding.ASCII.GetString(tls.Protocol), tls);
        ReadResult read;
        do
        {
            read = await tls.Input.ReadAsync();
            foreach (ReadOnlyMemory<byte> piece in read.Buffer)
                tls.Output.Write(piece.Span);
            tls.Input.AdvanceTo(read.Buffer.End);
            await tls.Output.FlushAsync();
        }
        while (!read.IsCompleted);
        await tls.EndAsync();
    }
}
