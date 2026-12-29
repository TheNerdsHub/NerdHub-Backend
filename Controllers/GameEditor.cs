using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Driver;
using NerdHub.Authentication;
using NerdHub.Models;
using NerdHub.Services;

namespace NerdHub.Controllers;

public sealed partial class ManualGamesController
{
    [HttpGet("by-id/{id}/editor")]
    [Authorize(Policy = Access.Admin)]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> Editor(string id, CancellationToken token)
    {
        if (!ObjectId.TryParse(id, out var gameId)) return NotFound();
        var state = await merges.Read(token);
        var game = await _games.Aggregate().Match(row => row.Id == gameId)
            .AppendStage<GameDetails>(new BsonDocument("$set", new BsonDocument
            {
                { "manualFields", GameFieldSync.ManualNames },
                { "headerImage", GameFieldSync.HeaderUrl }
            }))
            .Project<GameDetails>(Builders<GameDetails>.Projection.Exclude(item => item.ManualCover)
                .Exclude(item => item.ManualPortrait)).FirstOrDefaultAsync(token);
        if (game == null) return NotFound();
        // Keep editions separate, including the accounts and supported systems the combined view merges.
        game.OwnerPlatforms = GameOwnershipMerge.Platforms([game]);
        var map = platforms.Current;
        var storeLinksCleared = Storefront.Cleared(game);
        var excludedStoreIds = game.ExcludedStoreIds ?? [];
        game.Storefronts = Storefront.ForEdition(game, map);
        var defaults = new Dictionary<string, JsonElement?>();
        if (game.ProviderDefaults is { ElementCount: > 0 } stored)
        {
            var original = BsonSerializer.Deserialize<GameDetails>(stored);
            if (original.Storefronts != null)
            {
                // Resolve the automatic links just as they would look after
                // restoring this field on the currently selected edition.
                original.Storefronts = Storefront.ForEdition(new GameDetails
                    { PlatformName = game.PlatformName, Storefronts = original.Storefronts }, map);
                if (storeLinksCleared)
                    excludedStoreIds = (original.Storefronts ?? []).Select(row => row.StoreId).OfType<string>().Distinct().ToArray();
            }
            var values = JsonSerializer.SerializeToElement(new GameDetailResponse(original), JsonDefaults.CreateResponseOptions());
            foreach (var field in GameFieldSync.Editable)
            {
                if (!stored.Contains(field) || game.ManualFields?.Contains(field) != true ||
                    field == "name" && string.IsNullOrWhiteSpace(original.Name)) continue;
                defaults[field] = values.TryGetProperty(field, out var property) ? property : null;
            }
        }
        return Ok(new
        {
            rootId = state.Root(gameId).ToString(), edition = new GameDetailResponse(game, includeOwners: true),
            manualFields = game.ManualFields ?? [], sources = game.FieldSources ?? [], defaults, excludedStoreIds, storeLinksCleared,
            steamIgdbStatus = game.SteamIgdbReviewStatus, game.SteamIgdbCandidates,
            game.HeaderArt, game.PortraitArt, igdbEnabled = igdb.Enabled, steamGridDbEnabled = steamGrid.Enabled
        });
    }

    private async Task<FilterDefinition<GameDetails>> PrepareImages(ObjectId id, GameDetailsEdit edit,
        BsonDocument fields, List<string> manual, CancellationToken token)
    {
        var filter = Builders<GameDetails>.Filter;
        var expected = filter.Empty;
        var choices = new[] { edit.Header, edit.Portrait }.OfType<ImageEdit>().Where(image => image.Action == "select").ToArray();
        ArtCandidate[] candidates = [];
        if (choices.Length > 0)
        {
            if (!igdb.Enabled || choices[0].IgdbId is not > 0 || choices.Any(image => image.IgdbId != choices[0].IgdbId))
                throw new InvalidDataException("Choose images from the linked IGDB title.");
            var linked = choices[0].IgdbId!.Value;
            expected = filter.Eq(game => game.IgdbId, linked);
            if (!await _games.Find(filter.Eq(game => game.Id, id) & expected).AnyAsync(token))
                throw new InvalidDataException("Review the current IGDB match before selecting artwork.");
            var match = await igdb.Art(linked, token);
            if (match != null) candidates = GameArtwork.Candidates(match);
        }

        void Apply(ImageEdit? image, string field, string credit, string binary, string slot)
        {
            if (image == null) return;
            manual.Add(field);
            fields[binary] = "$$REMOVE";
            void SaveLocal(GameCover.Result result, ImageCredit origin)
            {
                var url = Url.Action(nameof(GetCover), new { id = id.ToString(), slot, v = ObjectId.GenerateNewId().ToString() });
                fields[field] = LibraryGame.Literal(url!);
                fields[credit] = LibraryGame.Literal(origin.ToBsonDocument());
                fields[binary] = LibraryGame.Literal(new BsonBinaryData(result.Bytes));
            }
            switch (image)
            {
                case { Action: "remove", Upload: null, ImageId: null, IgdbId: null }:
                    fields[field] = "$$REMOVE";
                    fields[credit] = "$$REMOVE";
                    break;
                case { Action: "upload", Upload: { } bytes, ImageId: null, IgdbId: null }:
                    using (var input = new MemoryStream(bytes, writable: false))
                    {
                        var result = GameCover.Encode(input, bytes.Length, token);
                        SaveLocal(result, new ImageCredit("Upload", null, result.Width, result.Height));
                    }
                    break;
                case { Action: "steamgriddb", Upload: null, ImageId: { Length: 32 } preview, IgdbId: null }:
                    var selected = steamGrid.Select(User.FindFirst("sub")?.Value, id, edit.ExpectedRevision,
                        slot == "header" ? SteamGrid.Slot.Header : SteamGrid.Slot.Cover, preview);
                    expected &= filter.Eq(game => game.Appid, selected.AppId);
                    SaveLocal(selected.Result.Cover, selected.Result.Credit);
                    break;
                case { Action: "select", Upload: null, ImageId: not null }:
                    var item = candidates.FirstOrDefault(candidate => candidate.ImageId == image.ImageId);
                    if (item == null || slot == "portrait" && item.Source != GameArtwork.Cover && item.Width >= item.Height)
                        throw new InvalidDataException("This image is no longer available for the selected slot. Review the alternatives again.");
                    fields[field] = LibraryGame.Literal(item.Url);
                    var origin = new ImageCredit(item.Source, item.ImageId, item.Width, item.Height) { IgdbId = image.IgdbId };
                    fields[credit] = LibraryGame.Literal(origin.ToBsonDocument());
                    break;
                default: throw new InvalidDataException("Choose an upload, a provider image, or remove the image.");
            }
        }
        Apply(edit.Header, "headerImage", "headerArt", "manualCover", "header");
        Apply(edit.Portrait, "portraitImage", "portraitArt", "manualPortrait", "portrait");
        return expected;
    }
}
