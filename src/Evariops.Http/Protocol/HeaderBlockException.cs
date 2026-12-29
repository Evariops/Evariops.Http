namespace Evariops.Http.Protocol;

/// <summary>A header block that cannot be decoded: the connection's state is lost with it.</summary>
internal sealed class HeaderBlockException(string reason) : Exception(reason);
