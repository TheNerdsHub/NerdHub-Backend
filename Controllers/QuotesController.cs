using System.Security.Cryptography;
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
    public class QuotesController : ControllerBase
    {
        private readonly IMongoCollection<Quote> _quotes;
        private readonly ILogger<QuotesController> _logger;
        private readonly IMemoryCache _cache;

        public QuotesController(IMongoClient client, ILogger<QuotesController> logger, IMemoryCache cache)
        {
            _logger = logger;
            _cache = cache;
            var database = client.GetDatabase("NH-Quotes");
            _quotes = database.GetCollection<Quote>("quotes");
        }

        [Authorize(Policy = Access.MemberOrBot)]
        [HttpGet]
        [Obsolete("Use the paged quote archive.")]
        [ProducesResponseType(200)]
        [ProducesResponseType(500)]
        public async Task<IActionResult> GetAllQuotes()
        {
            try
            {
                var quotes = await _quotes.Find(_ => true)
                    .SortByDescending(q => q.Timestamp)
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
        public async Task<PageResult<Quote>> GetPage([FromQuery] QuoteQuery query, CancellationToken cancellationToken)
        {
            var filters = Builders<Quote>.Filter;
            var filter = filters.Empty;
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
            long? count = query.IncludeTotal
                ? await _quotes.CountDocumentsAsync(filter, cancellationToken: cancellationToken) : null;
            return new PageResult<Quote>(results, count, hasMore);
        }

        [Authorize(Policy = Access.MemberOrBot)]
        [HttpGet("filters")]
        public async Task<object> GetFilters(CancellationToken cancellationToken)
        {
            return (await _cache.GetOrCreateAsync("quote-filters", async entry =>
            {
                entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(5);
                var persons = await DistinctValues("quotedPersons", cancellationToken);
                var submitters = await DistinctValues("submitter", cancellationToken);
                var channels = await DistinctValues("channelName", cancellationToken);
                return new { persons, submitters, channels };
            }))!;
        }

        private async Task<string[]> DistinctValues(string field, CancellationToken cancellationToken)
        {
            using var cursor = await _quotes.DistinctAsync<string>(field, Builders<Quote>.Filter.Empty,
                cancellationToken: cancellationToken);
            return (await cursor.ToListAsync(cancellationToken)).Where(value => !string.IsNullOrEmpty(value))
                .Order(StringComparer.OrdinalIgnoreCase).ToArray();
        }

        [Authorize(Policy = Access.MemberOrBot)]
        [HttpGet("random")]
        [ProducesResponseType(200)]
        [ProducesResponseType(404)]
        [ProducesResponseType(500)]
        public async Task<IActionResult> GetRandomQuote()
        {
            try
            {
                // $sample lets the server pick, instead of counting and then skipping
                // that many documents client-side.
                var quote = await _quotes.Aggregate().Sample(1).FirstOrDefaultAsync();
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
        public async Task<IActionResult> GetQuoteOfTheDay()
        {
            try
            {
                var today = DateOnly.FromDateTime(DateTime.UtcNow);
                var cacheKey = $"qotd:{today:yyyy-MM-dd}";

                if (!_cache.TryGetValue(cacheKey, out string? cached) || cached is null)
                {
                    var ids = await _quotes.Find(_ => true)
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

                var quote = await _quotes.Find(q => q.Id == cached).FirstOrDefaultAsync();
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

                var now = DateTime.UtcNow;
                quote.IngestedAt = now;
                if (!Access.IsBot(User) || quote.Timestamp == default || quote.Timestamp > now.AddMinutes(1))
                    quote.Timestamp = now;

                // Existing message-keyed quotes remain valid. New captures of the same
                // Discord message share an ID, so concurrent retries can only insert once.
                if (!string.IsNullOrWhiteSpace(quote.MessageId))
                {
                    var prior = await _quotes.Find(entry => entry.MessageId == quote.MessageId).FirstOrDefaultAsync(token);
                    if (prior is not null) return Ok(prior);
                    var hash = SHA256.HashData(Encoding.UTF8.GetBytes("nerdhub-discord-quote:" + quote.MessageId));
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
                    var existing = await _quotes.Find(entry => entry.Id == quote.Id && entry.MessageId == quote.MessageId)
                        .FirstOrDefaultAsync(token);
                    if (existing is not null) return Ok(existing);
                    throw;
                }

                _cache.Remove("quote-filters");
                
                return CreatedAtAction(nameof(GetAllQuotes), new { id = quote.Id }, quote);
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
        public async Task<IActionResult> DeleteQuote(string id)
        {
            if (!ObjectId.TryParse(id, out _)) return BadRequest("Invalid quote ID.");

            try
            {
                var result = await _quotes.DeleteOneAsync(q => q.Id == id);
                if (result.DeletedCount == 0)
                {
                    return NotFound("Quote not found");
                }
                
                _cache.Remove("quote-filters");
                _cache.Remove($"qotd:{DateOnly.FromDateTime(DateTime.UtcNow):yyyy-MM-dd}");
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
