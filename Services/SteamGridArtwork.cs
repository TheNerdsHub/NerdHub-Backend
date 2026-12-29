using System.Globalization;
using Microsoft.Extensions.Caching.Memory;
using MongoDB.Bson;
using NerdHub.Models;

namespace NerdHub.Services;

// Only a preview that was served to this editor can become a saved image. The
// short-lived cache pins the exact WebP bytes reviewed, even if the CDN changes.
public sealed class SteamGridArtwork(IHttpClientFactory clients, IConfiguration configuration) : IDisposable
{
    private readonly string? _key = configuration["SteamGridDb:ApiKey"]?.Trim();
    internal bool Enabled => !string.IsNullOrEmpty(_key);
    private readonly MemoryCache _cache = new(new MemoryCacheOptions { SizeLimit = 48 * 1024 * 1024 });
    private readonly SemaphoreSlim _downloads = new(4);
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(20);

    internal sealed record Context(string? Subject, ObjectId Edition, long Revision, int? AppId);
    internal sealed record Match(SteamGrid.Game Game, string MatchToken);
    internal sealed record Choice(int Id, string Author, string PreviewToken);
    private sealed record SearchMatch(Context Editor, SteamGrid.Game Game);
    private sealed record Ticket(Context Editor, SteamGrid.Slot Slot, SteamGrid.Image Image)
    {
        internal readonly SemaphoreSlim Gate = new(1);
    }
    internal sealed record Preview(GameCover.Result Cover, ImageCredit Credit);

    private string Remember<T>(T value)
    {
        var key = Guid.NewGuid().ToString("N");
        _cache.Set(key, value, new MemoryCacheEntryOptions { Size = 2048, AbsoluteExpirationRelativeToNow = Lifetime });
        return key;
    }

    internal async Task<Match[]> Search(Context editor, string title, CancellationToken token)
    {
        using var client = clients.CreateClient("steamgriddb");
        var results = await new SteamGrid(client, _key).Search(title, token);
        return results.Select(item => new Match(item, Remember(new SearchMatch(editor, item)))).ToArray();
    }

    internal async Task<SteamGrid.Page<Choice>> Options(Context editor, SteamGrid.Slot slot, string? matchToken,
        CancellationToken token, int page = 0)
    {
        using var client = clients.CreateClient("steamgriddb");
        var api = new SteamGrid(client, _key);
        SteamGrid.Page<SteamGrid.Image> images;
        if (matchToken != null)
        {
            if (!_cache.TryGetValue<SearchMatch>(matchToken, out var match) || match?.Editor != editor)
                throw new InvalidDataException("Search again and select the matching SteamGridDB game for this edition.");
            images = await api.ForTitle([match.Game], match.Game.Id, slot, token, page);
        }
        else if (editor.AppId is > 0)
            images = await api.ForSteam(editor.AppId.Value, slot, token, page);
        else throw new InvalidDataException("Search for a SteamGridDB game and choose the matching edition.");
        var options = images.Items.Select(image => new Choice(image.Id, image.Author, Remember(new Ticket(editor, slot, image))));
        return new(options.ToArray(), images.HasMore, images.FilterInfo);
    }

    private Ticket? Find(string? subject, ObjectId id, string key) =>
        Enabled && key.Length == 32 && _cache.TryGetValue<Ticket>(key, out var entry) &&
        entry != null && entry.Editor.Subject == subject && entry.Editor.Edition == id ? entry : null;

    internal async Task<Preview?> Load(string? subject, ObjectId id, string key, CancellationToken token)
    {
        if (Find(subject, id, key) is not { } ticket) return null;
        await ticket.Gate.WaitAsync(token);
        try
        {
            if (_cache.TryGetValue<Preview>("preview:" + key, out var loaded)) return loaded;
            using var client = clients.CreateClient("steamgriddb");
            var image = ticket.Image;
            await _downloads.WaitAsync(token);
            GameCover.Result cover;
            try { cover = await new SteamGrid(client, _key).Download(image, ticket.Slot, token); }
            finally { _downloads.Release(); }
            var credit = new ImageCredit("SteamGridDB", image.Id.ToString(CultureInfo.InvariantCulture),
                cover.Width, cover.Height)
            {
                Author = image.Author,
                SteamGridType = ticket.Slot == SteamGrid.Slot.Hero ? "hero" : null
            };
            return _cache.Set("preview:" + key, new Preview(cover, credit), new MemoryCacheEntryOptions
                { Size = cover.Bytes.Length + 512, AbsoluteExpirationRelativeToNow = Lifetime });
        }
        finally { ticket.Gate.Release(); }
    }

    internal (Preview Result, int? AppId) Select(string? subject, ObjectId id, long revision, SteamGrid.Slot slot, string key)
    {
        if (Find(subject, id, key) is { } ticket && ticket.Editor.Revision == revision &&
            (ticket.Slot == slot || ticket.Slot == SteamGrid.Slot.Hero && slot == SteamGrid.Slot.Header) &&
            _cache.TryGetValue<Preview>("preview:" + key, out var result) && result != null)
            return (result, ticket.Editor.AppId);
        throw new InvalidDataException("Refresh SteamGridDB artwork and review the image for this edition again before saving.");
    }

    public void Dispose()
    {
        _cache.Dispose();
        _downloads.Dispose();
    }
}
