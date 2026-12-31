using System.Net;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using Evariops.Http;

namespace WebServer.Tests;

/// <summary>The application asked as its clients do, through all of HTTP, without a port nor a network: that is what <see cref="HttpServer.CreateClient"/> gives.</summary>
public sealed class ApplicationTests : IAsyncDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("evariops-sample-");
    private readonly HttpServer _app;
    private readonly HttpClient _client;

    public ApplicationTests()
    {
        File.WriteAllText(Path.Combine(_directory.FullName, "cat.txt"), "meow");
        _app = new HttpServer().MapApplication(_directory.FullName, _directory.CreateSubdirectory("uploads").FullName);
        _client = _app.CreateClient();
    }

    private static CancellationToken Cancelled => TestContext.Current.CancellationToken;

    public async ValueTask DisposeAsync()
    {
        _client.Dispose();
        await _app.DisposeAsync();
        _directory.Delete(recursive: true);
    }

    private async Task<string> SaidWrongAsync(string path)
    {
        using HttpResponseMessage response = await _client.GetAsync(path, Cancelled);
        Assert.Equal((HttpStatusCode.BadRequest, "application/problem+json"), (response.StatusCode, response.Content.Headers.ContentType?.MediaType));
        return await response.Content.ReadAsStringAsync(Cancelled);
    }

    [Fact]
    public async Task Handlers_say_what_they_need()
    {
        Assert.Equal("Hello!", await _client.GetStringAsync("/hello", Cancelled));
        Assert.Equal("Hello, Ada!", await _client.GetStringAsync("/hello/Ada", Cancelled));
        Assert.Equal("42", await _client.GetStringAsync("/add?a=41", Cancelled));
        Assert.Contains("'a': a whole number", await SaidWrongAsync("/add?a=many"));
        using HttpResponseMessage shouted = await _client.PostAsync("/shout", new StringContent("été"), Cancelled);
        Assert.Equal("ÉTÉ", await shouted.Content.ReadAsStringAsync(Cancelled));
    }

    private sealed record NoteRead(int Id, string Text, DateTimeOffset WrittenAt);

    [Fact]
    public async Task Notes_are_kept_changed_and_removed()
    {
        using HttpResponseMessage made = await _client.PostAsJsonAsync("/notes", new { text = "Buy milk" }, Cancelled);
        Assert.Equal((HttpStatusCode.Created, "/notes/1"), (made.StatusCode, made.Headers.Location?.ToString()));
        (await _client.PostAsJsonAsync("/notes", new { text = "Call Grace" }, Cancelled)).Dispose();
        Assert.Equal(["Call Grace", "Buy milk"], (await _client.GetFromJsonAsync<NoteRead[]>("/notes?order=newest", Cancelled))!.Select(static n => n.Text));
        Assert.Equal(1, Assert.Single((await _client.GetFromJsonAsync<NoteRead[]>("/notes?contains=MILK", Cancelled))!).Id);

        using HttpResponseMessage changed = await _client.PutAsJsonAsync("/notes/1", new { text = "Buy oat milk" }, Cancelled);
        Assert.Equal("Buy oat milk", (await changed.Content.ReadFromJsonAsync<NoteRead>(Cancelled))?.Text);
        using HttpResponseMessage empty = await _client.PutAsJsonAsync("/notes/1", new { text = " " }, Cancelled), none = await _client.PutAsJsonAsync("/notes/9", new { text = "a" }, Cancelled);
        Assert.Equal((HttpStatusCode.UnprocessableContent, HttpStatusCode.NotFound), (empty.StatusCode, none.StatusCode));

        using HttpResponseMessage removed = await _client.DeleteAsync("/notes/1", Cancelled), gone = await _client.GetAsync("/notes/1", Cancelled);
        Assert.Equal((HttpStatusCode.NoContent, HttpStatusCode.NotFound), (removed.StatusCode, gone.StatusCode));
        Assert.Contains("one of Oldest, Newest", await SaidWrongAsync("/notes?order=best"));
    }

    /// <summary>The client keeps cookies, as a browser does.</summary>
    [Fact]
    public async Task A_session_lasts_until_it_is_ended()
    {
        using HttpResponseMessage before = await _client.GetAsync("/session", Cancelled);
        Assert.Equal(HttpStatusCode.Unauthorized, before.StatusCode);
        (await _client.PostAsync("/session?name=Ada", null, Cancelled)).EnsureSuccessStatusCode().Dispose();
        Assert.Equal("Hello, Ada!", await _client.GetStringAsync("/session", Cancelled));
        using var french = new HttpRequestMessage(HttpMethod.Get, "/session") { Headers = { { "Accept-Language", "fr-FR" } } };
        using HttpResponseMessage bonjour = await _client.SendAsync(french, Cancelled);
        Assert.Equal("Bonjour, Ada !", await bonjour.Content.ReadAsStringAsync(Cancelled));
        (await _client.DeleteAsync("/session", Cancelled)).EnsureSuccessStatusCode().Dispose();
        using HttpResponseMessage after = await _client.GetAsync("/session", Cancelled);
        Assert.Equal(HttpStatusCode.Unauthorized, after.StatusCode);
    }

    [Fact]
    public async Task What_is_sent_comes_back()
    {
        byte[] bytes = RandomNumberGenerator.GetBytes(1_000_000);
        using HttpResponseMessage made = await _client.PostAsync("/uploads", new ByteArrayContent(bytes), Cancelled);
        using HttpResponseMessage back = await _client.GetAsync($"{made.Headers.Location}?name=été.bin", Cancelled);
        Assert.Equal(bytes, await back.Content.ReadAsByteArrayAsync(Cancelled));
        Assert.Equal("été.bin", back.Content.Headers.ContentDisposition?.FileNameStar);
        using HttpResponseMessage digest = await _client.PostAsync("/uploads/digest", new ByteArrayContent(bytes), Cancelled);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(bytes)), await digest.Content.ReadAsStringAsync(Cancelled));
        Assert.Equal("meow", await _client.GetStringAsync("/files/cat.txt", Cancelled));
    }

    [Fact]
    public async Task Pages_encode_what_a_client_says()
    {
        (await _client.PostAsync("/session?name=" + Uri.EscapeDataString("<b>Ada</b>"), null, Cancelled)).Dispose();
        Assert.Contains("<h1>Hello, &lt;b&gt;Ada&lt;/b&gt;</h1>", await _client.GetStringAsync("/", Cancelled));
        using HttpResponseMessage none = await _client.GetAsync("/<script>", Cancelled), moved = await _client.GetAsync("/old", Cancelled);
        Assert.Equal((HttpStatusCode.NotFound, "text/html"), (none.StatusCode, none.Content.Headers.ContentType?.MediaType));
        Assert.Contains("&lt;script&gt;", await none.Content.ReadAsStringAsync(Cancelled));
        Assert.Equal((HttpStatusCode.PermanentRedirect, "/"), (moved.StatusCode, moved.Headers.Location?.ToString()));
    }

    [Fact]
    public async Task Events_leave_one_by_one_and_a_WebSocket_answers()
    {
        Assert.Equal("data: 1\n\ndata: 0\n\n", await _client.GetStringAsync("/live/countdown?from=1", Cancelled));
        using var socket = new ClientWebSocket();
        await socket.ConnectAsync(new Uri("ws://localhost/live/echo"), _client, Cancelled);
        await socket.SendAsync("hello"u8.ToArray(), WebSocketMessageType.Text, endOfMessage: true, Cancelled);
        var into = new byte[100];
        Assert.Equal("hello", Encoding.UTF8.GetString(into, 0, (await socket.ReceiveAsync(into, Cancelled)).Count));
        using HttpResponseMessage plain = await _client.GetAsync("/live/echo", Cancelled);
        Assert.Equal(HttpStatusCode.UpgradeRequired, plain.StatusCode);
    }
}
