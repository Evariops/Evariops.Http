using System.Collections;
using System.Reflection;
using System.Text;
using Evariops.Http.Buffers;
using Evariops.Http.Tests.Http3;
using static Evariops.Http.Tests.Http2.FrameClient;

namespace Evariops.Http.Tests;

/// <summary>
/// An exchange serves one request after the other, and nothing of one may be there for the next, which may be somebody else's. Nobody has to think of what could be left: all that it has is looked at, on a connection that
/// has served and on a new one, and what differs is told by its name.
/// </summary>
public sealed class IsolationTests
{
    private readonly List<Dictionary<string, string>> _seen = [];

    private Router Router => new Router()
        .MapPost("/much/{of}/{it}", static async x =>
        {
            x.Request.MaxRequestBodySize = 5000;
            await x.Request.ReadWholeAsync();
            x.Request.TryGetHeader("cookie"u8, out _);
            _ = x.ClientLeft;
            x.Response.MayBeCompressed = false;
            x.Response.Status = 203;
            x.Response.AddHeader("x-mine", "1");
            x.Response.AddCookie("mine", "1");
            x.Response.Start("text/plain"u8, -1);
            await x.Response.WriteAsync("much"u8);
            x.Response.AddTrailer("x-mine"u8, "1"u8);
        })
        .Map(Verb.Head, "/head", static x =>
        {
            x.Response.Start("text/plain"u8, -1);
            x.Response.AddTrailer("x-mine"u8, "1"u8);
        })
        .MapGet("/twice", static x =>
        {
            x.Response.Text("once"u8);
            Assert.Throws<InvalidOperationException>(() => x.Response.Json(new User(1, new string('a', 1000))));
        })
        .MapGet("/looks", x =>
        {
            _seen.Add(Look(x.Core));
            x.Response.Text("looks"u8);
        });

    /// <summary>All the fields of an exchange, and of what it has of its own, by their names. Of memory that is used again, how much of it is.</summary>
    private static Dictionary<string, string> Look(ExchangeCore exchange)
    {
        var all = new Dictionary<string, string>();
        for (Type? type = exchange.GetType(); type != typeof(object); type = type.BaseType)
            LookInto(type!, exchange, type!.Name, all);
        return all;
    }

