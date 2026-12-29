namespace Evariops.Http.Buffers;

/// <summary>A writer that takes a large piece from where it is, rather than through memory of its own.</summary>
internal interface IWritesWhole
{
    void WriteWhole(ReadOnlySpan<byte> bytes);
}
