namespace NerdHub.Models
{
    public class UpdateOwnedGamesResult
    {
        public int TotalGamesCount { get; set; }
        public int UpdatedGamesCount { get; set; }
        public int SkippedGamesCount { get; set; }
        public int FailedGamesCount { get; set; }

        public List<string> EmptyLibraries { get; set; } = [];
        public List<string> InaccessibleLibraries { get; set; } = [];
        public List<string> PartialLibraries { get; set; } = [];
        public List<string> FailedLibraries { get; set; } = [];

        // Retry all failed metadata requests. Only explicit per-app negatives qualify for bulk review.
        public List<int> FailedToFetchGameDetails { get; set; } = [];
        public List<int> StoreLookupFailures { get; set; } = [];
        public List<int> SkippedNotInUpdateList { get; set; } = [];
        public List<int> SkippedDueToBlacklist { get; set; } = [];
    }
}
