using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Evariops.Http.SourceGeneration.Tests;

/// <summary>What is of a request stays with its handler: every way out that there is, and what a handler does all day, of which nothing is said.</summary>
public sealed class RequestAnalyzerTests
{
    private static readonly CSharpCompilation s_nothing = CSharpCompilation.Create("App",
        references: ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Where(static p => Path.GetFileName(p).StartsWith("System.", StringComparison.Ordinal) || Path.GetFileName(p) is "mscorlib.dll" or "netstandard.dll")
            .Append(typeof(Router).Assembly.Location).Append(typeof(Evariops.Formats.SimdJson.SimdJsonParser).Assembly.Location).Select(static p => MetadataReference.CreateFromFile(p)),
        options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

    private static CancellationToken Cancelled => TestContext.Current.CancellationToken;

    private const string Beginning = """
        using System;
        using System.Collections.Generic;
        using System.IO;
        using System.Linq;
        using System.Threading;
        using System.Threading.Tasks;
        using Evariops.Http;
        using Evariops.Http.WebSockets;

        public static class Helpers
        {
            public static async Task Slowly(Exchange x) { await Task.Yield(); x.Response.Text("a"); }
            public static async ValueTask<string> Read(HttpRequest request) { await request.ReadWholeAsync(); return request.Body.Length.ToString(); }
            public static void Quickly(Exchange x) => x.Response.Text("a");
            public static void Anything(object any) { }
            public static void Any<T>(T any) { }
        }


        """;

    /// <summary>What is said of some members of a type, each by its rule and the text that it is about.</summary>
    private static async Task<string[]> SaidOfAsync(string members, string around = "public static class App")
    {
        CSharpCompilation app = s_nothing.AddSyntaxTrees(CSharpSyntaxTree.ParseText($"{Beginning}{around}\n{{\n{members}\n}}\n", CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.CSharp14), path: "App.cs", cancellationToken: Cancelled));
        Assert.DoesNotContain(app.GetDiagnostics(Cancelled), static d => d.Severity == DiagnosticSeverity.Error);
        ImmutableArray<Diagnostic> said = await app.WithAnalyzers([new RequestAnalyzer()]).GetAnalyzerDiagnosticsAsync(Cancelled);
        string text = app.SyntaxTrees[0].ToString();
        return [.. said.OrderBy(static d => d.Location.SourceSpan.Start).Select(d => $"{d.Id} {text.Substring(d.Location.SourceSpan.Start, d.Location.SourceSpan.Length)}")];
    }

    /// <summary>The same of what a handler does.</summary>
    private static Task<string[]> SaidOfHandlerAsync(string body) => SaidOfAsync($"public static void Map(HttpServer app) => app.MapPost(\"/\", async x =>\n{{\nawait Task.Yield();\n{body}\n}});");

    // ---- Ways out ---------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("private static Exchange s_kept;", "EVHTTP007 s_kept")]
    [InlineData("private static Exchange? s_kept;", "EVHTTP007 s_kept")]
    [InlineData("private static HttpRequest s_request; private static HttpResponse s_response;", "EVHTTP007 s_request", "EVHTTP007 s_response")]
    [InlineData("private static WebSocketLink? s_socket;", "EVHTTP007 s_socket")]
    [InlineData("private static readonly List<Exchange>? s_all;", "EVHTTP007 s_all")]
    [InlineData("private static Exchange[]? s_all;", "EVHTTP007 s_all")]
    [InlineData("private static Dictionary<string, List<WebSocketLink>>? s_rooms;", "EVHTTP007 s_rooms")]
    [InlineData("private static (int, Exchange) s_pair;", "EVHTTP007 s_pair")]
    [InlineData("public static Exchange Kept { get; set; }", "EVHTTP007 Kept")]
    [InlineData("private struct Held { public Exchange X; }", "EVHTTP007 X")]
    [InlineData("private sealed class Held(Exchange x) { public void Use() => x.Response.Text(\"a\"); }", "EVHTTP007 x")]
    [InlineData("private sealed record Held(Exchange X);", "EVHTTP007 X")]
    [InlineData("public static IEnumerable<int> Go(Exchange x) { yield return x.Response.Status; }", "EVHTTP007 x")]
    [InlineData("public static async IAsyncEnumerable<int> Go(Exchange x) { await Task.Yield(); yield return x.Response.Status; }", "EVHTTP007 x")]
    [InlineData("public static async void Go(Exchange x) { await Task.Yield(); x.Response.Text(\"a\"); }", "EVHTTP008 Go")]
    [InlineData("public static readonly Action<Exchange> Go = async x => { await Task.Yield(); };", "EVHTTP008 async x => { await Task.Yield(); }")]
    // These have none that lasts
    [InlineData("private static Handler? s_handler; private static Action<Exchange>? s_action; private static Func<Exchange, Task>? s_later;")]
    [InlineData("private ref struct Held { public Exchange X; }")]
    [InlineData("private ref struct Held(Exchange x) { public void Use() => x.Response.Text(\"a\"); }")]
    [InlineData("public static Exchange Same(Exchange x) => x;")]
    [InlineData("public static HttpRequest Of(Exchange x) => x.Request;")]
    public async Task What_outlasts_a_handler_has_none(string members, params string[] said) => Assert.Equal(said, await SaidOfAsync(members));

