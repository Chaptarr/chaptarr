using System;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using NzbDrone.Common.Http;
using NzbDrone.Core.Http;

namespace NzbDrone.Core.MetadataSource.Hardcover
{
    /// <summary>
    /// Client-side token bucket for the Hardcover API. Hardcover charges one request per
    /// top-level GraphQL field and lets a token spend a burst (10 on the Free plan) that
    /// refills at the per-minute rate (60/min). A single Chaptarr search can need more than
    /// a full burst (three search roots, up to ten author-books aliases, two enrichment
    /// roots), so requests are paced here instead of being answered with 429.
    /// The bucket follows the RateLimit / RateLimit-Policy headers Hardcover sends.
    /// </summary>
    public sealed class HardcoverRequestBudget
    {
        public const int DefaultBurst = 10;
        public const double DefaultPerSecond = 1.0;
        public static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(15);

        private static readonly Regex EntryRegex = new Regex("^\\s*\"?(?<name>[^\";,]+)\"?(?<params>(?:\\s*;\\s*[a-z]+=[^;,]+)*)\\s*$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex ParamRegex = new Regex("(?<key>[a-z]+)=(?<value>[^;,\\s]+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private readonly object _lock = new object();
        private readonly Func<DateTime> _utcNow;
        private readonly Action<TimeSpan> _sleep;

        private double _capacity = DefaultBurst;
        private double _perSecond = DefaultPerSecond;
        private double _tokens = DefaultBurst;
        private DateTime _updated;

        public static HardcoverRequestBudget Shared { get; } = new HardcoverRequestBudget(() => DateTime.UtcNow, Thread.Sleep);

        public HardcoverRequestBudget(Func<DateTime> utcNow, Action<TimeSpan> sleep)
        {
            _utcNow = utcNow;
            _sleep = sleep;
            _updated = utcNow();
        }

        public double AvailableTokens
        {
            get
            {
                lock (_lock)
                {
                    Refill();
                    return _tokens;
                }
            }
        }

        /// <summary>Reserves <paramref name="cost"/> requests, sleeping until the bucket can pay for them.</summary>
        public TimeSpan Acquire(int cost)
        {
            TimeSpan wait;

            lock (_lock)
            {
                Refill();
                var reserve = Math.Min(Math.Max(cost, 1), _capacity);
                _tokens -= reserve;
                wait = _tokens >= 0 ? TimeSpan.Zero : TimeSpan.FromSeconds(-_tokens / _perSecond);
            }

            if (wait > MaxWait)
            {
                wait = MaxWait;
            }

            if (wait > TimeSpan.Zero)
            {
                _sleep(wait);
            }

            return wait;
        }

        /// <summary>Lines the bucket up with what Hardcover reports, and returns how long to wait after a 429.</summary>
        public TimeSpan Observe(HttpResponse response)
        {
            var policy = response?.Headers?.GetSingleValue("RateLimit-Policy");
            var state = response?.Headers?.GetSingleValue("RateLimit");
            double? remaining = null;
            double? resetSeconds = null;
            var dailyExhausted = false;

            lock (_lock)
            {
                Refill();

                foreach (var entry in Split(policy))
                {
                    if (entry.Name.Equals("daily", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if (TryGet(entry.Params, "burst", out var burst) && burst > 0)
                    {
                        _capacity = burst;
                    }

                    if (TryGet(entry.Params, "q", out var quota) && quota > 0)
                    {
                        _perSecond = quota / (TryGet(entry.Params, "w", out var window) && window > 0 ? window : 60);
                    }
                }

                foreach (var entry in Split(state))
                {
                    var isDaily = entry.Name.Equals("daily", StringComparison.OrdinalIgnoreCase);
                    if (!TryGet(entry.Params, "r", out var r))
                    {
                        continue;
                    }

                    TryGet(entry.Params, "t", out var t);

                    if (isDaily)
                    {
                        dailyExhausted = r <= 0;
                        if (dailyExhausted)
                        {
                            resetSeconds = t;
                        }

                        continue;
                    }

                    remaining = r;
                    if (r <= 0)
                    {
                        resetSeconds = t;
                    }
                }

                if (remaining.HasValue && remaining.Value < _tokens)
                {
                    _tokens = remaining.Value;
                }

                if (response?.StatusCode != System.Net.HttpStatusCode.TooManyRequests)
                {
                    return TimeSpan.Zero;
                }

                if (dailyExhausted)
                {
                    // Waiting cannot help before the daily reset.
                    return TimeSpan.MaxValue;
                }

                var retryAfter = resetSeconds.HasValue && resetSeconds.Value > 0
                    ? TimeSpan.FromSeconds(resetSeconds.Value)
                    : HttpServiceHealth.GetRetryAfter(response) ?? TimeSpan.FromSeconds(1 / _perSecond);

                if (retryAfter > MaxWait)
                {
                    retryAfter = MaxWait;
                }

                // Put the bucket into debt so the next Acquire (from any caller) waits it out.
                _tokens = Math.Min(_tokens, -retryAfter.TotalSeconds * _perSecond);

                return retryAfter;
            }
        }

        private void Refill()
        {
            var now = _utcNow();
            var elapsed = (now - _updated).TotalSeconds;
            if (elapsed > 0)
            {
                _tokens = Math.Min(_capacity, _tokens + (elapsed * _perSecond));
                _updated = now;
            }
        }

        private static (string Name, string Params)[] Split(string header)
        {
            if (string.IsNullOrWhiteSpace(header))
            {
                return Array.Empty<(string, string)>();
            }

            return header.Split(',')
                .Select(part => EntryRegex.Match(part))
                .Where(match => match.Success)
                .Select(match => (match.Groups["name"].Value.Trim(), match.Groups["params"].Value))
                .ToArray();
        }

        private static bool TryGet(string parameters, string key, out double value)
        {
            foreach (Match match in ParamRegex.Matches(parameters ?? string.Empty))
            {
                if (match.Groups["key"].Value.Equals(key, StringComparison.OrdinalIgnoreCase) &&
                    double.TryParse(match.Groups["value"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out value))
                {
                    return true;
                }
            }

            value = 0;
            return false;
        }
    }
}