    private static void LookInto(Type type, object it, string path, Dictionary<string, string> all)
    {
        foreach (FieldInfo field in type.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
        {
            string name = $"{path}.{field.Name}";
            object? value = field.GetValue(it);
            if (value is PooledBuffer buffer)
                all[name] = buffer.Length == 0 ? "nothing" : $"{buffer.Length} bytes";
            else if (value is null)
                all[name] = "nothing";
            else if (field.FieldType.IsPrimitive || field.FieldType.IsEnum || value is string)
                all[name] = value.ToString()!;
            else if (field.FieldType.IsValueType && field.FieldType.Assembly == typeof(Exchange).Assembly)
                LookInto(field.FieldType, value, name, all);
            else
                all[name] = "something";
        }
    }

    private static readonly byte[] s_body = new byte[3000];

    private async Task Over1Async(params string[] before)
    {
        string text = string.Concat(before.Select(static b => b switch
        {
            "much" => "POST /much/a%20b/c?d=e HTTP/1.1\r\nHost: other\r\nCookie: a=1\r\nExpect: 100-continue\r\nTransfer-Encoding: chunked\r\n\r\n5\r\nabcde\r\n0\r\nx-t: 1\r\n\r\n",
            "head" => "HEAD /head HTTP/1.1\r\nHost: other\r\n\r\n",
            _ => $"GET /{b} HTTP/1.1\r\nHost: other\r\nAccept-Encoding: br\r\n\r\n",
        }));
        await EngineConnection.AnswerAsync(Router, text + "GET /looks HTTP/1.1\r\nHost: a\r\n\r\n");
    }

    private async Task Over2Async(params string[] before)
    {
        var connection = new EngineConnection(Router, isHttp2: true);
        await connection.SendAsync(Preface);
        int stream = 1;
        foreach (string b in before)
        {
            if (b == "given up")
            {
                await connection.SendAsync([.. Frame(Headers, EndHeaders, stream, [0x83, 0x86, .. Literal(":path", "/twice"), .. Literal(":authority", "other"), .. Literal("content-length", "5")]), .. Frame(RstStream, 0, stream, [0, 0, 0, 8])]);
                stream += 2;
                continue;
            }

            byte[] fields = [.. Literal(":method", b switch { "much" => "POST", "head" => "HEAD", _ => "GET" }), 0x86, .. Literal(":path", b == "much" ? "/much/a%20b/c?d=e" : "/" + b), .. Literal(":authority", "other"), .. Literal("cookie", "a=1"), .. Literal("cookie", "b=2"), .. Literal("accept-encoding", "br")];
            await connection.SendAsync(b == "much" ? [.. Frame(Headers, EndHeaders, stream, fields), .. Frame(Data, 0, stream, s_body), .. Frame(Headers, EndStream | EndHeaders, stream, Literal("x-t", "1"))] : Frame(Headers, EndStream | EndHeaders, stream, fields));
            stream += 2;
        }

        await connection.SendAsync(Get(9, "/looks")); // whatever came before
    }

    private async Task Over3Async(params string[] before)
    {
        var quic = new QuicInMemory(Router);
        foreach (string b in before)
        {
            byte[] head = Http3Client.Block([.. Http3Client.Request(b switch { "much" => "POST", "head" => "HEAD", _ => "GET" }, b == "much" ? "/much/a%20b/c?d=e" : "/" + b), Http3Client.Literal("cookie", "a=1"), Http3Client.Literal("cookie", "b=2"), Http3Client.Literal("accept-encoding", "br")]);
            await (await (b == "much" ? quic.AskAsync(head, Http3Client.Frame(Http3Client.Data, s_body), Http3Client.Block(Http3Client.Literal("x-t", "1"))) : quic.AskAsync(head))).AnswerAsync();
        }

        await (await quic.AskAsync(Http3Client.Get("/looks"))).AnswerAsync();
    }

    /// <summary>What a connection has whatever its requests are: that the response before has still to leave, and who has it leave, and the number of the request that it serves, with what is made of that for its handler; what it takes to
    /// wait for a handler and to leave something in the lane, which is made once; and what the memory of a head takes, that is of a request of any connection before.</summary>
    private static readonly string[] s_ofConnections = ["Http1Connection._cameBefore", "Http1Connection._hasServedOthers", "Http1Connection._unflushed", "Http1Connection._isShared", "Http1Connection._servedBy", "Http1Connection._lane", "Http1Connection._turns", "StreamExchange._goesOn", "Http2Stream._kept", "Http3Stream._kept", "Http3Stream._turn.Cost", "ExchangeCore.<Number>k__BackingField", "ExchangeCore._request._exchange._number", "ExchangeCore._response._exchange._number"];

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task Nothing_of_a_request_is_there_for_the_next(int version)
    {
        Func<string[], Task> ask = version == 1 ? Over1Async : version == 2 ? Over2Async : Over3Async;
        await ask([]);
        string[][] befores = [["much"], ["head"], ["twice"], ["much", "head", "twice"], .. version == 2 ? (string[][])[["given up"]] : []];
        foreach (string[] before in befores)
            await ask(before);
        Assert.Equal(1 + befores.Length, _seen.Count);
        string[] left = [.. _seen.Skip(1).SelectMany((seen, i) => seen.Where(f => f.Value != _seen[0][f.Key] && !s_ofConnections.Contains(f.Key)).Select(f => $"{string.Join('+', befores[i])}: {f.Key} is {f.Value}, and not {_seen[0][f.Key]}"))];
        Assert.True(left.Length == 0, string.Join('\n', left));
    }
}
