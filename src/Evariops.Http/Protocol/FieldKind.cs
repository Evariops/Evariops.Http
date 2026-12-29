namespace Evariops.Http.Protocol;

/// <summary>What HTTP/2 and HTTP/3 have to know of a field by its name, and what a handler may not say itself.</summary>
internal enum FieldKind : byte
{
    Other,
    Method,
    Path,
    Scheme,
    Authority,
    Protocol, // of what a CONNECT opens (RFC 8441)
    UnknownPseudo,
    ContentLength,
    Cookie, // which they may cut into several
    Te,
    OfConnection, // those that they have no place for
    NotValid,
}

internal static class FieldKinds
{
    public static FieldKind Of(ReadOnlySpan<byte> name)
    {
        if (name.IsEmpty)
            return FieldKind.NotValid;
        if (name[0] == ':')
        {
            return name.SequenceEqual(":method"u8) ? FieldKind.Method : name.SequenceEqual(":path"u8) ? FieldKind.Path
                : name.SequenceEqual(":scheme"u8) ? FieldKind.Scheme : name.SequenceEqual(":authority"u8) ? FieldKind.Authority
                : name.SequenceEqual(":protocol"u8) ? FieldKind.Protocol : FieldKind.UnknownPseudo;
        }

        if (!Grammar.IsLowercaseToken(name))
            return FieldKind.NotValid;
        return name.Length switch
        {
            2 when name.SequenceEqual("te"u8) => FieldKind.Te,
            6 when name.SequenceEqual("cookie"u8) => FieldKind.Cookie,
            7 when name.SequenceEqual("upgrade"u8) => FieldKind.OfConnection,
            10 when name.SequenceEqual("connection"u8) || name.SequenceEqual("keep-alive"u8) => FieldKind.OfConnection,
            14 when name.SequenceEqual("content-length"u8) => FieldKind.ContentLength,
            16 when name.SequenceEqual("proxy-connection"u8) => FieldKind.OfConnection,
            17 when name.SequenceEqual("transfer-encoding"u8) => FieldKind.OfConnection,
            _ => FieldKind.Other,
        };
    }
}
