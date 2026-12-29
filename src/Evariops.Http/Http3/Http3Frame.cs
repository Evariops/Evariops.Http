namespace Evariops.Http.Http3;

/// <summary>The frames of HTTP/3 (RFC 9114, 7.2). Those of HTTP/2 that it has no use for have a number too, and are errors.</summary>
internal static class Http3Frame
{
    public const long Data = 0, Headers = 1, CancelPush = 3, Settings = 4, PushPromise = 5, GoAway = 7, MaxPushId = 0xD;

    /// <summary>One that a request has no place for, rather than one that is not known and is ignored.</summary>
    public static bool IsKnown(long type) => type is >= Data and <= 9 or MaxPushId;
}
