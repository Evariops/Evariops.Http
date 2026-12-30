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
    public TlsEcho(TlsCertificate identity, string[]? protocols = null, long mostRecords = RecordKeys.MostRecords)
        : this([identity], protocols, mostRecords)
    {
    }

    /// <summary>One that has several profiles.</summary>
    public TlsEcho(TlsCertificate[] identities, string[]? protocols = null, long mostRecords = RecordKeys.MostRecords) =>
        Served = ServeAsync(new TlsOffer(identities, [.. (protocols ?? []).Select(Encoding.ASCII.GetBytes)]), mostRecords);

    /// <summary>Over once the connection is.</summary>
    public Task Served { get; }

    /// <summary>Whether the client and the server agreed.</summary>
    public bool IsAgreed { get; private set; }

    /// <summary>The protocol that they agreed on.</summary>
    public string Protocol { get; private set; } = "";

    private async Task ServeAsync(TlsOffer offer, long mostRecords)
    {
        TlsPipe? tls = await TlsPipe.AcceptAsync(this, offer, mostRecords);
        if (tls is null)
            return;
        (IsAgreed, Protocol) = (true, Encoding.ASCII.GetString(tls.Protocol));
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
