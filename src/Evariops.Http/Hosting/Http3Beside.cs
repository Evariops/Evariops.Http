using System.Net;
using Evariops.Http.Tls;

namespace Evariops.Http.Hosting;

/// <summary>Begins to listen to HTTP/3, that comes over UDP: another library does.</summary>
/// <param name="address">Where.</param>
/// <param name="tls">What its clients may agree on.</param>
/// <param name="context">What the server gives who listens for it.</param>
internal delegate ServerListener ListensToHttp3(IPEndPoint address, TlsOffer tls, ListenerContext context);

/// <summary>What listens to HTTP/3 beside each address of TLS, and under which port clients are told of it, when that is not the one that is listened to.</summary>
internal sealed record Http3Beside(ListensToHttp3 Listens, int? AnnouncedPort);