    [Theory]
    // A lambda that has it
    [InlineData("_ = Task.Run(() => x.Response.Text(\"a\"));", "EVHTTP007 x")]
    [InlineData("await Task.Run(() => Helpers.Quickly(x));", "EVHTTP007 x")]
    [InlineData("var response = x.Response; ThreadPool.QueueUserWorkItem(_ => response.AddHeader(\"a\", \"b\"));", "EVHTTP007 response")]
    [InlineData("foreach (string name in new[] { \"a\" }.Where(n => x.Request.TryGetHeader(\"a\"u8, out _))) { }", "EVHTTP007 x")]
    [InlineData("using WebSocketLink? socket = x.AcceptWebSocket(); new Timer(_ => socket?.Dispose());", "EVHTTP007 socket")]
    [InlineData("void Say() => x.Response.Text(\"a\"); _ = Task.Run(Say);", "EVHTTP007 Say")]
    [InlineData("void Say() => x.Response.Text(\"a\"); Action later = Say; later();", "EVHTTP007 Say")]
    [InlineData("Func<string, CancellationToken, Task>? later = null; Action<string> say = x.Response.Text; say(\"a\");", "EVHTTP007 x.Response.Text")]
    // Something that may hold it
    [InlineData("Helpers.Anything(x);", "EVHTTP007 x")]
    [InlineData("object kept = x.Request;", "EVHTTP007 x.Request")]
    [InlineData("dynamic kept = x;", "EVHTTP007 x")]
    [InlineData("Helpers.Any(x);", "EVHTTP007 Helpers.Any(x)")]
    [InlineData("ThreadPool.QueueUserWorkItem(Helpers.Quickly, x, preferLocal: false);", "EVHTTP007 ThreadPool.QueueUserWorkItem(Helpers.Quickly, x, preferLocal: false)")]
    [InlineData("var all = new[] { x };", "EVHTTP007 new[] { x }")]
    [InlineData("var all = new List<Exchange>();", "EVHTTP007 new List<Exchange>()")]
    [InlineData("var one = new { x };", "EVHTTP007 new { x }")]
    // A call that nobody waits for
    [InlineData("_ = Helpers.Slowly(x);", "EVHTTP008 Helpers.Slowly(x)")]
    [InlineData("Task slow = Helpers.Slowly(x); await slow;", "EVHTTP008 Helpers.Slowly(x)")]
    [InlineData("await Task.WhenAll(Helpers.Slowly(x), Helpers.Slowly(x));", "EVHTTP008 Helpers.Slowly(x)", "EVHTTP008 Helpers.Slowly(x)")]
    [InlineData("await Task.WhenAny(x.Request.ReadWholeAsync().AsTask(), Task.Delay(1));", "EVHTTP008 x.Request.ReadWholeAsync()")]
    [InlineData("_ = x.Response.WriteAsync(\"a\");", "EVHTTP008 x.Response.WriteAsync(\"a\")")]
    [InlineData("_ = Helpers.Read(x.Request);", "EVHTTP008 Helpers.Read(x.Request)")]
    [InlineData("async Task Say() { await Task.Yield(); x.Response.Text(\"a\"); } _ = Say();", "EVHTTP008 Say()")]
    [InlineData("using WebSocketLink socket = x.AcceptWebSocket(); var waits = socket.WaitAsync();", "EVHTTP008 socket.WaitAsync()")]
    public async Task There_is_no_way_out_of_a_handler(string body, params string[] said) => Assert.Equal(said, await SaidOfHandlerAsync(body));

    // ---- What a handler does --------------------------------------------------------------------------------------

