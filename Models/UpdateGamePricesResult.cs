namespace NerdHub.Models
{
    public class UpdateGamePricesResult
    {
        public int SteamBatches { get; set; }
        public int AttemptedWrites { get; set; }
        public int ConfirmedWrites { get; set; }
        public int FailedWriteBatches { get; set; }
        public List<int> ConflictedAppIds { get; set; } = [];
        public int StoreGamesChecked { get; set; }
        public int StoreAttemptedWrites { get; set; }
        public int StoreConfirmedWrites { get; set; }
        public int StoreConflicts { get; set; }
        public List<string> FailedGameIds { get; set; } = [];
        public int StoreBatchFailures { get; set; }
        public int TotalGamesCount { get; set; }
        public int UpdatedGamesCount { get; set; }
        public int SkippedGamesCount { get; set; }
        public int UnavailableGamesCount { get; set; }
        public int FailedBatchCount { get; set; }
        public List<int> StoreLookupFailures { get; set; } = [];
        public List<int> SkippedDueToBlacklist { get; set; } = [];
        public int FreeGamesCount { get; set; }
        public int FailedGamesCount { get; set; }
        public List<int> UpdatedAppIds { get; set; } = new List<int>();
        public List<int> SkippedAppIds { get; set; } = new List<int>();
        public List<int> FailedAppIds { get; set; } = new List<int>();
    }
}
