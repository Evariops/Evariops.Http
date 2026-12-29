namespace Evariops.Http;

/// <summary>Serves a request. The exchange is the handler's until what it returned has ended.</summary>
/// <param name="exchange">The request, and its response.</param>
public delegate ValueTask Handler(Exchange exchange);
