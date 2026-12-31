using System.Buffers;
using Evariops.Http.Protocol;

namespace Evariops.Http;

/// <summary>
/// What the client gets, the same to a handler whatever the version of HTTP: its status and its fields, and its body when it is written piece by piece. One that is there whole goes by the <see cref="Exchange"/>
/// itself: <see cref="Exchange.Text(string)"/>, <see cref="Exchange.Json{T}(T)"/>, <see cref="Exchange.Respond(int)"/>. It is the handler's for as long as that one.
/// </summary>
public sealed class HttpResponse
{
    private readonly Exchange _exchange;

    internal HttpResponse(Exchange exchange) => _exchange = exchange;

    /// <summary>The status of the response, 200 unless it is told another.</summary>
    public int Status
    {
        get => _exchange.Status;
        set => _exchange.Status = value;
    }

    /// <summary>Whether a response was given or started. Its status and its fields have left then, or are about to.</summary>
    public bool HasStarted => _exchange.HasStarted;

    /// <summary>One more field.</summary>
    /// <param name="name">Its name, in lower case. Not one of those that frame the response, which are the server's: <c>content-length</c>, <c>transfer-encoding</c>, <c>connection</c>...</param>
    /// <param name="value">Its value, on one line and without space around it.</param>
    /// <exception cref="ArgumentException">HTTP has no such field: written as it is, it could end the response, and begin another.</exception>
    public void AddHeader(ReadOnlySpan<byte> name, ReadOnlySpan<byte> value)
    {
        Check(name, value);
        _exchange.AddKnown(name, value);
    }

    /// <summary>
    /// A field that goes behind the body of a response that was started, until its handler ends. Over HTTP/1.1, only a response whose length was not told
    /// has room for it: another goes without.
    /// </summary>
    /// <param name="name">Its name, as for <see cref="AddHeader"/>.</param>
    /// <param name="value">Its value, on one line.</param>
    /// <exception cref="ArgumentException">HTTP has no such field.</exception>
    /// <exception cref="InvalidOperationException">The response was not started.</exception>
    public void AddTrailer(ReadOnlySpan<byte> name, ReadOnlySpan<byte> value)
    {
        Check(name, value);
        if (!HasStarted)
            throw new InvalidOperationException("The response has not started: this may go before its body.");
        _exchange.WriteTrailer(name, value);
    }

    private static void Check(ReadOnlySpan<byte> name, ReadOnlySpan<byte> value)
    {
        if (FieldKinds.Of(name) is not (FieldKind.Other or FieldKind.Cookie) || !Grammar.IsWholeValue(value))
            throw new ArgumentException("This is no field that a response may have.");
    }

    /// <summary>Starts a response whose body is written piece by piece. A <paramref name="length"/> of -1: it is not known.</summary>
    public void Start(ReadOnlySpan<byte> contentType, long length) => _exchange.Start(contentType, length);

    /// <summary>A piece of the body. Over once the connection has room for the next.</summary>
    public ValueTask WriteAsync(ReadOnlySequence<byte> piece) => _exchange.WriteAsync(piece);

    /// <summary>
    /// Has what was written leave now, the head of the response included. Without it, small pieces over HTTP/1.1 leave together, when there are enough of
    /// them, or when the handler reads the body or ends.
    /// </summary>
    public ValueTask FlushAsync() => _exchange.FlushAsync();
}
