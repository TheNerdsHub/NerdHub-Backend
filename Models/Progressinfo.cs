namespace NerdHub.Models
{
    public class ProgressInfo
    {
        public int Progress { get; set; } = 0;
        public string Phase { get; set; } = string.Empty;
        public string Message { get; set; } = string.Empty;
        public int? Processed { get; set; }
        public int? Total { get; set; }
        public string? Provider { get; set; }
        public double? RetryAfterSeconds { get; set; }
    }
}
