namespace Evariops.Http.Tests;

/// <summary>What the client of the tests asks of xunit: whether the run is given up.</summary>
internal sealed class TestContext
{
    public static TestContext Current { get; } = new();

    public CancellationToken CancellationToken => CancellationToken.None;
}
