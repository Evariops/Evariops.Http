using System.Buffers;
using System.Buffers.Binary;
using System.Net;
using System.Text;
using Grpc.Core;
using Grpc.Net.Client;

namespace Evariops.Http.Tests.Server;

public sealed class GrpcOnRingsTests() : GrpcTests(HttpTransport.Rings);

public sealed class GrpcOnSocketsTests() : GrpcTests(HttpTransport.Sockets);

/// <summary>gRPC is requests of HTTP/2 whose messages have a length before them, and whose status comes behind: asked here by .NET's own client.</summary>
public abstract class GrpcTests : IAsyncDisposable
{
    private static readonly Marshaller<string> s_text = Marshallers.Create(Encoding.UTF8.GetBytes, Encoding.UTF8.GetString);

    private readonly HttpServer _server;
    private readonly GrpcChannel _channel;

    protected GrpcTests(HttpTransport transport)
    {
        Assert.SkipUnless(transport != HttpTransport.Rings || Here.HasRings, "io_uring is not available here.");
        _server = new HttpServer(new Router()
            .Map(Verb.Post, "/test.Echo/{*rest}", static exchange => Encoding.ASCII.GetString(exchange.Request.Rest) switch
            {
                "Fail" => Fail(exchange),
                _ => Echo(exchange),
            }), new HttpServerOptions { Transport = transport }).Listen(new IPEndPoint(IPAddress.Loopback, 0)); // where HTTP/1.1 is served too
        _server.Start();
        _channel = GrpcChannel.ForAddress($"http://{_server.Addresses[0]}");
    }

    public async ValueTask DisposeAsync()
    {
        GC.SuppressFinalize(this);
        _channel.Dispose();
        await _server.DisposeAsync();
    }

    // ---- The service -------------------------------------------------------------------------------------------

    /// <summary>Each message goes back as it comes, twice for one that ends with an exclamation mark.</summary>
    private static async ValueTask Echo(Exchange exchange)
    {
        exchange.Response.Start("application/grpc"u8, -1);
        await exchange.Response.FlushAsync();
        var held = new ArrayBufferWriter<byte>();
        while (await exchange.Request.ReadAsync() is { IsEmpty: false } piece)
        {
            foreach (ReadOnlyMemory<byte> one in piece)
                held.Write(one.Span);
            while (held.WrittenCount >= 5 && BinaryPrimitives.ReadInt32BigEndian(held.WrittenSpan[1..]) is var length && held.WrittenCount >= 5 + length)
            {
                byte[] message = held.WrittenSpan[..(5 + length)].ToArray(), rest = held.WrittenSpan[(5 + length)..].ToArray();
                held.ResetWrittenCount();
                held.Write(rest);
                for (int times = message[^1] == '!' ? 2 : 1; times > 0; times--)
                    await exchange.Response.WriteAsync(new ReadOnlySequence<byte>(message));
            }
        }

        exchange.Response.AddTrailer("grpc-status"u8, "0"u8);
    }

    /// <summary>A status without a message goes with the head.</summary>
    private static ValueTask Fail(Exchange exchange)
    {
        exchange.Response.AddHeader("grpc-status"u8, "5"u8);
        exchange.Response.AddHeader("grpc-message"u8, "no such thing"u8);
        exchange.Respond("application/grpc"u8, default(ReadOnlySpan<byte>));
        return default;
    }

    // ---- The client --------------------------------------------------------------------------------------------

    private CallInvoker Invoker => _channel.CreateCallInvoker();

    private static CallOptions Options => new(deadline: DateTime.UtcNow.AddSeconds(20), cancellationToken: TestContext.Current.CancellationToken);

    private static Method<string, string> Method(MethodType type, string name = "Echo") => new(type, "test.Echo", name, s_text, s_text);

    [Theory]
    [InlineData("hello")]
    [InlineData("")]
    public async Task One_message_each_way(string text)
    {
        using AsyncUnaryCall<string> call = Invoker.AsyncUnaryCall(Method(MethodType.Unary), null, Options, text);
        Assert.Equal(text, await call);
        Assert.Equal(StatusCode.OK, call.GetStatus().StatusCode);
    }

    [Fact]
    public async Task A_large_message()
    {
        string text = new('x', 3_000_000);
        using AsyncUnaryCall<string> call = Invoker.AsyncUnaryCall(Method(MethodType.Unary), null, Options, text);
        Assert.True(text == await call);
    }

    [Fact]
    public async Task Several_messages_from_the_server()
    {
        using AsyncServerStreamingCall<string> call = Invoker.AsyncServerStreamingCall(Method(MethodType.ServerStreaming), null, Options, "twice!");
        var got = new List<string>();
        await foreach (string message in call.ResponseStream.ReadAllAsync(TestContext.Current.CancellationToken))
            got.Add(message);
        Assert.Equal(["twice!", "twice!"], got);
    }

    /// <summary>Each answer comes before the next question is asked: nothing waits for the end.</summary>
    [Fact]
    public async Task Messages_both_ways_at_once()
    {
        using AsyncDuplexStreamingCall<string, string> call = Invoker.AsyncDuplexStreamingCall(Method(MethodType.DuplexStreaming), null, Options);
        for (int i = 0; i < 50; i++)
        {
            await call.RequestStream.WriteAsync($"message {i}", TestContext.Current.CancellationToken);
            Assert.True(await call.ResponseStream.MoveNext(TestContext.Current.CancellationToken));
            Assert.Equal($"message {i}", call.ResponseStream.Current);
        }

        await call.RequestStream.CompleteAsync();
        Assert.False(await call.ResponseStream.MoveNext(TestContext.Current.CancellationToken));
        Assert.Equal(StatusCode.OK, call.GetStatus().StatusCode);
    }

    [Fact]
    public async Task A_call_that_fails_says_why()
    {
        using AsyncUnaryCall<string> call = Invoker.AsyncUnaryCall(Method(MethodType.Unary, "Fail"), null, Options, "?");
        RpcException failure = await Assert.ThrowsAsync<RpcException>(async () => await call);
        Assert.Equal((StatusCode.NotFound, "no such thing"), (failure.StatusCode, failure.Status.Detail));
    }

    [Fact]
    public async Task Hundreds_of_calls_at_once()
    {
        string[] answers = await Task.WhenAll(Enumerable.Range(0, 400).Select(async i =>
        {
            using AsyncUnaryCall<string> call = Invoker.AsyncUnaryCall(Method(MethodType.Unary), null, Options, $"{i}");
            return await call;
        }));
        Assert.Equal(Enumerable.Range(0, 400).Select(static i => $"{i}"), answers);
    }
}
