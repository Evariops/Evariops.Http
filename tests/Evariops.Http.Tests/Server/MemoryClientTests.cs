using System.Net;
using System.Net.WebSockets;
using System.Text;
using Evariops.Http.WebSockets;

namespace Evariops.Http.Tests.Server;

/// <summary>The client that a server gives to the tests of an application, which has neither a port nor a network.</summary>
public sealed class MemoryClientTests : IAsyncDisposable
{
    private readonly Logbook _book = new();
    private readonly HttpServer _app;
    private readonly HttpClient _client;
    private readonly TaskCompletionSource _waits = new(TaskCreationOptions.RunContinuationsAsynchronously), _left = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public MemoryClientTests()
    {
        _app = HttpServer.CreateBuilder().UseLogger(_book).Configure(static o => o.Limits.MaxRequestBodySize = 1000).Build()
            .MapGet("/users/{id}", (int id) => id == 1 ? new User(1, "Ada") : null)
            .MapPost("/users", (User user) => Reply.Created($"/users/{user.Id}", user))
            .MapGet("/version", x => x.Response.Text($"{x.Version} {x.Client?.Address} {Encoding.ASCII.GetString(x.Request.Authority)}"))
            .MapPost("/login", static x => x.Response.AddCookie("session", "s 1"))
            .MapGet("/me", ([FromCookie] string? session) => session ?? "nobody")
            .MapPost("/logout", static x => x.Response.DeleteCookie("session"))
            .MapGet("/old", () => Reply.Redirect("/new"))
            .MapGet("/fails", string () => throw new InvalidOperationException("on purpose"))
            .MapGet("/large", () => new byte[3_000_000])
            .MapGet("/waits", async x =>
            {
                try
                {
                    _waits.TrySetResult();
                    await Task.Delay(Timeout.Infinite, x.ClientLeft);
                }
                finally
                {
                    _left.TrySetResult();
                }
            })
            .MapGet("/ws", static async x =>
            {
                using WebSocketLink socket = x.AcceptWebSocket();
                do
                {
                    while (socket.TryRead(out MessageKind kind, out ReadOnlySpan<byte> message))
                        socket.Write(kind, message);
                }
                while (await socket.WaitAsync());
            });
        _client = _app.CreateClient();
    }

    private static CancellationToken Cancelled => TestContext.Current.CancellationToken;

    public async ValueTask DisposeAsync()
    {
        _client.Dispose();
        await _app.DisposeAsync();
    }

    [Fact]
    public async Task The_routes_are_asked_as_from_elsewhere()
    {
        Assert.Equal("""{"id":1,"name":"Ada","friend":null}""", await _client.GetStringAsync("/users/1", Cancelled));
        using HttpResponseMessage none = await _client.GetAsync("/users/2", Cancelled), wrong = await _client.GetAsync("/users/x", Cancelled), unknown = await _client.GetAsync("/none", Cancelled);
        Assert.Equal((HttpStatusCode.NotFound, HttpStatusCode.BadRequest, HttpStatusCode.NotFound), (none.StatusCode, wrong.StatusCode, unknown.StatusCode));
        using var grace = new StringContent("""{"id":7,"name":"Grace"}""", System.Text.Encoding.UTF8, "application/json");
        using HttpResponseMessage made = await _client.PostAsync("/users", grace, Cancelled);
        Assert.Equal((HttpStatusCode.Created, "/users/7"), (made.StatusCode, made.Headers.Location?.ToString()));
        Assert.Equal(3_000_000, (await _client.GetByteArrayAsync("/large", Cancelled)).Length);
        Assert.Empty(_app.Addresses); // it never listened
    }

    [Fact]
    public async Task It_speaks_the_version_that_it_is_told()
    {
        Assert.Equal("1.1 127.0.0.1 localhost", await _client.GetStringAsync("/version", Cancelled));
        using var request = new HttpRequestMessage(HttpMethod.Get, "/version") { Version = HttpVersion.Version20, VersionPolicy = HttpVersionPolicy.RequestVersionExact };
        using HttpResponseMessage response = await _client.SendAsync(request, Cancelled);
        Assert.Equal("2.0 127.0.0.1 localhost", await response.Content.ReadAsStringAsync(Cancelled));
    }

    /// <summary>Those that are for TLS alone too, which a browser takes from this machine in clear.</summary>
    [Fact]
    public async Task It_keeps_cookies_and_each_client_has_its_own()
    {
        Assert.Equal("nobody", await _client.GetStringAsync("/me", Cancelled));
        (await _client.PostAsync("/login", null, Cancelled)).Dispose();
        Assert.Equal("s 1", await _client.GetStringAsync("/me", Cancelled));
        using (HttpClient other = _app.CreateClient())
            Assert.Equal("nobody", await other.GetStringAsync("/me", Cancelled));
        (await _client.PostAsync("/logout", null, Cancelled)).Dispose();
        Assert.Equal("nobody", await _client.GetStringAsync("/me", Cancelled));
    }

    [Fact]
    public async Task A_redirection_is_seen_and_not_followed()
    {
        using HttpResponseMessage response = await _client.GetAsync("/old", Cancelled);
        Assert.Equal((HttpStatusCode.Found, "/new"), (response.StatusCode, response.Headers.Location?.ToString()));
    }

    /// <summary>What the server is told, and what it tells, are as elsewhere.</summary>
    [Fact]
    public async Task The_options_of_the_server_are_its_own_here_too()
    {
        using HttpResponseMessage failed = await _client.GetAsync("/fails", Cancelled), large = await _client.PostAsync("/users", new StringContent(new string(' ', 1001), Encoding.UTF8, "application/json"), Cancelled);
        Assert.Equal((HttpStatusCode.InternalServerError, HttpStatusCode.RequestEntityTooLarge), (failed.StatusCode, large.StatusCode));
        Assert.Equal("on purpose", Assert.Single(_book.Failures).Exception?.Message);
        Assert.Equal("""{"id":1,"name":"Ada","friend":null}""", await _client.GetStringAsync("/users/1", Cancelled));
    }

    [Fact]
    public async Task A_client_that_gives_up_has_left()
    {
        using var enough = CancellationTokenSource.CreateLinkedTokenSource(Cancelled);
        Task<string> asked = _client.GetStringAsync("/waits", enough.Token);
        await _waits.Task.WaitAsync(TimeSpan.FromSeconds(5), Cancelled); // or nobody would be there to be left
        await enough.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => asked);
        await _left.Task.WaitAsync(TimeSpan.FromSeconds(5), Cancelled);
        Assert.Empty(_book.Failures);
    }

    [Fact]
    public async Task Many_ask_at_once()
    {
        string[] answers = await Task.WhenAll(Enumerable.Range(0, 200).Select(_ => _client.GetStringAsync("/users/1", Cancelled)));
        Assert.Single(answers.Distinct());
    }

    [Fact]
    public async Task A_WebSocket_goes_by_it()
    {
        using var socket = new ClientWebSocket();
        await socket.ConnectAsync(new Uri("ws://localhost/ws"), _client, Cancelled);
        await socket.SendAsync("hello"u8.ToArray(), WebSocketMessageType.Text, endOfMessage: true, Cancelled);
        var into = new byte[100];
        WebSocketReceiveResult got = await socket.ReceiveAsync(into, Cancelled);
        Assert.Equal("hello", Encoding.UTF8.GetString(into, 0, got.Count));
        await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, null, Cancelled);
    }
}
