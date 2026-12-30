namespace Evariops.Http;

/// <summary>Is told of a request once it has its response (<see cref="HttpServerOptions.Served"/>).</summary>
/// <param name="exchange">The request and its response, whose status it has. They are the server's again when this returns.</param>
/// <param name="elapsed">From the end of its head to that of its response, which may still be on its way.</param>
public delegate void ServedHandler(Exchange exchange, TimeSpan elapsed);
