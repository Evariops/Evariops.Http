using System.Buffers;
using System.IO.Pipelines;
using System.Text;
using Evariops.Http.Hosting;

namespace Evariops.Http.Tests;

/// <summary>A connection served by the engine without a network nor a host: what the client sends and gets are two pipes in memory.</summary>
internal sealed class EngineConnection : IDuplexPipe
{
    private sealed class Watch(EngineConnection connection, CancellationToken stopping) : ConnectionWatch(connection.Input, stopping)
    {
        protected internal override void Abort(string reason) => connection.Aborted = reason;
    }

    // The engine runs inside of what a test sends: when that returns, it has done all it could with it
    private static readonly PipeOptions s_inline = new(readerScheduler: PipeScheduler.Inline, writerScheduler: PipeScheduler.Inline, useSynchronizationContext: false);

    private readonly Pipe _sent = new(s_inline), _answered = new(s_inline);
    private readonly CancellationTokenSource _stopping = new();

    public EngineConnection(Router router, bool isHttp2 = false)
    {
        Clock = new Watch(this, _stopping.Token);
        Served = HttpEngine.ServeAsync(this, router, Clock, isHttp2);
    }

    public PipeReader Input => _sent.Reader;

    public PipeWriter Output => _answered.Writer;

    /// <summary>The engine's time, which a test moves by a second with <see cref="ConnectionWatch.Look"/>.</summary>
    public ConnectionWatch Clock { get; }

    /// <summary>Why the engine cut the connection, if it did.</summary>
    public string? Aborted { get; private set; }

    /// <summary>Over once the engine has done with the connection.</summary>
    public Task Served { get; }

    public void Stop() => _stopping.Cancel();

    public Task SendAsync(string text) => SendAsync(Encoding.Latin1.GetBytes(text));

    public async Task SendAsync(byte[] bytes) => await _sent.Writer.WriteAsync(bytes);

    /// <summary>So many seconds pass.</summary>
    public void Wait(int seconds)
    {
        for (int i = 0; i < seconds; i++)
            Clock.Look();
    }

    /// <summary>What the engine has answered and flushed up to now, which is read no more.</summary>
    public byte[] TakeAnswer()
    {
        if (!_answered.Reader.TryRead(out ReadResult read))
            return [];
        byte[] answer = read.Buffer.ToArray();
        _answered.Reader.AdvanceTo(read.Buffer.End);
        return answer;
    }

    /// <summary>Sends nothing more, and gives all that the engine answered until it was done.</summary>
    public async Task<string> EndAsync()
    {
        await _sent.Writer.CompleteAsync();
        await Served;
        await _answered.Writer.CompleteAsync();
        ReadResult all = await _answered.Reader.ReadAtLeastAsync(int.MaxValue);
        return Encoding.Latin1.GetString(all.Buffer);
    }

    /// <summary>What the engine answers to these bytes, sent at once.</summary>
    public static async Task<string> AnswerAsync(Router router, string request)
    {
        var connection = new EngineConnection(router);
        await connection.SendAsync(request);
        return await connection.EndAsync();
    }
}
