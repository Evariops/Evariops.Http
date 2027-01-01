using System.IO.Pipelines;
using System.Net;
using System.Text;
using Evariops.Http.Hosting;

namespace Evariops.Http.Tests;

/// <summary>A connection served by the engine without a network nor a host.</summary>
internal sealed class EngineConnection : WireInMemory
{
    private sealed class Watch(EngineConnection connection, CancellationToken stopping) : ConnectionWatch(connection.Input, stopping)
    {
        public override IPEndPoint? Client => connection.Client;

        public override CancellationToken ClientLeft => connection.Left;

        protected internal override void Abort(string reason) => connection.Aborted = reason;

        private protected override long Taken => connection.Taken;

        private protected override long Come => connection.Come;

        internal override long CameBefore => connection.CameBefore;
    }

    private readonly CancellationTokenSource _stopping = new();

    public EngineConnection(Router router, bool isHttp2 = false, HttpServerLimits? limits = null, PipeWriter? output = null, int segment = -1)
        : base(output, segment)
    {
        Clock = new Watch(this, _stopping.Token) { Limits = limits ?? HttpServerLimits.Default };
        Served = HttpEngine.ServeAsync(this, router, Clock, isHttp2);
    }

    /// <summary>What its transport says that the client has taken, or -1: it says nothing of that.</summary>
    public long Taken { get; set; } = -1;

    /// <summary>The same of what the client has sent.</summary>
    public long Come { get; set; } = -1;

    /// <summary>A moment by which all that was sent had come (<see cref="ConnectionWatch.CameBefore"/>). Nobody knows, unless a test says it.</summary>
    public long CameBefore { get; set; } = long.MaxValue;

    /// <summary>Where the client is.</summary>
    public IPEndPoint? Client { get; set; }

    /// <summary>The engine's time, which a test moves by a second with <see cref="ConnectionWatch.Look"/>.</summary>
    public ConnectionWatch Clock { get; }

    /// <summary>Why the engine cut the connection, if it did.</summary>
    public string? Aborted { get; private set; }

    /// <summary>Over once the engine has done with the connection.</summary>
    public Task Served { get; }

    public void Stop() => _stopping.Cancel();

    public Task SendAsync(string text) => SendAsync(Encoding.Latin1.GetBytes(text));

    /// <summary>So many seconds pass.</summary>
    public void Wait(int seconds)
    {
        for (int i = 0; i < seconds; i++)
            Clock.Look();
    }

    /// <summary>Sends nothing more, and gives all that the engine answered until it was done.</summary>
    public async Task<string> EndAsync()
    {
        await LeaveAsync();
        await Served;
        return Encoding.Latin1.GetString(await TakeWholeAsync());
    }

    /// <summary>What the engine answers to these bytes, sent at once.</summary>
    public static async Task<string> AnswerAsync(Router router, string request)
    {
        var connection = new EngineConnection(router);
        await connection.SendAsync(request);
        return await connection.EndAsync();
    }
}
