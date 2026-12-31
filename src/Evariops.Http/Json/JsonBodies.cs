using System.Buffers;
using System.Runtime.CompilerServices;
using System.Text;
using Evariops.Formats.SimdJson;
using Evariops.Http.Buffers;
using Evariops.Http.Compression;
using Evariops.Http.Protocol;

namespace Evariops.Http.Json;

/// <summary>Bodies of JSON, by Evariops.Formats.SimdJson: the types that it knows how to read and write have the code for it, and nothing is looked up as they are.</summary>
internal static class JsonBodies
{
    private const int MostKept = 64 * 1024; // what a thread keeps from a response to the next: a larger one is rare, or its buffer is not what counts

    [ThreadStatic]
    private static SimdJsonSerializer? t_serializer;

    [ThreadStatic]
    private static SimdJsonParser? t_parser;

    public static ReadOnlySpan<byte> ContentType => "application/json"u8;

    // ---- Written ----------------------------------------------------------------------------------------------

    public static void Respond<T>(ExchangeCore exchange, T? value) where T : ISimdJsonSerializable<T>
    {
        SimdJsonSerializer serializer = Take();
        Respond(exchange, serializer, serializer.Serialize(value));
    }

    public static void Respond(ExchangeCore exchange, in ProblemDetails problem)
    {
        SimdJsonSerializer serializer = Take();
        Respond(exchange, serializer, serializer.Serialize(problem), ProblemDetails.ContentType);
    }

    public static void Respond<T>(ExchangeCore exchange, ReadOnlySpan<T> values) where T : ISimdJsonSerializable<T>
    {
        SimdJsonSerializer serializer = Take();
        Respond(exchange, serializer, serializer.Serialize(values));
    }

    public static void Respond<T>(ExchangeCore exchange, IEnumerable<T>? values) where T : ISimdJsonSerializable<T>
    {
        SimdJsonSerializer serializer = Take();
        Respond(exchange, serializer, serializer.Serialize(values));
    }

    /// <summary>The one of this thread, that nobody else has until it is given back: a value may have code of its own, and that could write another response. One that fails is not given back.</summary>
    private static SimdJsonSerializer Take()
    {
        SimdJsonSerializer serializer = t_serializer ?? new SimdJsonSerializer();
        t_serializer = null;
        return serializer;
    }

    private static void Respond(ExchangeCore exchange, SimdJsonSerializer serializer, ReadOnlySpan<byte> json) => Respond(exchange, serializer, json, ContentType);

    private static void Respond(ExchangeCore exchange, SimdJsonSerializer serializer, ReadOnlySpan<byte> json, ReadOnlySpan<byte> contentType)
    {
        ResponseCompression.RespondUnlessTold(exchange, contentType, json);
        if (json.Length <= MostKept)
            t_serializer = serializer;
    }

    // ---- Read -------------------------------------------------------------------------------------------------

    /// <summary>Reads a value of a body, or says what is wrong with it.</summary>
    private delegate SimdJsonException? Reader<T>(ReadOnlySpan<byte> json, out T? value);

    public static ValueTask<T?> ReadAsync<T>(ExchangeCore exchange, int most) where T : ISimdJsonSerializable<T> => ReadAsync<T>(exchange, most, static (json, out value) =>
    {
        SimdJsonSerializer.TryDeserialize(json, out value, out SimdJsonException? wrong);
        return wrong;
    });

    public static ValueTask<T?[]?> ReadArrayAsync<T>(ExchangeCore exchange, int most) where T : ISimdJsonSerializable<T> => ReadAsync<T?[]>(exchange, most, static (json, out values) =>
    {
        SimdJsonParser parser = t_parser ?? new SimdJsonParser();
        t_parser = null;
        parser.TryDeserializeArray(json, out values, out SimdJsonException? wrong);
        if (parser.RetainedBytes <= 4 * MostKept)
            t_parser = parser;
        return wrong;
    });

