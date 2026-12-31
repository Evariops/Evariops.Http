using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Evariops.Http.SourceGeneration.Tests;

/// <summary>What the generator says of the handlers that it cannot write, where, and that all that it writes is C#.</summary>
public sealed class RouteGeneratorTests
{
    private static readonly CSharpParseOptions s_options = CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.CSharp14)
        .WithFeatures([new("InterceptorsNamespaces", "Evariops.Http.Generated")]);

    private static readonly CSharpCompilation s_nothing = CSharpCompilation.Create("App",
        references: ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Where(static p => Path.GetFileName(p).StartsWith("System.", StringComparison.Ordinal) || Path.GetFileName(p) is "mscorlib.dll" or "netstandard.dll")
            .Append(typeof(Router).Assembly.Location).Append(typeof(Evariops.Formats.SimdJson.SimdJsonParser).Assembly.Location).Select(static p => MetadataReference.CreateFromFile(p)),
        options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

    private static CancellationToken Cancelled => TestContext.Current.CancellationToken;

    private const string Beginning = """
        using System;
        using System.IO;
        using System.Threading;
        using System.Threading.Tasks;
        using Evariops.Formats.SimdJson;
        using Evariops.Http;
        using Evariops.Http.WebSockets;

        // Its own generator has not run: the attribute is all that ours sees of such a type
        [SimdJsonSerializable] public sealed partial class User;

        public sealed class Written : ISimdJsonSerializable<Written>
        {
            public static bool TryReadJson(ref SimdJsonReader reader, out Written? value) { value = null; return false; }
            public static void WriteJson(ref SimdJsonWriter writer, Written? value) { }
        }

        public static class App
        {
            private sealed class Hidden : IParsable<Hidden>
            {
                public static Hidden Parse(string s, IFormatProvider? p) => new();
                public static bool TryParse(string? s, IFormatProvider? p, out Hidden value) { value = new(); return true; }
            }

            private static Task Slowly(Exchange x) => Task.Delay(1);
            private static Task<string> SlowText(Exchange x) => Task.FromResult("");
            private static bool Tries(Exchange x) => true;
            private static string Sure(int id) => "";
            private static string? Perhaps(int id) => null;
            private static Task<string> SureLater(int id) => Task.FromResult("");
            private static ValueTask<string?> PerhapsLater(int id) => default;
            private static Task<Reply<string>> ReplyLater(int id) => Task.FromResult(Reply.Ok(""));
            private static Task<Reply<string?>> PerhapsReplyLater(int id) => Task.FromResult(Reply.Ok(Perhaps(id)));
        #nullable disable
            private static string Unknown(int id) => null;
            private static Task<string> UnknownLater(int id) => null;
            public static string UnknownField;
        #nullable restore
            private static string Takes(in int id, params string[] names) => "";

            public static void Map<TAny>(HttpServer app, Delegate any, Func<int, string> named, string path) where TAny : IParsable<TAny>
            {
                
        """;

    private static CSharpCompilation Compile(string call) => s_nothing.AddSyntaxTrees(CSharpSyntaxTree.ParseText(Beginning.TrimEnd(' ') + "        " + call + "\n    }\n}\n", s_options, path: "App.cs"));

    /// <summary>What is said of a call: the rules, and the text that each is about.</summary>
    private static string[] SaidOf(string call)
    {
        CSharpCompilation app = Compile(call);
        Assert.DoesNotContain(app.GetDiagnostics(Cancelled), static d => d.Severity >= DiagnosticSeverity.Warning);
        CSharpGeneratorDriver.Create([new RouteGenerator().AsSourceGenerator()], parseOptions: s_options).RunGeneratorsAndUpdateCompilation(app, out Compilation built, out var said, Cancelled);
        Assert.DoesNotContain(built.GetDiagnostics(Cancelled), static d => d.Severity >= DiagnosticSeverity.Warning);
        Assert.Equal(built.SyntaxTrees.Count() == 2, !said.Any(static d => d.Severity == DiagnosticSeverity.Error) && call.Contains("written", StringComparison.Ordinal));
        string text = app.SyntaxTrees[0].ToString();
        return [.. said.Select(d => $"{d.Id} {text.Substring(d.Location.SourceSpan.Start, d.Location.SourceSpan.Length)}")];
    }

    // ---- What it cannot do ------------------------------------------------------------------------------------

    [Theory]
    // A parameter that no text can be
    [InlineData("""app.MapGet("/", (Stream body) => "a");""", "EVHTTP001 Stream body")]
    [InlineData("""app.MapGet("/", (object any) => "a");""", "EVHTTP001 object any")]
    [InlineData("""app.MapGet("/", (byte[] bytes) => "a");""", "EVHTTP001 byte[] bytes")]
    [InlineData("""app.MapGet("/", (Random[] any) => "a");""", "EVHTTP001 Random[] any")]
    [InlineData("""app.MapGet("/", (int?[] ids) => "a");""", "EVHTTP001 int?[] ids")]
    [InlineData("""app.MapGet("/", (int[][] ids) => "a");""", "EVHTTP001 int[][] ids")]
    [InlineData("""app.MapGet("/{ids}", (int[] ids) => "a");""", "EVHTTP001 int[] ids")] // the path has one
    [InlineData("""app.MapGet("/", (int id, Uri? to, Random r) => "a");""", "EVHTTP001 Uri? to", "EVHTTP001 Random r")]
    // One that generated code cannot name
    [InlineData("""app.MapGet("/", (Hidden hidden) => "a");""", "EVHTTP001 Hidden hidden")]
    [InlineData("""app.MapGet("/", (TAny any) => "a");""", "EVHTTP001 TAny any")]
    [InlineData("""app.MapGet("/", (ref int id) => "a");""", "EVHTTP001 ref int id")]
    [InlineData("""app.MapGet("/", Takes);""", "EVHTTP001 in int id", "EVHTTP001 params string[] names")]
    // A body, which a request has one of, if it is no GET
    [InlineData("""app.MapGet("/", (User user) => "a");""", "EVHTTP001 User user")]
    [InlineData("""app.MapPost("/", (User one, Written other) => "a");""", "EVHTTP001 Written other")]
    [InlineData("""app.MapPost("/", (System.Collections.Generic.List<User> users) => "a");""", "EVHTTP001 System.Collections.Generic.List<User> users")]
    [InlineData("""app.MapPost("/", (User? user = null) => "a");""", "EVHTTP001 User? user = null")]
    // A header or a cookie, which is a text and has a name
    [InlineData("""app.MapPost("/", ([FromHeader("x")] User user) => "a");""", "EVHTTP001 [FromHeader(\"x\")] User user")]
    [InlineData("""app.MapGet("/", ([FromCookie] int[] ids) => "a");""", "EVHTTP001 [FromCookie] int[] ids")]
    [InlineData("""app.MapGet("/", ([FromHeader("x")] string[] all) => "a");""", "EVHTTP001 [FromHeader(\"x\")] string[] all")]
    [InlineData("""app.MapGet("/", ([FromHeader("a b")] string one, [FromCookie("")] string other) => "a");""", "EVHTTP001 [FromHeader(\"a b\")] string one", "EVHTTP001 [FromCookie(\"\")] string other")]
    // A WebSocket, that MapWebSocket gives, once the request is over
    [InlineData("""app.MapGet("/", (WebSocketLink socket) => "a");""", "EVHTTP001 WebSocketLink socket")]
    [InlineData("""app.MapWebSocket("/", async (WebSocketLink socket, Exchange x) => { await socket.WaitAsync(); });""", "EVHTTP001 Exchange x")]
    [InlineData("""app.MapWebSocket("/{id}", async (int id) => await Task.Yield());""", "EVHTTP001 async (int id) => await Task.Yield()")]
    [InlineData("""app.MapWebSocket("/", (WebSocketLink socket, ReadOnlySpan<byte> name) => Task.CompletedTask);""", "EVHTTP001 ReadOnlySpan<byte> name")]
    [InlineData("""app.MapWebSocket("/", async (WebSocketLink socket, User user) => { await socket.WaitAsync(); });""", "EVHTTP001 User user")]
    [InlineData("""app.MapWebSocket("/", (WebSocketLink socket, int id) => { });""", "EVHTTP002 (WebSocketLink socket, int id) => { }")]
    [InlineData("""app.MapWebSocket("/", (WebSocketLink socket, int id) => Task.FromResult("a"));""", "EVHTTP002 (WebSocketLink socket, int id) => Task.FromResult(\"a\")")]
    // A result that is no response
    [InlineData("""app.MapGet("/", () => new object());""", "EVHTTP002 () => new object()")]
    [InlineData("""app.MapGet("/", () => 1.5);""", "EVHTTP002 () => 1.5")]
    [InlineData("""app.MapGet("/", () => 'c');""", "EVHTTP002 () => 'c'")]
    [InlineData("""app.MapGet("/", async () => { await Task.Yield(); return new Version(); });""", "EVHTTP002 async () => { await Task.Yield(); return new Version(); }")]
    [InlineData("""app.MapGet("/", () => Reply.Ok(1.5));""", "EVHTTP002 () => Reply.Ok(1.5)")]
    [InlineData("""app.MapGet("/", () => (Reply<int>?)null);""", "EVHTTP002 () => (Reply<int>?)null")]
    // What nobody knows
    [InlineData("""app.MapGet("/", any);""", "EVHTTP005 any")]
    [InlineData("""app.MapGet("/", named);""", "EVHTTP001 named")]
    public void What_it_cannot_write_is_an_error(string call, params string[] said) => Assert.Equal(said, SaidOf(call));

    /// <summary>C# takes these for handlers that return nothing: a task would go on when its request is over.</summary>
    [Theory]
    [InlineData("""app.MapGet("/", x => Slowly(x));""", "EVHTTP003 Slowly(x)")]
    [InlineData("""app.MapGet("/", (x) => SlowText(x));""", "EVHTTP003 SlowText(x)")]
    [InlineData("""app.Map(Verb.Get, "/", x => Slowly(x).ConfigureAwait(false));""", "EVHTTP003 Slowly(x).ConfigureAwait(false)")]
    [InlineData("""app.MapGet("/", x => Tries(x));""", "EVHTTP004 Tries(x)")]
    [InlineData("""app.MapGet("/", x => x.ToString());""", "EVHTTP004 x.ToString()")]
    [InlineData("""app.MapGet("/", x => Reply.NotFound());""", "EVHTTP004 Reply.NotFound()")]
    [InlineData("""app.MapGet("/", x => x.Response.Text("a"));""")]
    [InlineData("""app.MapGet("/", x => x.Response.Status = 404);""")]
    [InlineData("""app.MapGet("/", x => { Tries(x); });""")]
    [InlineData("""app.MapGet("/", async x => await Slowly(x));""")]
    public void A_result_that_nobody_gets_is_told_of(string call, params string[] said) => Assert.Equal(said, SaidOf(call));

    [Theory]
    [InlineData("""app.MapGet("/users/{id}", (int userId) => "written");""", "EVHTTP006 (int userId) => \"written\"")]
    [InlineData("""app.MapGet("/{a}/{b}/{*c}", (int b) => "written");""", "EVHTTP006 (int b) => \"written\"", "EVHTTP006 (int b) => \"written\"")]
    [InlineData("""app.MapGet("/users/{id}", (Exchange x) => "written");""")] // which may read it itself
    [InlineData("""app.MapGet("/users/{ID}", (int id) => "written");""")]
    [InlineData("""app.MapGet(path, (int id) => "written");""")]
    [InlineData("""app.MapGroup("/users/{id}").MapGet("/", (int id) => "written");""")]
    public void A_parameter_of_the_path_that_is_not_taken_is_told_of(string call, params string[] said) => Assert.Equal(said, SaidOf(call));

    [Theory]
    [InlineData("""app.MapPost("/", (Written written) => written);""")]
    [InlineData("""app.MapPost("/", (Written[]? written) => written);""")]
    [InlineData("""app.MapGet("/", async () => { await Task.Yield(); return new System.Collections.Generic.Dictionary<int, Written>().Values /* written */; });""")]
    public void It_knows_the_types_of_JSON(string call) => Assert.Empty(SaidOf(call));

    /// <summary>What C# knows of a null is known here: of what a method or a delegate says that it gives, and of each value that a lambda returns.</summary>
    [Theory]
    [InlineData("Sure", false)]
    [InlineData("Perhaps", true)]
    [InlineData("SureLater", false)]
    [InlineData("PerhapsLater", true)]
    [InlineData("Unknown", true)] // nobody says
    [InlineData("(int id) => \"\"", false)]
    [InlineData("(int id) => $\"{id}\"", false)]
    [InlineData("(int id) => Sure(id)", false)]
    [InlineData("(int id) => Perhaps(id)", true)]
    [InlineData("(int id) => Perhaps(id)!", false)]
    [InlineData("(int id) => Perhaps(id) ?? \"\"", false)]
    [InlineData("(int id) => Unknown(id)", true)]
    [InlineData("(int id) => (Unknown(id))", true)]
    [InlineData("(int id) => Unknown(id)!", false)]
    [InlineData("(int id) => UnknownField", true)]
    [InlineData("async (int id) => await UnknownLater(id)", true)]
    [InlineData("(int id) => UnknownLater(id)", true)]
    [InlineData("(int id) => id == 1 ? \"\" : null", true)]
    [InlineData("(int id) => { if (id == 1) return null; return Sure(id); }", true)]
    [InlineData("(int id) => { string? text = Perhaps(id); return text is null ? \"none\" : text; }", false)]
    [InlineData("(int id) => { Func<string?> other = () => null; string? Local() { return null; } return Sure(id) + other() + Local(); }", false)]
    [InlineData("delegate (int id) { return Perhaps(id); }", true)]
    [InlineData("string (int id) => Sure(id)", false)]
    [InlineData("string? (int id) => Sure(id)", true)] // it says that it may
    [InlineData("async (int id) => { await Task.Yield(); return Sure(id); }", false)]
    [InlineData("async (int id) => await SureLater(id)", false)]
    [InlineData("async (int id) => await PerhapsLater(id)", true)]
    [InlineData("async Task<string?> (int id) => await SureLater(id)", true)]
    [InlineData("(int id) => SureLater(id)", false)]
    [InlineData("(int id) => PerhapsLater(id)", true)]
    [InlineData("(Delegate)new Func<string>(() => \"\")", false)]
    [InlineData("(Delegate)new Func<string?>(() => null)", true)]
    [InlineData("(int id) => Reply.Ok(Sure(id))", false)]
    [InlineData("(int id) => Reply.Ok(Perhaps(id))", true)]
    [InlineData("(int id) => Reply.Ok(Perhaps(id)!)", false)]
    [InlineData("(int id) => Reply.Created(\"/\", Perhaps(id) ?? \"\")", false)]
    [InlineData("(int id) => id == 1 ? Reply.Ok(Sure(id)) : Reply.NotFound()", false)]
    [InlineData("(int id) => { if (id == 1) return Reply.Of(202, Sure(id)); return Sure(id); }", false)]
    [InlineData("(int id) => { if (id == 1) return Reply.Of(202, Perhaps(id)); return Sure(id); }", true)]
    [InlineData("Reply<string> (int id) => id == 1 ? Sure(id) : Reply.NotFound()", false)]
    [InlineData("Reply<string?> (int id) => id == 1 ? Perhaps(id) : Reply.NotFound()", true)]
    [InlineData("async (int id) => Reply.Ok(await PerhapsLater(id))", true)]
    [InlineData("async (int id) => { await Task.Yield(); return Reply.Ok(Sure(id)); }", false)]
    [InlineData("async Task<Reply<string>> (int id) => { await Task.Yield(); return Reply.NotFound(); }", false)]
    [InlineData("(int id) => Reply.Ok(Unknown(id))", true)]
    [InlineData("(int id) => Reply.Created(value: UnknownField, location: \"/\")", true)]
    [InlineData("async (int id) => Reply.Ok(await UnknownLater(id))", true)]
    [InlineData("(int id) => ReplyLater(id)", false)]
    [InlineData("(int id) => PerhapsReplyLater(id)", true)]
    [InlineData("ReplyLater", false)]
    [InlineData("PerhapsReplyLater", true)]
    public void It_knows_whether_a_handler_may_return_null(string handler, bool mayBeNull)
    {
        CSharpCompilation app = Compile($"""app.MapGet("/", {handler});""");
        Assert.DoesNotContain(app.GetDiagnostics(Cancelled), static d => d.Severity >= DiagnosticSeverity.Warning);
        CSharpGeneratorDriver.Create([new RouteGenerator().AsSourceGenerator()], parseOptions: s_options).RunGeneratorsAndUpdateCompilation(app, out Compilation built, out _, Cancelled);
        string sent = Assert.Single(built.SyntaxTrees.Last().ToString().Split('\n'), static l => l.Contains("Sending.Text(exchange, ", StringComparison.Ordinal));
        Assert.EndsWith($", {(mayBeNull ? "true" : "false")});", sent.TrimEnd());
    }

    /// <summary>What it says is where it is, in words that say what to do.</summary>
    [Fact]
    public void An_error_says_what_to_do()
    {
        CSharpGeneratorDriver.Create([new RouteGenerator().AsSourceGenerator()], parseOptions: s_options).RunGeneratorsAndUpdateCompilation(Compile("""app.MapGet("/", x => SlowText(x));"""), out _, out var said, Cancelled);
        Diagnostic one = Assert.Single(said);
        Assert.Equal(("App.cs", "Nobody waits for this 'Task<string>', and the request ends before it: write 'async x => await ...'"), (one.Location.GetLineSpan().Path, one.GetMessage(System.Globalization.CultureInfo.InvariantCulture)));
    }

    // ---- What is not its own ----------------------------------------------------------------------------------

    [Theory]
    [InlineData("""app.MapFiles("/files", "/srv");""")]
    [InlineData("""app.MapGroup("/api");""")]
    [InlineData("""new Other().MapGet("/", (object any) => any); } } public class Other { public void MapGet(string path, Delegate handler) { } public void Nothing() {""")]
    [InlineData("""Evariops.Routes.MapGet("/", (object any) => any); } } namespace Evariops { public static class Routes { public static void MapGet(string path, Delegate handler) { } } } public static class More { public static void Nothing() {""")]
    public void It_leaves_the_calls_of_others_alone(string call) => Assert.Empty(SaidOf(call));

    /// <summary>An editor runs it at each key: a call that has not moved is not written again.</summary>
    [Fact]
    public void It_does_nothing_twice()
    {
        CSharpCompilation app = Compile("""app.MapGet("/users/{id}", (int id) => "written");""");
        GeneratorDriver driver = CSharpGeneratorDriver.Create([new RouteGenerator().AsSourceGenerator()], parseOptions: s_options, driverOptions: new GeneratorDriverOptions(default, trackIncrementalGeneratorSteps: true)).RunGenerators(app, Cancelled);
        driver = driver.RunGenerators(app.AddSyntaxTrees(CSharpSyntaxTree.ParseText("public static class Elsewhere;", s_options, path: "Elsewhere.cs", cancellationToken: Cancelled)), Cancelled);
        GeneratorRunResult again = driver.GetRunResult().Results[0];
        Assert.All(again.TrackedSteps[RouteGenerator.CallsStep].SelectMany(static s => s.Outputs), static o => Assert.True(o.Reason is IncrementalStepRunReason.Cached or IncrementalStepRunReason.Unchanged));
        Assert.All(again.TrackedOutputSteps.SelectMany(static s => s.Value).SelectMany(static s => s.Outputs), static o => Assert.Equal(IncrementalStepRunReason.Cached, o.Reason));
    }
}
