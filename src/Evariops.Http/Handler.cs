namespace Evariops.Http;

/// <summary>
/// Serves a request. The exchange is the handler's until what it returned has ended. If it has given no response by then, the client gets one without a body: of <see cref="HttpResponse.Status"/> and with the fields that
/// were added, or a 204 when the handler has said nothing.
/// </summary>
/// <param name="exchange">The request, and its response.</param>
public delegate ValueTask Handler(Exchange exchange);
