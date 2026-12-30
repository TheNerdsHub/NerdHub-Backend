using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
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
        private readonly QuoteNames _names;
        private readonly QuoteOrderCache _orders;
        private readonly DailySelection _daily;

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
        private static FilterDefinition<Quote> GuildScope(string? guild) =>
            guild == null ? Builders<Quote>.Filter.Empty :
                Builders<Quote>.Filter.Eq(q => q.GuildId, guild == "legacy" ? null : guild);

        private static FilterDefinition<Quote> Visible(string? guild, bool archived = false) =>
            GuildScope(guild) & (archived
                ? Builders<Quote>.Filter.Eq(q => q.Archived, true)
                : Builders<Quote>.Filter.Ne(q => q.Archived, true));

        // Match a complete speaker name, including old bookmarks with different capitalization.
        private static FilterDefinition<Quote> Speakers(IEnumerable<string> persons) =>
            Builders<Quote>.Filter.AnyStringIn(q => q.QuotedPersons, persons.Select(person =>
                new StringOrRegularExpression(new BsonRegularExpression(@"\A" + Regex.Escape(person.Trim()) + @"\z", "i"))));

        public QuotesController(IMongoClient client, ILogger<QuotesController> logger, IMemoryCache cache, QuoteNames names,
            QuoteOrderCache orders, DailySelection daily)
        {
            _logger = logger;
            _cache = cache;
            _names = names;
            _orders = orders;
            _daily = daily;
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
                var quotes = await _quotes.Find(Visible(guild))
                    .SortByDescending(q => q.Timestamp).ThenByDescending(q => q.Id).Limit(Math.Clamp(limit, 1, 200))
                    .ToListAsync();
                var labels = await _names.Load(HttpContext.RequestAborted);
                return Ok(quotes.Select(quote => labels.Display(quote)));
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error retrieving quotes");
                return StatusCode(500, "An error occurred while retrieving quotes");
            }
        }

        [Authorize(Policy = Access.MemberOrBot)]
        [HttpGet("page")]
        public Task<ActionResult<QuotePage>> GetPage([FromQuery] QuoteQuery query, CancellationToken cancellationToken) =>
            PageOfQuotes(query, false, cancellationToken);

        [Authorize(Policy = Access.Member)]
        [HttpGet("archived/page")]
        public Task<ActionResult<QuotePage>> GetArchivedPage([FromQuery] QuoteQuery query, CancellationToken cancellationToken) =>
            PageOfQuotes(query, true, cancellationToken);

        [Authorize(Policy = Access.Member)]
        [HttpGet("library")]
        [ProducesResponseType<QuoteLibrary>(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status304NotModified)]
        public Task<ActionResult<QuoteLibrary>> GetLibrary([FromQuery] QuoteQuery query, CancellationToken token) =>
            Library(query, false, token);

        [Authorize(Policy = Access.Member)]
        [HttpGet("archived/library")]
        [ProducesResponseType<QuoteLibrary>(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status304NotModified)]
        public Task<ActionResult<QuoteLibrary>> GetArchivedLibrary([FromQuery] QuoteQuery query, CancellationToken token) =>
            Library(query, true, token);

        private async Task<ActionResult<QuoteLibrary>> Library(QuoteQuery query, bool archived, CancellationToken token)
        {
            if (ResolveQuery(query, out var guild) is { } invalid) return invalid;
            if (query.GroupBy == null || query.Sort == QuoteQuery.SortByQuoteCount) query.GroupBy = "quotedPersons";
            var names = await _names.Load(token);
            var scope = Visible(guild, archived);
            var filter = ApplyFilters(scope, query, names);
            var quotes = await _quotes.Find(filter).SortBy(q => q.Id)
                .Project<Quote>(Builders<Quote>.Projection.Exclude(q => q.SpeakerHistory)).ToListAsync(token);
            var total = ReferenceEquals(filter, scope) ? quotes.Count : await _quotes.CountDocumentsAsync(scope, cancellationToken: token);
            var library = QuoteGrouping.Library(quotes, query, names, total);

            // Recheck permissions and the actual visible data before returning 304. An
            // edit on a different replica need not advance this process's revision.
            var bytes = JsonSerializer.SerializeToUtf8Bytes(library, JsonSerializerOptions.Web);
            var tag = new Microsoft.Net.Http.Headers.EntityTagHeaderValue($"\"{Convert.ToHexString(SHA256.HashData(bytes))}\"", isWeak: true);
            return File(bytes, "application/json", lastModified: null, entityTag: tag);
        }

        private ActionResult? ResolveQuery(QuoteQuery query, out string? guild)
        {
            if (Resolve(query.GuildId, out guild) is { } invalid) return invalid;
            if (query.GroupBy is not (null or "quotedPersons" or "submitter" or "channel"))
                return BadRequest("Invalid quote grouping.");
            if (query.SpeakerGroups.Length > 0 && (Access.IsBot(User) || query.SpeakerGroups.Any(id => !ObjectId.TryParse(id, out _))))
                return BadRequest("Invalid speaker group filter.");
            if (query.Quote != null && !ObjectId.TryParse(query.Quote, out _))
                return BadRequest("Invalid quote ID.");
            return null;
        }

        private static FilterDefinition<Quote> ApplyFilters(FilterDefinition<Quote> filter, QuoteQuery query, QuoteLabels names)
        {
            var filters = Builders<Quote>.Filter;
            if (query.Quote != null)
                filter &= filters.Eq(quote => quote.Id, query.Quote);
            if (!string.IsNullOrWhiteSpace(query.Search))
            {
                var search = query.Search.Trim();
                var pattern = new BsonRegularExpression(Regex.Escape(search), "i");
                var match = filters.Or(filters.Regex(quote => quote.QuoteText, pattern),
                    filters.Regex("quotedPersons", pattern), filters.Regex(quote => quote.Submitter, pattern));
                var aliases = names.MatchingAliases(search).ToArray();
                if (aliases.Length > 0) match |= Speakers(aliases);
                var ids = names.Loggers.Where(pair => pair.Value.Contains(search, StringComparison.OrdinalIgnoreCase))
                    .Select(pair => pair.Key).ToArray();
                if (ids.Length > 0) match |= filters.In(quote => quote.DiscordUserId, ids);
                filter &= match;
            }

            if (names.SelectedSpeakers(query) is { } selected)
                filter &= Speakers(names.Originals(selected));
            if (query.Submitters.Length > 0)
            {
                var submitters = filters.In(quote => quote.Submitter, query.Submitters);
                // A Discord display name can be reused by an unrelated account. For a
                // linked ID, match the same label shown by the facet and on the card.
                if (names.Loggers.Count > 0) submitters &= filters.Nin(quote => quote.DiscordUserId, names.Loggers.Keys);
                var ids = names.Loggers.Where(pair => query.Submitters.Contains(pair.Value)).Select(pair => pair.Key).ToArray();
                if (ids.Length > 0) submitters |= filters.In(quote => quote.DiscordUserId, ids);
                filter &= submitters;
            }
            if (query.Channels.Length > 0)
                filter &= filters.In(quote => quote.ChannelName, query.Channels);
            if (query.From is { } from)
                filter &= filters.Gte(quote => quote.Timestamp, from.UtcDateTime);
            if (query.Before is { } before)
                filter &= filters.Lt(quote => quote.Timestamp, before.UtcDateTime);
            return filter;
        }

        private async Task<ActionResult<QuotePage>> PageOfQuotes(QuoteQuery query, bool archived, CancellationToken cancellationToken)
        {
            if (ResolveQuery(query, out var guild) is { } invalid) return invalid;
            if (query.Sort == QuoteQuery.SortByQuoteCount && query.Quote == null)
                query.GroupBy = "quotedPersons";
            var names = await _names.Load(cancellationToken, includeGroups: !Access.IsBot(User));
            var archive = Visible(guild, archived);
            var filter = ApplyFilters(archive, query, names);
            var filters = Builders<Quote>.Filter;

            var skip = (int)Math.Min((long)(Math.Max(query.Page, 1) - 1) * QuoteQuery.PageSize, int.MaxValue);
            if (query.GroupBy != null || (query.Sort == "submitter" && names.Loggers.Count > 0) ||
                (query.Sort == "quotedPersons" && names.HasAliases))
            {
                var all = ReferenceEquals(filter, archive);
                // Header eviction can happen before the next local write. An order
                // built from old headers must not outlive the snapshot it describes.
                var snapshot = all ? await Headers(guild, archived, cancellationToken) : null;
                var revision = snapshot?.Revision ?? CurrentRevision;
                var session = Access.IsBot(User) ? null :
                    (await HttpContext.AuthenticateAsync()).Properties?.GetString("sessionId");
                var key = QuoteOrderCache.Key(User, session, snapshot?.Id ?? revision, archived, query, names);
                var result = _orders.Get(key);
                if (result == null)
                {
                    var headers = snapshot?.Items ?? await ReadHeaders(filter, cancellationToken);
                    result = new(headers.Count, QuoteGrouping.Order(headers, query, names));
                    if (_cache.Get<Guid>(FilterRevision) == revision) _orders.Store(key, result);
                }
                var (total, order) = result;
                var window = order.Skip(skip).Take(QuoteQuery.PageSize).ToList();
                var selected = window.Count == 0 ? [] : await _quotes
                    .Find(filter & filters.In(q => q.Id, window.Select(item => item.Id))).ToListAsync(cancellationToken);
                var byId = selected.ToDictionary(q => q.Id!);
                var items = window.Where(item => byId.ContainsKey(item.Id))
                    .Select(item => names.Display(byId[item.Id], item.Group)).ToList();
                var includeTotal = query.IncludeTotal || (skip > 0 && window.Count == 0);
                return new QuotePage(items, includeTotal ? total : null, order.Count > (long)skip + window.Count,
                    !includeTotal ? null : all ? total : await _quotes.CountDocumentsAsync(archive, cancellationToken: cancellationToken),
                    includeTotal ? order.Count : null);
            }

            var direction = query.Descending ? -1 : 1;
            var sort = query.Sort switch
            {
                "submitter" => new BsonDocument("submitter", direction),
                "quotedPersons" => new BsonDocument("firstPerson", direction),
                _ => new BsonDocument("timestamp", direction)
            };
            sort.Add("_id", direction);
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
            return new QuotePage(results.Select(quote => names.Display(quote)).ToList(), count, hasMore, unfiltered);
        }

        [Authorize(Policy = Access.MemberOrBot)]
        [HttpGet("filters")]
        public Task<IActionResult> GetFilters([FromQuery] string? guildId, CancellationToken cancellationToken) =>
            QuoteFilters(guildId, false, cancellationToken);

        [Authorize(Policy = Access.Member)]
        [HttpGet("archived/filters")]
        public Task<IActionResult> GetArchivedFilters([FromQuery] string? guildId, CancellationToken cancellationToken) =>
            QuoteFilters(guildId, true, cancellationToken);

        internal const string FilterRevision = "quote-filter-revision";
        private Guid CurrentRevision => _cache.GetOrCreate(FilterRevision, _ => Guid.NewGuid());

        private async Task<IActionResult> QuoteFilters(string? guildId, bool archived, CancellationToken cancellationToken)
        {
            if (Resolve(guildId, out var guild) is { } invalid) return invalid;
            var headers = (await Headers(guild, archived, cancellationToken)).Items;
            var names = await _names.Load(cancellationToken, includeGroups: !Access.IsBot(User));
            static string[] Distinct(IEnumerable<string> labels) => labels.Where(label => !string.IsNullOrEmpty(label))
                .Distinct().Order(StringComparer.OrdinalIgnoreCase).ToArray();
            var persons = Distinct(headers.SelectMany(entry => entry.Persons).Select(names.Speaker));
            var submitters = Distinct(headers.Select(entry => names.Logger(entry.DiscordUserId, entry.Submitter)));
            var channels = Distinct(headers.Select(entry => entry.Channel));
            // Reveal only groups represented in this archive and server. The full
            // membership list, including inactive speakers, stays in the admin API.
            var speakerGroups = persons.Select(names.GroupFor).OfType<SpeakerGroup>().DistinctBy(group => group.Id)
                .OrderBy(group => group.Name, StringComparer.OrdinalIgnoreCase)
                .Select(group => new { group.Id, group.Name }).ToArray();
            if (speakerGroups.Length == 0) return Ok(new { persons, submitters, channels });
            return Ok(new { persons, submitters, channels, speakerGroups });
        }

        private Task<List<QuoteHeader>> ReadHeaders(FilterDefinition<Quote> scope, CancellationToken token) =>
            _quotes.Find(scope).Project(q => new QuoteHeader(q.Id!, q.Timestamp, q.QuotedPersons,
                q.Submitter, q.DiscordUserId, q.ChannelName)).ToListAsync(token);

        private sealed record CachedHeaders(Guid Revision, List<QuoteHeader> Items)
        {
            public Guid Id { get; } = Guid.NewGuid();
        }

        private async Task<CachedHeaders> Headers(string? guild, bool archived, CancellationToken token)
        {
            // Share one lightweight projection between filters and the unfiltered grid.
            // A bulk edit can span servers. Invalidate all scopes, including in-flight reads.
            var key = ("quote-headers", guild, archived);
            var revision = CurrentRevision;
            if (_cache.TryGetValue<CachedHeaders>(key, out var cached) && cached?.Revision == revision) return cached;
            var snapshot = new CachedHeaders(revision, await ReadHeaders(Visible(guild, archived), token));
            if (snapshot.Items.Count > 0 && _cache.Get<Guid>(FilterRevision) == revision)
                _cache.Set(key, snapshot, TimeSpan.FromMinutes(5));
            return snapshot;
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
                var quote = await _quotes.Aggregate().Match(Visible(guild)).Sample(1).FirstOrDefaultAsync();
                if (quote is null)
                {
                    return NotFound("No quotes found");
                }

                return Ok((await _names.Load(HttpContext.RequestAborted)).Display(quote));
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
                var quote = await Daily(guild, HttpContext.RequestAborted);
                if (quote is null) return NotFound("No quotes found");
                if (Access.IsBot(User) && DailyPoster.Candidate(quote))
                    Response.Headers[DailyPoster.VersionHeader] = DailyPoster.Version(quote);
                return Ok(quote);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error retrieving quote of the day");
                return StatusCode(500, "An error occurred while retrieving quote of the day");
            }
        }

        private async Task<Quote?> Daily(string? guild, CancellationToken token)
        {
            var quote = await _daily.Get(guild, Visible(guild), token);
            return quote == null ? null : (await _names.Load(token)).Display(quote);
        }

        [Authorize(AuthenticationSchemes = Access.BotScheme)]
        [HttpGet("daily/poster")]
        [ProducesResponseType(typeof(FileContentResult), 200, "image/jpeg")]
        [ProducesResponseType(204)]
        [ProducesResponseType(400)]
        [ProducesResponseType(404)]
        [ProducesResponseType(409)]
        public async Task<IActionResult> GetDailyPoster([FromQuery] string? guildId,
            [FromHeader(Name = DailyPoster.VersionHeader)] string? version, CancellationToken token)
        {
            if (Resolve(guildId, out var guild) is { } invalid) return invalid;
            if (version?.Length != 64) return BadRequest("Send the version returned with the daily quote.");

            // Re-read both the active pick and its resolved names before touching the cache.
            var quote = await Daily(guild, token);
            if (quote == null) return NotFound("No quotes found");
            if (!DailyPoster.Candidate(quote) || DailyPoster.Version(quote) != version)
                return Conflict("The daily quote changed.");
            try
            {
                var bytes = await DailyPoster.Get(quote, version, _cache, token);
                return bytes == null ? NoContent() : File(bytes, "image/jpeg");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning("Daily quote poster unavailable ({Error}).", ex.GetType().Name);
                return NoContent();
            }
        }

        [Authorize(Policy = Access.Admin)]
        [HttpGet("selection")]
        public async Task<IActionResult> GetSelection([FromQuery] string? person, [FromQuery] string? guildId,
            [FromQuery] bool archived, CancellationToken token)
        {
            if (string.IsNullOrWhiteSpace(person)) return BadRequest("A speaker name is required.");
            return await GetVisibleSelection(new QuoteQuery { GuildId = guildId, Persons = [person] }, archived, token);
        }

        [Authorize(Policy = Access.Admin)]
        [HttpGet("selection/visible")]
        public async Task<IActionResult> GetVisibleSelection([FromQuery] QuoteQuery query, [FromQuery] bool archived,
            CancellationToken token)
        {
            if (ResolveQuery(query, out var guild) is { } invalid) return invalid;
            // Take one ID per matching document before grouping or paging. Later arrivals stay unselected.
            var filter = ApplyFilters(Visible(guild, archived), query, await _names.Load(token));
            var ids = await _quotes.Find(filter).Project(q => q.Id).ToListAsync(token);
            return Ok(ids);
        }

        [Authorize(Policy = Access.Admin)]
        [HttpPut("archive")]
        public async Task<IActionResult> SetArchived([FromBody] QuoteArchiveRequest request, [FromQuery] string? guildId,
            CancellationToken token)
        {
            if (Resolve(guildId, out var guild) is { } invalid) return invalid;
            if (request.Archived is not { } archived || request.Ids is not { Length: > 0 } ||
                request.Ids.Any(id => !ObjectId.TryParse(id, out _)))
                return BadRequest("Provide valid quote IDs and the desired archive state.");

            var filter = Visible(guild, !archived) &
                Builders<Quote>.Filter.In(q => q.Id, request.Ids.Distinct(StringComparer.OrdinalIgnoreCase));
            var change = archived ? Builders<Quote>.Update.Set(q => q.Archived, true)
                : Builders<Quote>.Update.Unset(q => q.Archived);
            var result = await _quotes.UpdateManyAsync(filter, change, cancellationToken: token);
            _cache.Remove(FilterRevision);
            return Ok(new { changed = result.ModifiedCount });
        }

        // A retry must never reveal the archived quote to Discord or change its visibility.
        private IActionResult Duplicate(Quote quote) => quote.Archived ? Ok() : Ok(quote);

        [Authorize(Policy = Access.AdminOrBot)]
        [HttpPost]
        [ProducesResponseType(200)]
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
                    if (prior is not null) return Duplicate(prior);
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
                    if (existing is not null) return Duplicate(existing);
                    throw;
                }

                _cache.Remove(FilterRevision);
                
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
                var removed = await _quotes.FindOneAndDeleteAsync(GuildScope(guild) & Builders<Quote>.Filter.Eq(q => q.Id, id));
                if (removed == null)
                {
                    return NotFound("Quote not found");
                }
                
                _cache.Remove(FilterRevision);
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
