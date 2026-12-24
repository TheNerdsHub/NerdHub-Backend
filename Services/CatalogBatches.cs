using System.Runtime.CompilerServices;
using MongoDB.Driver;
using NerdHub.Models;

namespace NerdHub.Services;

internal static class CatalogBatches
{
    // BatchSize bounds the server cursor. Mongo can also split an individual
    // batch at its byte limit, so accumulate up to the provider's request size.
    internal static async IAsyncEnumerable<GameDetails[]> Read(
        this IFindFluent<GameDetails, GameDetails> query, int size, [EnumeratorCancellation] CancellationToken token)
    {
        query.Options.BatchSize = size;
        using var cursor = await query.ToCursorAsync(token);
        var pending = new List<GameDetails>(size);
        while (await cursor.MoveNextAsync(token))
        {
            foreach (var row in cursor.Current)
            {
                token.ThrowIfCancellationRequested();
                pending.Add(row);
                if (pending.Count == size)
                {
                    yield return pending.ToArray();
                    pending.Clear();
                }
            }
        }
        if (pending.Count > 0) yield return pending.ToArray();
    }
}
