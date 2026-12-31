using System.Collections.Concurrent;
using System.Text.Json.Serialization;
using Evariops.Formats.SimdJson;
using Evariops.Http;

namespace WebServer;

/// <summary>A note, as clients get it. The code that writes it in JSON is generated.</summary>
[SimdJsonSerializable(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
public sealed partial record Note(int Id, string Text, DateTimeOffset WrittenAt);

/// <summary>What a client says of a note.</summary>
[SimdJsonSerializable(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
public sealed partial record NoteText(string Text);

public enum NoteOrder
{
    Oldest,
    Newest,
}

/// <summary>An API in JSON: a type of its own comes from the body, the rest from the path or the query, and what is wrong with them is told to the client.</summary>
internal static class Notes
{
    private const int Longest = 1000;

    public static void MapNotes(this IRoutes routes)
    {
        var notes = new ConcurrentDictionary<int, Note>();
        int last = 0;

        routes.MapGet("/", (string? contains, NoteOrder order = NoteOrder.Oldest, int most = 20) => // /notes?contains=milk&order=newest
        {
            IEnumerable<Note> found = notes.Values.Where(n => contains is null || n.Text.Contains(contains, StringComparison.OrdinalIgnoreCase));
            return (order == NoteOrder.Newest ? found.OrderByDescending(n => n.Id) : found.OrderBy(n => n.Id)).Take(Math.Clamp(most, 0, 100));
        });

        routes.MapGet("/{id}", (int id) => notes.GetValueOrDefault(id)); // null: a 404

        routes.MapPost("/", Reply<Note> (NoteText said) =>
        {
            if (WhatIsWrong(said) is { } wrong)
                return Reply.Problem(422, wrong);
            var note = new Note(Interlocked.Increment(ref last), said.Text, DateTimeOffset.UtcNow);
            notes[note.Id] = note;
            return Reply.Created($"/notes/{note.Id}", note);
        });

        routes.MapPut("/{id}", Reply<Note> (int id, NoteText said) =>
        {
            if (WhatIsWrong(said) is { } wrong)
                return Reply.Problem(422, wrong);
            while (notes.TryGetValue(id, out Note? before))
            {
                Note after = before with { Text = said.Text };
                if (notes.TryUpdate(id, after, before)) // unless somebody else has changed it meanwhile
                    return after;
            }

            return Reply.NotFound();
        });

        routes.MapDelete("/{id}", (int id) => notes.TryRemove(id, out _) ? Reply.NoContent() : Reply.NotFound());
    }

    private static string? WhatIsWrong(NoteText said) =>
        string.IsNullOrWhiteSpace(said.Text) ? "A note says something." : said.Text.Length > Longest ? $"A note has {Longest} characters at the most." : null;
}
