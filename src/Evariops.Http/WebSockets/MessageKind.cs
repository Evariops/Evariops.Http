namespace Evariops.Http.WebSockets;

/// <summary>What a message is made of.</summary>
public enum MessageKind : byte
{
    /// <summary>Text, in UTF-8.</summary>
    Text = 1,
    /// <summary>Bytes of any kind.</summary>
    Binary = 2,
}
