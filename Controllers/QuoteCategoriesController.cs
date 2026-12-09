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
                    .SortByDescending(c => c.UpdatedAt)
                    .ToListAsync();
                return Ok(categories);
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
                if (string.IsNullOrWhiteSpace(category.GuildId) || string.IsNullOrWhiteSpace(category.CategoryId) ||
                    category.ChannelType is not (null or "single" or "category"))
                {
                    return BadRequest("A guild, channel ID, and valid monitoring type are required.");
                }

                var now = DateTime.UtcNow;
                var existing = await _quoteCategories.FindOneAndUpdateAsync(
                    current => current.GuildId == category.GuildId,
                    Builders<QuoteCategory>.Update
                        .Set(current => current.CategoryId, category.CategoryId)
                        .Set(current => current.CategoryName, category.CategoryName)
                        .Set(current => current.ChannelType, category.ChannelType)
                        .Set(current => current.UpdatedAt, now),
                    new FindOneAndUpdateOptions<QuoteCategory>
                    {
                        Sort = Builders<QuoteCategory>.Sort.Descending(current => current.UpdatedAt),
                        ReturnDocument = ReturnDocument.After
                    });
                if (existing is not null) return Ok(existing);

                category.CreatedAt = now;
                category.UpdatedAt = now;
                await _quoteCategories.InsertOneAsync(category);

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
                    .SortByDescending(c => c.UpdatedAt).FirstOrDefaultAsync();
                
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
