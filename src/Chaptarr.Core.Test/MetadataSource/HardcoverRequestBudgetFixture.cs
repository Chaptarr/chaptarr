using System;
using System.Collections.Generic;
using System.Net;
using NUnit.Framework;
using NzbDrone.Common.Http;
using NzbDrone.Core.MetadataSource.Hardcover;

namespace Chaptarr.Core.Test.MetadataSource
{
    [TestFixture]
    public class HardcoverRequestBudgetFixture
    {
        private DateTime _now;
        private List<TimeSpan> _sleeps;
        private HardcoverRequestBudget _budget;

        [SetUp]
        public void SetUp()
        {
            _now = new DateTime(2026, 12, 16, 12, 0, 0, DateTimeKind.Utc);
            _sleeps = new List<TimeSpan>();
            _budget = new HardcoverRequestBudget(() => _now, wait =>
            {
                _sleeps.Add(wait);
                _now += wait;
            });
        }

        private static HttpResponse Response(HttpStatusCode status, string rateLimit = null, string policy = null)
        {
            var headers = new HttpHeader();
            if (rateLimit != null)
            {
                headers["RateLimit"] = rateLimit;
            }

            if (policy != null)
            {
                headers["RateLimit-Policy"] = policy;
            }

            return new HttpResponse(new HttpRequest("https://api.hardcover.app/v1/graphql"), headers, "{}", status);
        }

        [Test]
        public void a_full_burst_goes_out_without_waiting_and_the_next_request_is_paced()
        {
            for (var i = 0; i < 10; i++)
            {
                Assert.That(_budget.Acquire(1), Is.EqualTo(TimeSpan.Zero));
            }

            Assert.That(_budget.Acquire(1), Is.EqualTo(TimeSpan.FromSeconds(1)));
        }

        [Test]
        public void a_search_costing_more_than_a_burst_is_spread_over_time_instead_of_failing()
        {
            // 3 search roots + 2 author-books operations of 5 aliases + 2 enrichment roots = 15.
            foreach (var cost in new[] { 1, 1, 1, 5, 5, 2 })
            {
                _budget.Acquire(cost);
            }

            Assert.That(_sleeps, Has.Count.GreaterThan(0));
            Assert.That(_now - new DateTime(2026, 12, 16, 12, 0, 0, DateTimeKind.Utc), Is.EqualTo(TimeSpan.FromSeconds(5)));
        }

        [Test]
        public void the_bucket_follows_the_remaining_count_hardcover_reports()
        {
            _budget.Observe(Response(HttpStatusCode.OK, "\"Free\";r=1;t=0, \"daily\";r=4231;t=51234"));

            Assert.That(_budget.Acquire(1), Is.EqualTo(TimeSpan.Zero));
            Assert.That(_budget.Acquire(1), Is.EqualTo(TimeSpan.FromSeconds(1)));
        }

        [Test]
        public void a_429_makes_the_next_request_wait_for_the_reported_reset()
        {
            var retryAfter = _budget.Observe(Response(HttpStatusCode.TooManyRequests, "\"Free\";r=0;t=4, \"daily\";r=4000;t=51234"));

            Assert.That(retryAfter, Is.EqualTo(TimeSpan.FromSeconds(4)));
            Assert.That(_budget.Acquire(1), Is.EqualTo(TimeSpan.FromSeconds(5)));
        }

        [Test]
        public void an_exhausted_daily_limit_is_not_retried()
        {
            var retryAfter = _budget.Observe(Response(HttpStatusCode.TooManyRequests, "\"daily\";r=0;t=3600"));

            Assert.That(retryAfter, Is.EqualTo(TimeSpan.MaxValue));
        }

        [Test]
        public void a_larger_plan_burst_from_the_policy_header_is_used()
        {
            _budget.Observe(Response(HttpStatusCode.OK, policy: "\"Supporter\";q=120;w=60;burst=15, \"daily\";q=10000;w=86400"));
            _now += TimeSpan.FromMinutes(1);

            for (var i = 0; i < 15; i++)
            {
                Assert.That(_budget.Acquire(1), Is.EqualTo(TimeSpan.Zero));
            }

            Assert.That(_budget.Acquire(1), Is.EqualTo(TimeSpan.FromSeconds(0.5)));
        }

        [Test]
        public void waits_are_capped()
        {
            _budget.Observe(Response(HttpStatusCode.TooManyRequests, "\"Free\";r=0;t=600"));

            Assert.That(_budget.Acquire(1), Is.EqualTo(HardcoverRequestBudget.MaxWait));
        }
    }
}
