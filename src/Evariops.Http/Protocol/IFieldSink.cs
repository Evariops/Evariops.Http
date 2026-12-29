namespace Evariops.Http.Protocol;

/// <summary>Who takes the fields of a block: a request, or trailers.</summary>
internal interface IFieldSink
{
    Head Head { get; }

    /// <summary>Counts a field of this many bytes. False: they are too many, this one is not kept.</summary>
    bool Counts(int length);

    void Add(FieldKind kind, int name, int nameLength, int value, int valueLength, bool isValueValid);
}
