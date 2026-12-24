using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Text;
using Microsoft.AspNetCore.Authorization;
using NerdHub.Authentication;
using MongoDB.Bson;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using MongoDB.Driver;
using NerdHub.Models;
using NerdHub.Services;

namespace NerdHub.Controllers
{
    [ApiController]
    [Route("api/[controller]")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public class QuotesController : ControllerBase
    {
        private readonly IMongoCollection<Quote> _quotes;
        private readonly ILogger<QuotesController> _logger;
        private readonly IMemoryCache _cache;

        // The website searches the entire installation unless a server is selected.
        private ActionResult? Resolve(string? requested, out string? guild)
        {
            guild = requested;
            if (Access.IsBot(User) && !ValidId(requested))
                return BadRequest("Discord requests require a guild ID.");
            if (requested != null && requested != "legacy" && !ValidId(requested))
                return BadRequest("Invalid server ID.");
            return null;
        }

        private static bool ValidId(string? value) => value != null && Regex.IsMatch(value, @"^[1-9][0-9]{0,19}\z");
        private static FilterDefinition<Quote> Archive(string? guild) =>
            guild == null ? Builders<Quote>.Filter.Empty :
                Builders<Quote>.Filter.Eq(q => q.GuildId, guild == "legacy" ? null : guild);

        public QuotesController(IMongoClient client, ILogger<QuotesController> logger, IMemoryCache cache)
        {
            _logger = logger;
            _cache = cache;
            var database = client.GetDatabase("NH-Quotes");
            _quotes = database.GetCollection<Quote>("quotes");
        }

        [Authorize(Policy = Access.AdminOrBot)]
        [HttpGet]
        [Obsolete("Use the paged quote archive.")]
        [ProducesResponseType(200)]
        [ProducesResponseType(500)]
        public async Task<IActionResult> GetAllQuotes([FromQuery] string? guildId, [FromQuery] int limit = 100)
        {
            if (Resolve(guildId, out var guild) is { } invalid) return invalid;
            _logger.LogInformation("Legacy quotes list requested");
            try
            {
                var quotes = await _quotes.Find(Archive(guild))
                    .SortByDescending(q => q.Timestamp).ThenByDescending(q => q.Id).Limit(Math.Clamp(limit, 1, 200))
                    .ToListAsync();
                return Ok(quotes);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error retrieving quotes");
                return StatusCode(500, "An error occurred while retrieving quotes");
            }
        }

        [Authorize(Policy = Access.MemberOrBot)]
        [HttpGet("page")]
        public async Task<ActionResult<PageResult<Quote>>> GetPage([FromQuery] QuoteQuery query, CancellationToken cancellationToken)
        {
            var filters = Builders<Quote>.Filter;
            if (Resolve(query.GuildId, out var guild) is { } invalid) return invalid;
            var archive = Archive(guild);
            var filter = archive;
            if (query.Quote != null)
            {
                if (!ObjectId.TryParse(query.Quote, out _)) return BadRequest("Invalid quote ID.");
                filter &= filters.Eq(quote => quote.Id, query.Quote);
            }
            if (!string.IsNullOrWhiteSpace(query.Search))
            {
                var pattern = new BsonRegularExpression(System.Text.RegularExpressions.Regex.Escape(query.Search.Trim()), "i");
                filter &= filters.Or(filters.Regex(quote => quote.QuoteText, pattern),
                    filters.Regex("quotedPersons", pattern), filters.Regex(quote => quote.Submitter, pattern));
            }

            if (query.Persons.Length > 0)
                filter &= filters.AnyIn(quote => quote.QuotedPersons, query.Persons);
            if (query.Submitters.Length > 0)
                filter &= filters.In(quote => quote.Submitter, query.Submitters);
            if (query.Channels.Length > 0)
                filter &= filters.In(quote => quote.ChannelName, query.Channels);
            if (query.From is { } from)
                filter &= filters.Gte(quote => quote.Timestamp, from.UtcDateTime);
            if (query.Before is { } before)
                filter &= filters.Lt(quote => quote.Timestamp, before.UtcDateTime);

            var direction = query.Descending ? -1 : 1;
            var sort = query.Sort switch
            {
                "submitter" => new BsonDocument("submitter", direction),
                "quotedPersons" => new BsonDocument("firstPerson", direction),
                _ => new BsonDocument("timestamp", direction)
            };
            sort.Add("_id", direction);
            var skip = (int)Math.Min((long)(Math.Max(query.Page, 1) - 1) * QuoteQuery.PageSize, int.MaxValue);
            List<Quote> results;
            if (query.Sort == "quotedPersons")
            {
                var firstPerson = new BsonDocument("$ifNull",
                    new BsonArray { new BsonDocument("$arrayElemAt", new BsonArray { "$quotedPersons", 0 }), "" });
                results = await _quotes.Aggregate()
                    .Match(filter)
                    .AppendStage<Quote>(new BsonDocument("$set", new BsonDocument("firstPerson", firstPerson)))
                    .Sort(sort)
                    .Skip(skip)
                    .Limit(QuoteQuery.PageSize + 1)
                    .AppendStage<Quote>(new BsonDocument("$unset", "firstPerson"))
                    .ToListAsync(cancellationToken);
            }
            else
            {
                results = await _quotes.Find(filter).Sort(sort).Skip(skip).Limit(QuoteQuery.PageSize + 1)
                    .ToListAsync(cancellationToken);
            }
            var hasMore = results.Count > QuoteQuery.PageSize;
            if (hasMore) results.RemoveAt(QuoteQuery.PageSize);
            long? count = query.IncludeTotal || (skip > 0 && results.Count == 0)
                ? await _quotes.CountDocumentsAsync(filter, cancellationToken: cancellationToken) : null;
            var unfiltered = count.HasValue && !ReferenceEquals(filter, archive)
                ? await _quotes.CountDocumentsAsync(archive, cancellationToken: cancellationToken) : count;
            return new PageResult<Quote>(results, count, hasMore, unfiltered);
        }

        [Authorize(Policy = Access.MemberOrBot)]
        [HttpGet("filters")]
        public async Task<IActionResult> GetFilters([FromQuery] string? guildId, CancellationToken cancellationToken)
        {
            if (Resolve(guildId, out var guild) is { } invalid) return invalid;
            return Ok(await _cache.GetOrCreateAsync($"quote-filters:{guild}", async entry =>
            {
                entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(5);
                var persons = await DistinctValues(guild, "quotedPersons", cancellationToken);
                var submitters = await DistinctValues(guild, "submitter", cancellationToken);
                var channels = await DistinctValues(guild, "channelName", cancellationToken);
                return new { persons, submitters, channels };
            }));
        }

        private void InvalidateFilters(string? guild)
        {
            _cache.Remove("quote-filters:");
            _cache.Remove($"quote-filters:{guild ?? "legacy"}");
        }

        private async Task<string[]> DistinctValues(string? guild, string field, CancellationToken cancellationToken)
        {
            using var cursor = await _quotes.DistinctAsync<string>(field, Archive(guild),
                cancellationToken: cancellationToken);
            return (await cursor.ToListAsync(cancellationToken)).Where(value => !string.IsNullOrEmpty(value))
                .Order(StringComparer.OrdinalIgnoreCase).ToArray();
        }

        [Authorize(Policy = Access.MemberOrBot)]
        [HttpGet("random")]
        [ProducesResponseType(200)]
        [ProducesResponseType(404)]
        [ProducesResponseType(500)]
        public async Task<IActionResult> GetRandomQuote([FromQuery] string? guildId)
        {
            if (Resolve(guildId, out var guild) is { } invalid) return invalid;
            try
            {
                // $sample lets the server pick, instead of counting and then skipping
                // that many documents client-side.
                var quote = await _quotes.Aggregate().Match(Archive(guild)).Sample(1).FirstOrDefaultAsync();
                if (quote is null)
                {
                    return NotFound("No quotes found");
                }

                return Ok(quote);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error retrieving random quote");
                return StatusCode(500, "An error occurred while retrieving random quote");
            }
        }

        [Authorize(Policy = Access.MemberOrBot)]
        [HttpGet("daily")]
        [ProducesResponseType(200)]
        [ProducesResponseType(404)]
        [ProducesResponseType(500)]
        public async Task<IActionResult> GetQuoteOfTheDay([FromQuery] string? guildId)
        {
            if (Resolve(guildId, out var guild) is { } invalid) return invalid;
            try
            {
                var today = DateOnly.FromDateTime(DateTime.UtcNow);
                var cacheKey = $"qotd:{guild}:{today:yyyy-MM-dd}";

                if (!_cache.TryGetValue(cacheKey, out string? cached) || cached is null)
                {
                    var ids = await _quotes.Find(Archive(guild))
                        .Project(q => q.Id)
                        .ToListAsync();

                    cached = DailySelection.PickForDay(
                        ids.Where(id => id is not null).Select(id => id!).ToList(),
                        today);

                    // Only cache a real pick. Caching "no quotes" would keep returning 404
                    // for the rest of the day even after quotes were added.
                    if (cached is not null)
                    {
                        _cache.Set(cacheKey, cached, new DateTimeOffset(
                            today.AddDays(1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero));
                    }
                }

                if (cached is null)
                {
                    return NotFound("No quotes found");
                }

                var quote = await _quotes.Find(Archive(guild) & Builders<Quote>.Filter.Eq(q => q.Id, cached)).FirstOrDefaultAsync();
                if (quote is null)
                {
                    // The chosen quote was deleted during the day.
                    _cache.Remove(cacheKey);
                    return NotFound("No quotes found");
                }

                return Ok(quote);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error retrieving quote of the day");
                return StatusCode(500, "An error occurred while retrieving quote of the day");
            }
        }

        [Authorize(Policy = Access.AdminOrBot)]
        [HttpPost]
        [ProducesResponseType(201)]
        [ProducesResponseType(400)]
        [ProducesResponseType(500)]
        public async Task<IActionResult> CreateQuote([FromBody] Quote quote, CancellationToken token)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(quote.QuoteText))
                {
                    return BadRequest("Quote text cannot be empty");
                }

                if (Resolve(quote.GuildId, out var guild) is { } invalid) return invalid;
                if (guild == "legacy") return BadRequest("Invalid server ID.");
                var now = DateTime.UtcNow;
                quote.IngestedAt = now;
                if (!Access.IsBot(User) || quote.Timestamp == default || quote.Timestamp > now.AddMinutes(1))
                    quote.Timestamp = now;

                // Existing message-keyed quotes remain valid. New captures of the same
                // Discord message share an ID, so concurrent retries can only insert once.
                if (!string.IsNullOrWhiteSpace(quote.MessageId))
                {
                    var prior = await _quotes.Find(entry => entry.GuildId == guild && entry.MessageId == quote.MessageId).FirstOrDefaultAsync(token);
                    if (prior is not null) return Ok(prior);
                    var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"nerdhub-discord-quote:{guild}:{quote.MessageId}"));
                    quote.Id = new ObjectId(hash[..12]).ToString();
                }
                else
                {
                    quote.Id = null;
                }

