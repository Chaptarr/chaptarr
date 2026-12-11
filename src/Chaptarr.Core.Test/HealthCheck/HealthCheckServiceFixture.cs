using System;
using Chaptarr.Core.Test.Common;
using NLog;
using NUnit.Framework;
using NzbDrone.Common.Cache;
using NzbDrone.Common.EnvironmentInfo;
using NzbDrone.Core.HealthCheck;
using NzbDrone.Core.HealthCheck.Checks;
using NzbDrone.Core.Http;
using NzbDrone.Core.Localization;
using NzbDrone.Core.MetadataSource;

namespace Chaptarr.Core.Test.HealthCheck
{
    [TestFixture]
    public class HealthCheckServiceFixture
    {
        [Test]
        public void results_use_live_metadata_state_between_checks()
        {
            var logger = LogManager.GetCurrentClassLogger();
            var health = new HttpServiceHealth(logger);
            var gate = new MetadataServerHealthGate(ConfigServiceTestProxy.Create(), health, logger);
            var localization = InterfaceProxy.Proxy<ILocalizationService>((method, args) =>
                (string)args[0] == "MetadataServerCheckUnavailable" ? "{0} unavailable for {1}: {2}" : args[0]);
            var metadataCheck = new MetadataServerCheck(health, gate, localization);
            var runtime = InterfaceProxy.Proxy<IRuntimeInfo>((method, args) => DateTime.UtcNow);
            var cache = new CacheManager();
            var service = new HealthCheckService(new[] { metadataCheck }, null, gate, null, cache, runtime, logger);
            var cachedResults = cache.GetCache<NzbDrone.Core.HealthCheck.HealthCheck>(typeof(HealthCheckService));
            var unrelatedWarning = new NzbDrone.Core.HealthCheck.HealthCheck(typeof(FfmpegCheck), HealthCheckResult.Warning, "Unrelated warning");
            cachedResults.Set(nameof(FfmpegCheck), unrelatedWarning);

            health.ReportFailure(gate.SourceName, new TimeoutException("First failure"));
            var firstWarning = service.Results().Find(result => result.Source == typeof(MetadataServerCheck));
            Assert.That(firstWarning?.Message, Does.Contain("First failure"));
            cachedResults.Set(nameof(MetadataServerCheck), firstWarning);

            health.ReportFailure(gate.SourceName, new TimeoutException("Second failure"));
            var results = service.Results();
            Assert.That(results, Has.Count.EqualTo(2));
            Assert.That(results.Find(result => result.Source == typeof(MetadataServerCheck))?.Message, Does.Contain("Second failure"));

            health.ReportSuccess(gate.SourceName);
            Assert.That(service.Results(), Is.EqualTo(new[] { unrelatedWarning }));
        }
    }
}
