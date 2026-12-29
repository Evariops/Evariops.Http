namespace Evariops.Http;

/// <summary>The method of a request.</summary>
public enum Verb : byte
{
    /// <summary>A method that has no name here.</summary>
    Other,
    /// <summary>GET.</summary>
    Get,
    /// <summary>HEAD: the response has the head that GET would have, and no body.</summary>
    Head,
    /// <summary>POST.</summary>
    Post,
    /// <summary>PUT.</summary>
    Put,
    /// <summary>DELETE.</summary>
    Delete,
    /// <summary>OPTIONS.</summary>
    Options,
    /// <summary>PATCH.</summary>
    Patch,
    /// <summary>CONNECT.</summary>
    Connect,
    /// <summary>TRACE.</summary>
    Trace,
}
