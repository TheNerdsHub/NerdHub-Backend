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

        public List<int> FailedToFetchGameDetails { get; set; } = new List<int>();
        public List<int> SkippedNotInUpdateList { get; set; } = new List<int>();
        public List<int> SkippedDueToBlacklist { get; set; } = new List<int>();
    }
}
