using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;

namespace Evariops.Http.Tests;

/// <summary>What a server has logged.</summary>
internal sealed class Logbook : ILogger
{
    /// <param name="Level">How bad it is.</param>
    /// <param name="Id">What it is.</param>
    /// <param name="Message">What it says.</param>
    /// <param name="Exception">What was thrown.</param>
    /// <param name="Of">What the message is made of, by its names.</param>
    /// <param name="Within">What it is logged within, by its names.</param>
    public sealed record Line(LogLevel Level, int Id, string Message, Exception? Exception, IReadOnlyDictionary<string, object?> Of, IReadOnlyDictionary<string, object?> Within)
    {
        /// <summary>The activity that it is logged within.</summary>
        public Activity? Traced { get; } = Activity.Current;
    }

    private readonly LoggerExternalScopeProvider _scopes = new(); // as the loggers of .NET have

    private readonly ConcurrentQueue<Line> _lines = new();

    public Line[] Lines => [.. _lines];

    /// <summary>What is the doing of the application, or of the server.</summary>
    public Line[] Failures => [.. _lines.Where(static l => l.Level >= LogLevel.Error)];

    public Line[] Named(int id) => [.. _lines.Where(l => l.Id == id)];

    public void Clear() => _lines.Clear();

    /// <summary>The first line of a kind, once it has come.</summary>
    public async Task<Line> WaitAsync(int id)
    {
        using var late = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        late.CancelAfter(TimeSpan.FromSeconds(20));
        while (Named(id).Length == 0)
            await Task.Delay(5, late.Token);
        return Named(id)[0];
    }

    IDisposable? ILogger.BeginScope<TState>(TState state) => _scopes.Push(state);

    bool ILogger.IsEnabled(LogLevel logLevel) => true;

    void ILogger.Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        var within = new Dictionary<string, object?>();
        _scopes.ForEachScope(static (scope, within) =>
        {
            foreach ((string name, object? value) in scope as IEnumerable<KeyValuePair<string, object?>> ?? [])
                within[name] = value;
        }, within);
        _lines.Enqueue(new Line(logLevel, eventId.Id, formatter(state, exception), exception, (state as IEnumerable<KeyValuePair<string, object?>> ?? []).ToDictionary(), within));
    }

    /// <summary>The servers of the tests that are given no logger write where they do for whoever has just begun: not among what the tests say.</summary>
    [ModuleInitializer]
    internal static void Hush() => Console.SetError(TextWriter.Null);
}
