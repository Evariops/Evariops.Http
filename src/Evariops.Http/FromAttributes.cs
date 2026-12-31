namespace Evariops.Http;

/// <summary>
/// Has a parameter of a handler be a field of the request: <c>([FromHeader("x-api-key")] string key) => ...</c>. It may be what a parameter of the query may, and is refused for the same: a 400 when it is missing, unless it
/// may be null or has a default value, or is not what it has to be. That field is looked for, and no other: of one that comes in several lines, the value is that of them all (<see cref="HttpRequest.TryGetHeader"/>).
/// </summary>
/// <param name="name">Its name, in any case. Null: that of the parameter.</param>
[AttributeUsage(AttributeTargets.Parameter)]
public sealed class FromHeaderAttribute(string? name = null) : Attribute
{
    /// <summary>The name of the field, or null: it is that of the parameter.</summary>
    public string? Name { get; } = name;
}

/// <summary>Has a parameter of a handler be a cookie of the request (<see cref="HttpRequest.TryGetCookie"/>), as <see cref="FromHeaderAttribute"/> does a field.</summary>
/// <param name="name">Its name, in the case that it has. Null: that of the parameter.</param>
[AttributeUsage(AttributeTargets.Parameter)]
public sealed class FromCookieAttribute(string? name = null) : Attribute
{
    /// <summary>The name of the cookie, or null: it is that of the parameter.</summary>
    public string? Name { get; } = name;
}
