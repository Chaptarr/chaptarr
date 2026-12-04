using System;
using NzbDrone.Core.ThingiProvider.Status;

namespace NzbDrone.Core.Books
{
    internal static class AuthorRetrySchedule
    {
        public static bool ShouldWarn(int attemptCount) => attemptCount == 1 || attemptCount == 4 || attemptCount % 10 == 0;

        public static DateTime NextAttempt(int attemptCount)
        {
            // Author refresh and local format setup: three short retries, then a bounded
            // five-minute delay. Jitter keeps a recovered server from receiving a burst.
            var seconds = attemptCount <= 3 ? 60 : 300;
            return WithJitter(seconds);
        }

        // Index of the six-hour step in EscalationBackOff.Periods.
        private const int PendingImportCeilingStep = 7;

        // A request the metadata server never fulfils still retries forever, but on the shared
        // escalation ladder capped at its six-hour step instead of 288 full author refreshes a day.
        public static DateTime NextPendingImportAttempt(int attemptCount) =>
            WithJitter(EscalationBackOff.Periods[Math.Clamp(attemptCount, 1, PendingImportCeilingStep)]);

        private static DateTime WithJitter(double seconds)
        {
            return DateTime.UtcNow.AddSeconds(seconds * (0.8 + Random.Shared.NextDouble() * 0.4));
        }
    }
}
