using System.Text;
using System.Text.Json.Serialization;
using Evariops.Formats.SimdJson;
using Evariops.Http.Protocol;

namespace Evariops.Http.Json;

/// <summary>What is wrong with a request, for its client (RFC 9457). It has no <c>type</c>: it is that of its status, and has its name.</summary>
[SimdJsonSerializable(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
internal readonly partial record struct ProblemDetails([property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Title, int Status, string Detail)
{
    public static ReadOnlySpan<byte> ContentType => "application/problem+json"u8;

    public static ProblemDetails Of(int status, string detail) => new(Reasons.IsKnown(status) ? Encoding.ASCII.GetString(Reasons.Of(status)) : null, status, detail);
}
