using Microsoft.AspNetCore.Authorization;
using NerdHub.Authentication;
using Microsoft.AspNetCore.Mvc;
using MongoDB.Driver;
using NerdHub.Models;

namespace NerdHub.Controllers
{
    [ApiController]
    [Route("api/[controller]")]
    public class QuoteCategoriesController : ControllerBase
    {
        private readonly IMongoCollection<QuoteCategory> _quoteCategories;
        private readonly ILogger<QuoteCategoriesController> _logger;

        public QuoteCategoriesController(IMongoClient client, ILogger<QuoteCategoriesController> logger)
        {
            _logger = logger;
            var database = client.GetDatabase("NH-Quotes");
            _quoteCategories = database.GetCollection<QuoteCategory>("quote-categories");
        }

        [Authorize(Policy = Access.AdminOrBot)]
        [HttpGet]
        [ProducesResponseType(200)]
        [ProducesResponseType(500)]
        public async Task<IActionResult> GetQuoteCategories()
        {
            try
            {
                var categories = await _quoteCategories.Find(_ => true)
                    .SortByDescending(c => c.UpdatedAt).ThenByDescending(c => c.Id)
                    .ToListAsync();
                return Ok(categories.DistinctBy(c => c.GuildId));
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error retrieving quote categories");
                return StatusCode(500, "An error occurred while retrieving quote categories");
            }
        }

        [Authorize(Policy = Access.AdminOrBot)]
        [HttpPost]
        [ProducesResponseType(201)]
        [ProducesResponseType(400)]
        [ProducesResponseType(500)]
        public async Task<IActionResult> CreateQuoteCategory([FromBody] QuoteCategory category)
        {
            try
            {
                if (!System.Text.RegularExpressions.Regex.IsMatch(category.GuildId, @"^[1-9][0-9]{0,19}\z") || string.IsNullOrWhiteSpace(category.CategoryId) ||
                    category.ChannelType is not (null or "single" or "category"))
                {
                    return BadRequest("A guild, channel ID, and valid monitoring type are required.");
                }

                // Resolve historical duplicates by newest record, also used by GET.
                // A previously unseen guild has a deterministic ObjectId. Concurrent
                // first writes therefore upsert the same unique _id.
                var current = await _quoteCategories.Find(c => c.GuildId == category.GuildId)
                    .SortByDescending(c => c.UpdatedAt).ThenByDescending(c => c.Id).FirstOrDefaultAsync();
                category.Id = current?.Id ?? category.GuildId.PadLeft(24, '0');
                category.CreatedAt = category.UpdatedAt = DateTime.UtcNow;
                var filter = Builders<QuoteCategory>.Filter.Where(row => row.Id == category.Id && row.GuildId == category.GuildId);
                var update = Builders<QuoteCategory>.Update
                    .SetOnInsert(row => row.CreatedAt, category.CreatedAt)
                    .Set(row => row.CategoryId, category.CategoryId)
                    .Set(row => row.CategoryName, category.CategoryName)
                    .Set(row => row.ChannelType, category.ChannelType)
                    .Set(row => row.UpdatedAt, category.UpdatedAt);
                QuoteCategory? previous;
                try
                {
                    previous = await _quoteCategories.FindOneAndUpdateAsync(filter, update,
                        new FindOneAndUpdateOptions<QuoteCategory> { IsUpsert = true, ReturnDocument = ReturnDocument.Before });
                }
                catch (MongoCommandException error) when (error.Code == 11000)
                {
                    // Another request can insert this _id after the upsert's lookup.
                    // Retry only as an update of the same guild, never a second insert.
                    previous = await _quoteCategories.FindOneAndUpdateAsync(filter, update);
                    if (previous == null) throw;
                }
                if (previous != null)
                {
                    category.CreatedAt = previous.CreatedAt;
                    return Ok(category);
                }
                return CreatedAtAction(nameof(GetQuoteCategories), new { id = category.Id }, category);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error creating quote category");
                return StatusCode(500, "An error occurred while creating the quote category");
            }
        }

        [Authorize(Policy = Access.AdminOrBot)]
        [HttpGet("guild/{guildId}")]
        [ProducesResponseType(200)]
        [ProducesResponseType(404)]
        [ProducesResponseType(500)]
        public async Task<IActionResult> GetQuoteCategoryByGuild(string guildId)
        {
            try
            {
                var category = await _quoteCategories.Find(c => c.GuildId == guildId)
                    .SortByDescending(c => c.UpdatedAt).ThenByDescending(c => c.Id).FirstOrDefaultAsync();
                
                if (category == null)
                {
                    return NotFound("No quote category found for this guild");
                }
                
                return Ok(category);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error retrieving quote category for guild: {GuildId}", guildId);
                return StatusCode(500, "An error occurred while retrieving quote category");
            }
        }

        [Authorize(Policy = Access.AdminOrBot)]
        [HttpDelete("guild/{guildId}")]
        [ProducesResponseType(204)]
        [ProducesResponseType(404)]
        [ProducesResponseType(500)]
        public async Task<IActionResult> DeleteQuoteCategoryByGuild(string guildId)
        {
            try
            {
                var result = await _quoteCategories.DeleteManyAsync(c => c.GuildId == guildId);
                if (result.DeletedCount == 0)
                {
                    return NotFound("Quote category not found for this guild");
                }
                
                return NoContent();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error deleting quote category for guild: {GuildId}", guildId);
                return StatusCode(500, "An error occurred while deleting the quote category");
            }
        }
    }
}
