using System.Globalization;
using System.Text;

namespace Evariops.Http.Protocol;

/// <summary>The date that responses carry, made once a second.</summary>
internal static class Clock
{
    /// <summary>"HTTP/1.1 200 OK", the date's line, and the name of the type's: what most responses start with.</summary>
    internal sealed record Stamp(byte[] Date, byte[] Ok, long Number);

    private static Stamp s_now = Make();
    private static readonly Timer s_timer = new(static _ => Volatile.Write(ref s_now, Make()), null, 1000, 1000);

    public static Stamp Now => Volatile.Read(ref s_now);

    public static void Start() => GC.KeepAlive(s_timer);

    private static Stamp Make()
    {
        DateTime now = DateTime.UtcNow;
        string date = now.ToString("R", CultureInfo.InvariantCulture);
        return new Stamp(Encoding.ASCII.GetBytes(date), Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nDate: {date}\r\n"), now.Ticks / TimeSpan.TicksPerSecond);
    }
}
