namespace Evariops.Http.Protocol;

/// <summary>What HTTP/2 has to know of a field by its name.</summary>
internal enum FieldKind : byte
{
    Other,
    Method,
    Path,
    Scheme,
    Authority,
    UnknownPseudo,
    ContentLength,
    Te,
    OfConnection, // those that HTTP/2 has no place for
    NotValid,
}
