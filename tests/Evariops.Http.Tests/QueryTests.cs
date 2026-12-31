using System.Globalization;
using System.Text;

namespace Evariops.Http.Tests;

/// <summary>The values of a query, as a browser or a form writes them.</summary>
public sealed class QueryTests
{
    /// <summary>What a handler reads of a query.</summary>
    private static async Task<string> ReadAsync(string query, Func<Exchange, string> read)
    {
        string text = "";
        string answer = await EngineConnection.AnswerAsync(new Router().MapGet("/", x =>
        {
            text = read(x);
            x.Response.SendStatus(204);
        }), $"GET /{query} HTTP/1.1\r\nHost: a\r\n\r\n");
        Assert.StartsWith("HTTP/1.1 204 ", answer);
        return text;
    }

    [Theory]
    [InlineData("", "name", null)]
    [InlineData("?", "name", null)]
    [InlineData("?name=x", "name", "x")]
    [InlineData("?name=", "name", "")]
    [InlineData("?name", "name", "")]
    [InlineData("?a=1&name=x&b=2", "name", "x")]
    [InlineData("?name=a=b", "name", "a=b")]
    [InlineData("?&&name=x&&", "name", "x")]
    [InlineData("?Name=x", "name", null)]
    [InlineData("?names=x&nam=y&aname=z", "name", null)]
    [InlineData("?=x", "name", null)]
    // Escapes, of the value and of the name: a plus sign is a space, and what is no escape stays as it is
    [InlineData("?name=caf%C3%A9+noir%2B", "name", "café noir+")]
    [InlineData("?name=100%&b=%zz", "name", "100%")]
    [InlineData("?name=%zz%4", "name", "%zz%4")]
    [InlineData("?n%61me=x", "name", "x")]
    [InlineData("?%6Eame", "name", "")]
    [InlineData("?name%73=x&name%3Dx=1", "name", null)]
    [InlineData("?na%zzme=x", "name", null)]
    [InlineData("?first+name=x", "first name", "x")]
    [InlineData("?first%20name=x", "first name", "x")]
    [InlineData("?a%26b=x%26y", "a&b", "x&y")]
    public async Task A_value_is_found_by_its_name(string query, string name, string? value) =>
        Assert.Equal(value ?? "none", await ReadAsync(query, x => x.Request.TryGetQuery(Encoding.UTF8.GetBytes(name), out ReadOnlySpan<byte> found) ? Encoding.UTF8.GetString(found) : "none"));

    /// <summary>
    /// A name that is there twice has no one value: a proxy that looks at the first and a handler that takes the last would not speak of the same request. So nobody chooses: it is refused, however the name is written, and
    /// whoever expects several asks for them all.
    /// </summary>
    [Theory]
    [InlineData("?name=x&name=y", "x,y")]
    [InlineData("?name=x&name=x", "x,x")]
    [InlineData("?a=1&name=x&b=2&name", "x,")]
    [InlineData("?%6E%61%6d%65=x&name=y", "x,y")]
    [InlineData("?name=caf%C3%A9+noir&b=2&%6Eame=a%26b&", "café noir,a&b")]
    [InlineData("?name=1&name=2&name=3", "1,2,3")]
    public async Task A_name_that_is_there_twice_has_no_one_value(string query, string all)
    {
        Router router = new Router()
            .MapGet("/text", static x => x.Response.Text(x.Request.TryGetQuery("name"u8, out ReadOnlySpan<byte> name) ? name : "none"u8))
            .MapGet("/number", static x => x.Response.Text(x.Request.TryGetQuery("name"u8, out int _) ? "a number"u8 : "none"u8))
            .MapGet("/all", static x =>
            {
                List<string> names = [];
                foreach (ReadOnlySpan<byte> name in x.Request.GetQueryValues("name"u8))
                    names.Add(Encoding.UTF8.GetString(name));
                Assert.False(x.Request.GetQueryValues("other"u8).MoveNext());
                x.Response.Text(string.Join(',', names));
            });
        foreach (string path in (string[])["/text", "/number"])
        {
            string refused = await EngineConnection.AnswerAsync(router, $"GET {path}{query} HTTP/1.1\r\nHost: a\r\n\r\n");
            Assert.StartsWith("HTTP/1.1 400 ", refused);
            Assert.EndsWith("""{"title":"Bad Request","status":400,"detail":"The query has 'name' more than once."}""", refused);
        }

        string answer = await EngineConnection.AnswerAsync(router, $"GET /all{query} HTTP/1.1\r\nHost: a\r\n\r\n");
        Assert.EndsWith("\r\n\r\n" + all, Encoding.UTF8.GetString(Encoding.Latin1.GetBytes(answer)));
    }

    /// <summary>Whole numbers have a way of their own, which is not to be seen: they are what .NET reads.</summary>
    [Theory]
    [InlineData("0")]
    [InlineData("-0")]
    [InlineData("+5")]
    [InlineData("%2B5")]
    [InlineData("0007")]
    [InlineData("%35")]
    [InlineData("+5+")]
    [InlineData("-")]
    [InlineData("")]
    [InlineData("5x")]
    [InlineData("5.0")]
    [InlineData("1,000")]
    [InlineData("0x10")]
    [InlineData("2147483647")]
    [InlineData("2147483648")]
    [InlineData("-2147483648")]
    [InlineData("-2147483649")]
    [InlineData("9223372036854775807")]
    [InlineData("9223372036854775808")]
    [InlineData("-9223372036854775808")]
    [InlineData("99999999999999999999999999")]
    [InlineData("%D9%A3")] // a digit, and not of ASCII
    public async Task A_number_is_what_dotNET_reads(string written)
    {
        string text = Uri.UnescapeDataString(written.Replace('+', ' '));
        Assert.Equal($"{(int.TryParse(text, CultureInfo.InvariantCulture, out int i) ? i : "none")} {(long.TryParse(text, CultureInfo.InvariantCulture, out long l) ? l : "none")} {(short.TryParse(text, CultureInfo.InvariantCulture, out short s) ? s : "none")}",
            await ReadAsync("?n=" + written, static x => $"{(x.Request.TryGetQuery("n"u8, out int i) ? i : "none")} {(x.Request.TryGetQuery("n"u8, out long l) ? l : "none")} {(x.Request.TryGetQuery("n"u8, out short s) ? s : "none")}"));
    }

    [Fact]
    public async Task It_may_be_of_any_type_that_is_written_as_text()
    {
        Assert.Equal("1.5 01234567-89ab-cdef-0123-456789abcdef 10.0.0.1", await ReadAsync("?a=1.5&b=01234567-89ab-cdef-0123-456789abcdef&c=10.0.0.1", static x =>
        {
            Assert.True(x.Request.TryGetQuery("a"u8, out double a) & x.Request.TryGetQuery("b"u8, out Guid b) & x.Request.TryGetQuery<System.Net.IPAddress>("c"u8, out var c));
            Assert.False(x.Request.TryGetQuery("b"u8, out a) || x.Request.TryGetQuery("d"u8, out b));
            return string.Create(CultureInfo.InvariantCulture, $"1.5 {(x.Request.TryGetQuery("b"u8, out b) ? b : default)} {c}");
        }));
    }
}
