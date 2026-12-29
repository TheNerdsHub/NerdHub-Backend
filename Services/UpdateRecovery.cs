using System.Text.Json;
using NerdHub.Models;

namespace NerdHub.Services;

internal static class UpdateRecovery
{
    // A library request can fail at two independent levels. Retry failed accounts
    // at the original scope, and retry failed metadata only for successful accounts.
    internal static List<UpdateJob> Plan(UpdateJob prior)
    {
        if (prior.Progress is not { Progress: 100, Phase: "Failed" or "Partial" or "Cancelled" }) return [];
        var jobs = new List<UpdateJob>();
        void Add(string? accounts, List<int>? apps, string[]? records)
        {
            jobs.Add(new UpdateJob
            {
                RetryOf = prior.Id, Kind = prior.Kind, BatchSize = prior.BatchSize, OverrideExisting = prior.OverrideExisting,
                SteamIds = accounts, AppIds = apps?.Distinct().Order().ToList(), MissingOnly = prior.MissingOnly,
                GameIds = records?.Distinct().Order(StringComparer.Ordinal).ToArray()
            });
        }
        if (prior.ResultJson is { } json && prior.Progress.Phase != "Cancelled")
        {
            using var result = JsonDocument.Parse(json);
            var root = result.RootElement;
            T[] Values<T>(string key) => root.TryGetProperty(key, out var values)
                && values.ValueKind == JsonValueKind.Array ? values.Deserialize<T[]>() ?? [] : [];
            var records = Values<string>("failedGameIds");
            var apps = Values<int>("failedAppIds").Concat(Values<int>("conflictedAppIds")).ToList();
            switch (prior.Kind)
            {
                case UpdateJobKind.Libraries:
                    var accounts = Values<string>("failedLibraries").Concat(Values<string>("inaccessibleLibraries"))
                        .Concat(Values<string>("partialLibraries"))
                        .Distinct().Order(StringComparer.Ordinal).ToArray();
                    if (accounts.Length > 0) Add(string.Join(',', accounts), prior.AppIds, null);
                    var successful = (prior.SteamIds ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries).Except(accounts).ToArray();
                    var missing = Values<int>("failedToFetchGameDetails");
                    if (successful.Length > 0 && missing.Length > 0) Add(string.Join(',', successful), [.. missing], null);
                    break;
                case UpdateJobKind.Prices:
                    if (apps.Count > 0 || records.Length > 0) Add(null, apps, records);
                    break;
                case UpdateJobKind.Metadata or UpdateJobKind.PendingMetadata:
                    if (apps.Count > 0) Add(null, apps, null);
                    break;
                case UpdateJobKind.Wishlists:
                    var failed = Values<string>("failedAccounts");
                    if (failed.Length > 0) Add(string.Join(',', failed.Order(StringComparer.Ordinal)), null, null);
                    break;
                default:
                    if (records.Length > 0) Add(null, null, records);
                    break;
            }
        }

        // Legacy failures and cancellations may predate item tracking.
        if (jobs.Count == 0) Add(prior.SteamIds, prior.AppIds, prior.GameIds);
        return jobs;
    }
}
