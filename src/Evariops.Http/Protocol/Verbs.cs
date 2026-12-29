namespace Evariops.Http.Protocol;

internal static class Verbs
{
    public static Verb Parse(ReadOnlySpan<byte> name) => name.Length switch
    {
        3 when name.SequenceEqual("GET"u8) => Verb.Get,
        3 when name.SequenceEqual("PUT"u8) => Verb.Put,
        4 when name.SequenceEqual("POST"u8) => Verb.Post,
        4 when name.SequenceEqual("HEAD"u8) => Verb.Head,
        5 when name.SequenceEqual("PATCH"u8) => Verb.Patch,
        5 when name.SequenceEqual("TRACE"u8) => Verb.Trace,
        6 when name.SequenceEqual("DELETE"u8) => Verb.Delete,
        7 when name.SequenceEqual("OPTIONS"u8) => Verb.Options,
        7 when name.SequenceEqual("CONNECT"u8) => Verb.Connect,
        _ => Verb.Other,
    };
}
