using NerdHub.Models;

namespace NerdHub.Services.Interfaces
{
    public interface IProgressTracker
    {
        void SetProgress(string operationId, int progress, string phase, string message, int? processed = null, int? total = null, string? provider = null);

        /// <summary>
        /// Flags an operation as waiting on a rate limit without disturbing how far it has
        /// got. Reporting this as progress 0 made the UI's bar jump back to the start.
        /// </summary>
        void ReportRateLimited(string operationId, string message, double retryAfterSeconds);

        bool TryGetProgress(string operationId, out ProgressInfo? progressInfo);
    }
}
