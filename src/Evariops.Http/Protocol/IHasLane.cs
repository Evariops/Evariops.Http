namespace Evariops.Http.Protocol;

/// <summary>What stands between a connection and its transport, and has a lane already: the connection goes by the same.</summary>
internal interface IHasLane
{
    Lane Lane { get; }
}
