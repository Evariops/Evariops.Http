using System.Security.Cryptography;
using Evariops.Http;

namespace WebServer;

/// <summary>Bodies of any length, none of which is ever in memory whole, and files that are sent as they are.</summary>
internal static class Uploads
{
    public static void MapUploads(this IRoutes routes, string directory)
    {
        var kept = new DirectoryInfo(directory);
        string PathOf(Guid id) => Path.Combine(directory, id.ToString("N")); // a name of ours: a client has no say in where a file is written

        routes.MapPost("/", async (Exchange exchange) =>
        {
            var id = Guid.NewGuid();
            string partial = PathOf(id) + ".partial";
            try
            {
                await using (FileStream into = File.Create(partial))
                    await exchange.Request.CopyToAsync(into);
                File.Move(partial, PathOf(id)); // whole, or not at all
            }
            finally
            {
                File.Delete(partial); // of a client that has left on the way
            }

            return Reply.Created($"/uploads/{id}");
        });

        // One that has it already gets a 304, and one that has its beginning may ask for the rest. A browser saves it, and never runs it
        routes.MapGet("/{id}", (Guid id, string? name) => Reply.File(kept, id.ToString("N"), "application/octet-stream", downloadName: name ?? $"{id}.bin"));

        routes.MapPost("/digest", async exchange =>
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            while (await exchange.Request.ReadAsync()) // piece by piece, in the memory of the server
                hash.AppendData(exchange.Request.Body);
            exchange.Response.Text(Convert.ToHexStringLower(hash.GetCurrentHash()));
        });
    }
}
