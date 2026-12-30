using System.Net;
using Evariops.Http.Hosting;

namespace Evariops.Http.Protocol;

/// <summary>That a client has left, for who asks to be told. Nothing is made before somebody does, and most requests are over before that. Any thread.</summary>
internal struct Departure
{
    /// <summary>What is cancelled once the client has left.</summary>
    /// <param name="watch">Whoever is told of what the callbacks of an application throw. Null: they are none of an application.</param>
    public sealed class Source(ConnectionWatch? watch) : CancellationTokenSource
    {
        /// <summary>It has. Whoever waits for that goes on elsewhere, and not inside of this call.</summary>
        public void Tell() => _ = TellAsync();

        private async Task TellAsync()
        {
            IPEndPoint? client = watch?.Client; // who may be forgotten once it has left
            try
            {
                await CancelAsync().ConfigureAwait(false);
            }
            catch (Exception e)
            {
                watch?.Observer.Tell(e is AggregateException { InnerExceptions: [Exception alone] } ? alone : e, null, client);
            }
        }
    }

    private static readonly Source s_gone = Gone();

    private Source? _source;

    private static Source Gone()
    {
        var gone = new Source(null);
        gone.Cancel();
        return gone;
    }

    /// <summary>What is cancelled once the client has left.</summary>
    public CancellationToken Token => Take(null, out _).Token;

    /// <summary>The same, and whether it was made by this call.</summary>
    /// <param name="watch">Whose connection it is, when it is an application that asks.</param>
    /// <param name="isNew">Whether nobody had asked before.</param>
    public Source Take(ConnectionWatch? watch, out bool isNew)
    {
        isNew = false;
        if (Volatile.Read(ref _source) is { } source)
            return source;
        var made = new Source(watch);
        source = Interlocked.CompareExchange(ref _source, made, null);
        isNew = source is null;
        return source ?? made;
    }

    /// <summary>It has left.</summary>
    public void Tell()
    {
        if (Interlocked.Exchange(ref _source, s_gone) is { } source && source != s_gone)
            source.Tell();
    }

    /// <summary>The request is over: who asked is told nothing any more.</summary>
    public void Forget() => Volatile.Write(ref _source, null);
}