                try { await _quotes.InsertOneAsync(quote, cancellationToken: token); }
                catch (MongoWriteException ex) when (ex.WriteError.Category == ServerErrorCategory.DuplicateKey &&
                    !string.IsNullOrWhiteSpace(quote.MessageId))
                {
                    var existing = await _quotes.Find(entry => entry.Id == quote.Id && entry.GuildId == guild && entry.MessageId == quote.MessageId)
                        .FirstOrDefaultAsync(token);
                    if (existing is not null) return Ok(existing);
                    throw;
                }

                InvalidateFilters(guild);
                
                return CreatedAtAction(nameof(GetPage), new { quote = quote.Id, guildId = guild }, quote);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error creating quote");
                return StatusCode(500, "An error occurred while creating the quote");
            }
        }

        [Authorize(Policy = Access.Admin)]
        [HttpDelete("{id}")]
        [ProducesResponseType(204)]
        [ProducesResponseType(400)]
        [ProducesResponseType(404)]
        [ProducesResponseType(500)]
        public async Task<IActionResult> DeleteQuote(string id, [FromQuery] string? guildId)
        {
            if (Resolve(guildId, out var guild) is { } invalid) return invalid;
            if (!ObjectId.TryParse(id, out _)) return BadRequest("Invalid quote ID.");

            try
            {
                var removed = await _quotes.FindOneAndDeleteAsync(Archive(guild) & Builders<Quote>.Filter.Eq(q => q.Id, id));
                if (removed == null)
                {
                    return NotFound("Quote not found");
                }
                
                InvalidateFilters(removed.GuildId);
                var today = DateOnly.FromDateTime(DateTime.UtcNow);
                _cache.Remove($"qotd::{today:yyyy-MM-dd}");
                _cache.Remove($"qotd:{removed.GuildId ?? "legacy"}:{today:yyyy-MM-dd}");
                return NoContent();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error deleting quote with ID: {Id}", id);
                return StatusCode(500, "An error occurred while deleting the quote");
            }
        }
    }
}
