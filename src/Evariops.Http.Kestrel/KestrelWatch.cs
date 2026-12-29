using Evariops.Http.Hosting;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Connections.Features;

namespace Evariops.Http.Kestrel;

/// <summary>A connection of Kestrel, looked at once a second by the one timer that Kestrel has for all of them.</summary>
internal sealed class KestrelWatch : ConnectionWatch
{
    private readonly ConnectionContext _connection;

    public KestrelWatch(ConnectionContext connection)
        : base(connection.Transport.Input, connection.Features.Get<IConnectionLifetimeNotificationFeature>()?.ConnectionClosedRequested ?? default)
    {
        _connection = connection;
        connection.Features.Get<IConnectionHeartbeatFeature>()?.OnHeartbeat(static w => ((ConnectionWatch)w).Look(), this);
    }

    protected override void Abort(string reason) => _connection.Abort(new ConnectionAbortedException(reason));
}