    private static ValueTask<T?> ReadAsync<T>(ExchangeCore exchange, int most, Reader<T> reader)
    {
        bool isJson = false;
        if (exchange.TryGetHeader("content-type"u8, out ReadOnlySpan<byte> type) && !(isJson = IsJson(type)))
            throw NotJson($"The body is not JSON in UTF-8: '{Encoding.Latin1.GetString(type)}'.");
        ValueTask<ReadOnlySequence<byte>> body = exchange.ReadWholeAsync(most);
        return body.IsCompletedSuccessfully ? new(Read(body.Result, isJson, reader)) : WaitAsync(body, isJson, reader);
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private static async ValueTask<T?> WaitAsync<T>(ValueTask<ReadOnlySequence<byte>> body, bool isJson, Reader<T> reader) => Read(await body.ConfigureAwait(false), isJson, reader);

    private const int Large = 1024 * 1024, TimesItsLength = 10; // what JSON takes in memory while it is read: six or seven times its length, and more if its values are small

    private static T? Read<T>(in ReadOnlySequence<byte> body, bool isJson, Reader<T> reader)
    {
        if (body.Length <= Large)
            return ReadCounted(body, isJson, reader);
        long room = TimesItsLength * body.Length;
        if (!HeldBytes.TryTake(room))
            throw new RequestException(503, "There is no memory left to read so large a JSON.");
        try
        {
            return ReadCounted(body, isJson, reader);
        }
        finally
        {
            HeldBytes.Give(room); // the values are those of the application now
        }
    }

    private static T? ReadCounted<T>(in ReadOnlySequence<byte> body, bool isJson, Reader<T> reader)
    {
        if (body.IsEmpty && default(T) is null)
            return default; // there is none, which a handler may allow
        if (!isJson)
            throw NotJson("The body does not say that it is JSON.");
        SimdJsonException? wrong;
        T? value;
        if (body.IsSingleSegment)
        {
            wrong = reader(body.FirstSpan, out value);
        }
        else
        {
            int length = (int)body.Length;
            byte[] whole = ArrayPool<byte>.Shared.Rent(length);
            body.CopyTo(whole);
            wrong = reader(whole.AsSpan(0, length), out value);
            ArrayPool<byte>.Shared.Return(whole);
        }

        return wrong is null ? value : throw new RequestException(400, "The body does not read as what is expected: " + wrong.Message) { Detail = Explain(wrong) };
    }

    private static RequestException NotJson(string reason) => new(415, reason) { Detail = "The body has to be JSON in UTF-8, and to say so by its Content-Type: application/json." };

    /// <summary>What the client is told of a body that does not read: what is wrong and where, by the names that JSON has. The message of the exception has those of our types, too.</summary>
    private static string Explain(SimdJsonException wrong) => wrong.Error switch
    {
        SimdJsonError.UnexpectedType => $"The body has a value of another kind than it should, at {wrong.Path}",
        SimdJsonError.NumberOutOfRange => $"The body has a number that is too large or too precise, at {wrong.Path}",
        SimdJsonError.InvalidValue => $"The body has a value that is not valid, at {wrong.Path}",
        SimdJsonError.UnknownProperty => $"The body has a property that it should not, at {wrong.Path}",
        SimdJsonError.MissingRequiredProperty => wrong.Message, // which has the name that JSON has
        SimdJsonError.DepthExceeded => "The body has too many values within one another.",
        _ => $"The body is no valid JSON: {wrong.Message}", // of its text alone, which has no type
    };

    /// <summary>
    /// Whether a type is that of JSON, <c>application/json</c> or one that is made of it, <c>application/problem+json</c>, in UTF-8. Any page of another site may have a browser send a body of text here: only one
    /// that says that it is JSON is taken for it, which a browser asks the server about first.
    /// </summary>
    public static bool IsJson(ReadOnlySpan<byte> type)
    {
        int end = type.IndexOf((byte)';');
        ReadOnlySpan<byte> name = Grammar.Trim(end < 0 ? type : type[..end]);
        if (!Ascii.EqualsIgnoreCase(name, ContentType) && !(name.Length > 17 && Ascii.EqualsIgnoreCase(name[..12], "application/"u8) && Ascii.EqualsIgnoreCase(name[^5..], "+json"u8)))
            return false;
        while (end >= 0)
        {
            type = type[(end + 1)..];
            end = type.IndexOf((byte)';');
            ReadOnlySpan<byte> parameter = Grammar.Trim(end < 0 ? type : type[..end]);
            if (parameter.Length > 8 && Ascii.EqualsIgnoreCase(parameter[..8], "charset="u8) && !Ascii.EqualsIgnoreCase(parameter[8..].Trim((byte)'"'), "utf-8"u8))
                return false;
        }

        return true;
    }
}