    [Theory]
    [InlineData("await Helpers.Slowly(x);")]
    [InlineData("await Helpers.Slowly(x).ConfigureAwait(false);")]
    [InlineData("x.Response.Text(await Helpers.Read(x.Request));")]
    [InlineData("await x.Request.ReadWholeAsync(); x.Response.Text(x.Request.Body);")]
    [InlineData("while (await x.Request.ReadAsync()) await x.Response.WriteAsync(x.Request.Body);")]
    [InlineData("await (x.IsHttps ? Helpers.Slowly(x) : Helpers.Slowly(x));")]
    [InlineData("await (x.Request.Verb switch { Verb.Get => Helpers.Slowly(x), _ => Task.CompletedTask });")]
    [InlineData("await x.Response.WriteAsync(\"a\").AsTask();")]
    [InlineData("var request = x.Request; var response = x.Response; response.Status = 201; Helpers.Quickly(x);")]
    [InlineData("(Exchange same, int one) = (x, 1); same.Response.Number(one);")]
    [InlineData("void Say(string text) => x.Response.Text(text); Say(\"a\");")]
    [InlineData("async Task Say() { await Task.Yield(); x.Response.Text(\"a\"); } await Say();")]
    [InlineData("static async Task Say(Exchange y) { await Task.Yield(); y.Response.Text(\"a\"); } await Say(x);")]
    [InlineData("Handler next = static y => { y.Response.Text(\"a\"); return default; }; await next(x);")]
    [InlineData("string text = (await Helpers.Read(x.Request)).Trim(); await Task.Run(() => text.Length); x.Response.Text(text);")]
    [InlineData("await Task.WhenAll(Task.Delay(1, x.ClientLeft), Task.Delay(1, x.ClientLeft));")]
    [InlineData("using WebSocketLink socket = x.AcceptWebSocket(); do while (socket.TryRead(out MessageKind kind, out ReadOnlySpan<byte> message)) socket.Write(kind, message); while (await socket.WaitAsync());")]
    [InlineData("await using var file = File.Create(\"a\"); await x.Request.CopyToAsync(file);")]
    public async Task Of_what_a_handler_does_nothing_is_said(string body) => Assert.Empty(await SaidOfHandlerAsync(body));

    /// <summary>A method that is given one gives its task back, for whoever called to wait.</summary>
    [Theory]
    [InlineData("public static Task Go(Exchange x) => Helpers.Slowly(x);")]
    [InlineData("public static ValueTask Go(Exchange x) { x.Response.Status = 201; return new ValueTask(Helpers.Slowly(x)); }")]
    [InlineData("public static void Map(HttpServer app) => app.MapGet(\"/\", x => x.Response.SendFileAsync(new System.IO.DirectoryInfo(\"/\"), \"a\")).MapGet(\"/b\", Helpers.Quickly).MapPost(\"/c\", async (int id, Exchange x) => { await Helpers.Slowly(x); return id; });")]
    [InlineData("public static Handler Around(Handler next) => async x => { x.Response.AddHeader(\"a\", \"b\"); await next(x); };")]
    [InlineData("public static HttpServer Build() => HttpServer.CreateBuilder().Configure(o => o.Served = (x, elapsed) => Console.WriteLine($\"{x.Client} {x.Response.Status}\")).Build();")]
    public async Task Nor_of_what_goes_between_methods(string members) => Assert.Empty(await SaidOfAsync(members));

    /// <summary>What the generator says of such a lambda is enough.</summary>
    [Fact]
    public async Task What_the_generator_says_is_not_said_twice() =>
        Assert.Empty(await SaidOfAsync("public static void Map(HttpServer app) => app.MapGet(\"/\", x => Helpers.Slowly(x));"));

    [Fact]
    public async Task It_says_what_to_do()
    {
        CSharpCompilation app = s_nothing.AddSyntaxTrees(CSharpSyntaxTree.ParseText(Beginning + "public static class App { public static void Map(HttpServer app) => app.MapGet(\"/\", x => { _ = Task.Run(() => x.Response.Text(\"a\")); _ = Helpers.Slowly(x); }); }", cancellationToken: Cancelled));
        Assert.Equal(
        [
            "'x' is of one request, and ends with its handler: a lambda that has it may be called later. Write a loop, or take what you need out of it first, a text or a value",
            "This call has 'x', and may go on when the request is over: await it where it is called, or take what you need out of it first, a text or a value",
        ], (await app.WithAnalyzers([new RequestAnalyzer()]).GetAnalyzerDiagnosticsAsync(Cancelled)).OrderBy(static d => d.Location.SourceSpan.Start).Select(static d => d.GetMessage(System.Globalization.CultureInfo.InvariantCulture)));
    }
}
