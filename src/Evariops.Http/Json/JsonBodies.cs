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
    private const int MostKept = 64 * 1024; // what is kept from one to the next: a larger one is rare, or its buffer is not what counts

    // Whoever takes one has it alone until it gives it back: a value may have code of its own, and that could write another response. One that fails is not given back
    private static readonly Spare<SimdJsonSerializer> s_serializers = new(static () => new SimdJsonSerializer(), most: 4);
    private static readonly Spare<SimdJsonParser> s_parsers = new(static () => new SimdJsonParser(), most: 4);

    public static ReadOnlySpan<byte> ContentType => "application/json"u8;

    // ---- Written ----------------------------------------------------------------------------------------------

    public static void Respond<T>(ExchangeCore exchange, T? value) where T : ISimdJsonSerializable<T> => Respond(exchange, ContentType, value);

    public static void Respond(ExchangeCore exchange, in ProblemDetails problem) => Respond(exchange, ProblemDetails.ContentType, problem);

    /// <summary>
    /// How long the last body of a type was, about. One that the version would copy is written to the memory that a serializer has at hand: that costs the least. Another is written to arrays that leave with it, and so is
    /// one that a serializer would not keep the memory of.
    /// </summary>
    private static class Last<T>
    {
        private static int s_least;

        public static bool LeavesFrom(ExchangeCore exchange) => s_least >= Math.Min(exchange.WorthKeeping, MostKept);

        /// <summary>For the next of them. It is seldom another, and then nothing is written.</summary>
        public static void Was(long length)
        {
            int least = length < Unsent.WorthShowing ? 0 : length < MostKept ? Unsent.WorthShowing : MostKept;
            if (s_least != least)
                s_least = least;
        }
    }

    private static void Respond<T>(ExchangeCore exchange, ReadOnlySpan<byte> contentType, T? value) where T : ISimdJsonSerializable<T>
    {
        if (!Last<T>.LeavesFrom(exchange))
        {
            SimdJsonSerializer serializer = s_serializers.Take();
            ReadOnlySpan<byte> json = serializer.Serialize(value);
            Last<T>.Was(json.Length);
            Respond(exchange, serializer, json, contentType);
            return;
        }

        Unsent body = ExchangeCore.s_bodies.Take();
        var writer = new SimdJsonWriter(body);
        T.WriteJson(ref writer, value);
        writer.Flush();
        Last<T>.Was(body.Length);
        Respond(exchange, body, contentType);
    }

    public static void Respond<T>(ExchangeCore exchange, ReadOnlySpan<T> values) where T : ISimdJsonSerializable<T>
    {
        if (!Last<T[]>.LeavesFrom(exchange))
        {
            SimdJsonSerializer serializer = s_serializers.Take();
            ReadOnlySpan<byte> json = serializer.Serialize(values);
            Last<T[]>.Was(json.Length);
            Respond(exchange, serializer, json, ContentType);
            return;
        }

        Unsent body = ExchangeCore.s_bodies.Take();
        var writer = new SimdJsonWriter(body);
        writer.WriteStartArray();
        for (int i = 0; i < values.Length; i++)
            WriteNext(ref writer, values[i], isFirst: i == 0);
        writer.WriteEndArray();
        writer.Flush();
        Last<T[]>.Was(body.Length);
        Respond(exchange, body, ContentType);
    }

    public static void Respond<T>(ExchangeCore exchange, IEnumerable<T>? values) where T : ISimdJsonSerializable<T>
    {
        if (values is T[] array)
        {
            Respond(exchange, new ReadOnlySpan<T>(array));
            return;
        }

        if (values is null || !Last<T[]>.LeavesFrom(exchange))
        {
            SimdJsonSerializer serializer = s_serializers.Take();
            ReadOnlySpan<byte> json = serializer.Serialize(values);
            Last<T[]>.Was(json.Length);
            Respond(exchange, serializer, json, ContentType);
            return;
        }

        Unsent body = ExchangeCore.s_bodies.Take();
        var writer = new SimdJsonWriter(body);
        bool isFirst = true;
        writer.WriteStartArray();
        foreach (T value in values)
        {
            WriteNext(ref writer, value, isFirst);
            isFirst = false;
        }

        writer.WriteEndArray();
        writer.Flush();
        Last<T[]>.Was(body.Length);
        Respond(exchange, body, ContentType);
    }

    private static void WriteNext<T>(ref SimdJsonWriter writer, T value, bool isFirst) where T : ISimdJsonSerializable<T>
    {
        if (!isFirst)
            writer.WriteRaw(","u8);
        T.WriteJson(ref writer, value);
    }

    /// <summary>What was written leaves from where it is, unless it is compressed. One that failed is not given back: its arrays are the collector's.</summary>
    private static void Respond(ExchangeCore exchange, Unsent body, ReadOnlySpan<byte> contentType)
    {
        ResponseCompression.RespondUnlessTold(exchange, contentType, body);
        ExchangeCore.s_bodies.Give(body);
    }

    private static void Respond(ExchangeCore exchange, SimdJsonSerializer serializer, ReadOnlySpan<byte> json, ReadOnlySpan<byte> contentType)
    {
        ResponseCompression.RespondUnlessTold(exchange, contentType, json);
        if (json.Length < MostKept)
            s_serializers.Give(serializer);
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
        SimdJsonParser parser = s_parsers.Take();
        parser.TryDeserializeArray(json, out values, out SimdJsonException? wrong);
        if (parser.RetainedBytes <= 4 * MostKept)
            s_parsers.Give(parser);
        return wrong;
    });

    private static ValueTask<T?> ReadAsync<T>(ExchangeCore exchange, int most, Reader<T> reader)
    {
        bool isJson = false;
        if (exchange.TryGetHeader("content-type"u8, out ReadOnlySpan<byte> type) && !(isJson = IsJson(type)))
            throw NotJson($"The body is not JSON in UTF-8: '{Encoding.Latin1.GetString(type)}'.");
        ValueTask body = exchange.LendWholeAsync(most);
        return body.IsCompletedSuccessfully ? new(Read(exchange.Body, isJson, reader)) : WaitAsync(new Exchange(exchange), body, isJson, reader);
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private static async ValueTask<T?> WaitAsync<T>(Exchange exchange, ValueTask body, bool isJson, Reader<T> reader)
    {
        await body.ConfigureAwait(false);
        return Read(exchange.Core.Body, isJson, reader);
    }

    private const int Large = 1024 * 1024, TimesItsLength = 10; // what JSON takes in memory while it is read: six or seven times its length, and more if its values are small

    private static T? Read<T>(ReadOnlySpan<byte> body, bool isJson, Reader<T> reader)
    {
        if (body.Length <= Large)
            return ReadCounted(body, isJson, reader);
        long room = (long)TimesItsLength * body.Length;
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

    private static T? ReadCounted<T>(ReadOnlySpan<byte> body, bool isJson, Reader<T> reader)
    {
        if (body.IsEmpty && default(T) is null)
            return default; // there is none, which a handler may allow
        if (!isJson)
            throw NotJson("The body does not say that it is JSON.");
        SimdJsonException? wrong = reader(body, out T? value);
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
