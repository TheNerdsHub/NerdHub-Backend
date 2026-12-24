using MongoDB.Driver;
using NerdHub.Models;

namespace NerdHub.Services
{
    public class UserMappingService
    {
        internal static readonly FilterDefinition<UserMapping> LinkedDiscordAccounts =
            Builders<UserMapping>.Filter.Gt(account => account.DiscordId, "");

        private readonly IMongoCollection<UserMapping> _userMappings;
        public UserMappingService(IMongoClient client)
        {
            var database = client.GetDatabase("NH-Games");
            _userMappings = database.GetCollection<UserMapping>("UserMappings");
        }

        public Task<List<UserMapping>> GetAllUserMappingsAsync(CancellationToken token = default) =>
            _userMappings.Find(_ => true).ToListAsync(token);

        public async Task<List<SteamAccount>> GetSteamMappingsAsync(CancellationToken token, IEnumerable<string>? steamIds = null)
        {
            var filters = Builders<UserMapping>.Filter;
            var filter = steamIds == null
                ? filters.Exists(account => account.SteamId)
                : filters.In(account => account.SteamId, steamIds.Distinct(StringComparer.Ordinal));
            var mappings = await _userMappings.Find(filter).ToListAsync(token);
            var accounts = new List<SteamAccount>(mappings.Count);
            foreach (var mapping in mappings)
            {
                if (mapping.SteamId is { Length: > 0 } steamId)
                    accounts.Add(new SteamAccount(steamId, mapping.Username, mapping.Nickname, mapping.DiscordId)
                        { AlternateOf = mapping.AlternateOf });
            }
            return accounts;
        }

        internal async Task<SteamAccountIdentities> ReadIdentitiesAsync(CancellationToken token) =>
            new(await GetSteamMappingsAsync(token));

        internal enum LinkResult { Saved, Missing, Conflict }

        internal async Task<LinkResult> SetPrimaryAsync(string steamId, string? primary, CancellationToken token)
        {
            var filter = Builders<UserMapping>.Filter;
            var update = Builders<UserMapping>.Update;
            var alternate = filter.Eq(account => account.SteamId, steamId);
            var mapping = await _userMappings.Find(alternate).FirstOrDefaultAsync(token);
            if (mapping is null) return LinkResult.Missing;

            if (primary is null)
            {
                if (mapping.AlternateOf is null) return LinkResult.Saved;
                var unlink = await _userMappings.UpdateOneAsync(alternate &
                    filter.Eq(account => account.PrimarySteamId, mapping.AlternateOf),
                    update.Unset(account => account.PrimarySteamId), cancellationToken: token);
                return unlink.MatchedCount == 1 ? LinkResult.Saved : LinkResult.Conflict;
            }

            if (mapping.AlternateOf == primary) return LinkResult.Saved;
            if (mapping.PrimarySteamId != null || !string.IsNullOrWhiteSpace(mapping.DiscordId)) return LinkResult.Conflict;

            var target = filter.Eq(account => account.SteamId, primary);
            var anchor = await _userMappings.UpdateOneAsync(target & LinkedDiscordAccounts &
                filter.In(account => account.PrimarySteamId, [null, primary]),
                update.Set(account => account.PrimarySteamId, primary), cancellationToken: token);
            if (anchor.MatchedCount == 0)
                return await _userMappings.Find(target).AnyAsync(token) ? LinkResult.Conflict : LinkResult.Missing;

            var link = await _userMappings.UpdateOneAsync(alternate &
                filter.In(account => account.DiscordId, [null, ""]) &
                filter.In(account => account.PrimarySteamId, [null, primary]),
                update.Set(account => account.PrimarySteamId, primary), cancellationToken: token);
            return link.MatchedCount == 1 ? LinkResult.Saved : LinkResult.Conflict;
        }

        internal Task AddOrUpdateUserMappingAsync(UserMapping mapping, CancellationToken token)
        {
            var filters = Builders<UserMapping>.Filter;
            var byDiscordOnly = filters.Eq(account => account.DiscordId, mapping.DiscordId) &
                filters.Exists(account => account.SteamId, false);
            var filter = byDiscordOnly;
            var update = Builders<UserMapping>.Update
                .Set(account => account.Username, mapping.Username)
                .Set(account => account.Nickname, mapping.Nickname)
                .Set(account => account.DiscordId, mapping.DiscordId);

            if (mapping.SteamId is { } steamId)
            {
                filter = filters.Eq(account => account.SteamId, steamId);
                if (!string.IsNullOrEmpty(mapping.DiscordId))
                {
                    // Attach a first Steam account to an existing Discord-only row in
                    // one write. The unique indexes guard both IDs against conflicts.
                    filter &= filters.In(account => account.PrimarySteamId, [null, steamId]);
                    filter |= byDiscordOnly;
                }
                update = update.Set(account => account.SteamId, steamId);
            }
            return _userMappings.UpdateOneAsync(filter, update, new UpdateOptions { IsUpsert = true }, token);
        }
    }
}
