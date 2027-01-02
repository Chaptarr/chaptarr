using System;
using System.Collections.Generic;
using System.IO;
using Microsoft.Extensions.Options;
using NLog;
using NUnit.Framework;
using NzbDrone.Common.Cache;
using NzbDrone.Common.Disk;
using NzbDrone.Common.EnvironmentInfo;
using NzbDrone.Common.Options;
using NzbDrone.Core.Configuration;
using NzbDrone.Core.Datastore;
using NzbDrone.Core.HealthCheck;
using NzbDrone.Core.HealthCheck.Checks;
using NzbDrone.Core.Lifecycle;
using NzbDrone.Core.Localization;
using NzbDrone.Core.Messaging.Events;
using NzbDrone.Core.Update;
using static Chaptarr.Core.Test.Common.InterfaceProxy;

namespace Chaptarr.Core.Test.Update
{
    [TestFixture]
    public class UpdateChannelFixture
    {
        private sealed class Installation
        {
            private readonly IAppFolderInfo _folders;

            public Installation(string startupFolder = "bin", string packageBranch = "main", string storedMechanism = "BuiltIn")
            {
                var app = Path.Combine(Path.GetTempPath(), "chaptarr-channel-fixture", "app");
                var data = Path.Combine(app, "config");
                var config = Path.Combine(data, "config.xml");
                var bin = Path.Combine(app, startupFolder);
                var package = Path.Combine(app, "package_info");
                var files = new Dictionary<string, string>
                {
                    [config] = $"<Config><Branch>develop</Branch><UpdateMechanism>{storedMechanism}</UpdateMechanism></Config>",
                    [package] = $"UpdateMethod=docker\nBranch={packageBranch}\n"
                };

                _folders = Proxy<IAppFolderInfo>((method, _) => method.Name switch
                {
                    "get_StartUpFolder" => bin,
                    "get_AppDataFolder" => data,
                    _ => throw new AssertionException(method.Name)
                });
                Disk = Proxy<IDiskProvider>((method, args) =>
                {
                    var path = Path.GetFullPath((string)args[0]);
                    switch (method.Name)
                    {
                        case nameof(IDiskProvider.FileExists):
                            return files.ContainsKey(path);
                        case nameof(IDiskProvider.ReadAllText):
                            return files[path];
                        case nameof(IDiskProvider.WriteAllText):
                            files[path] = (string)args[1];
                            return null;
                        default:
                            throw new AssertionException(method.Name);
                    }
                });
                Deployment = new DeploymentInfoProvider(_folders, Disk);
            }

            public IDiskProvider Disk { get; }
            public IDeploymentInfoProvider Deployment { get; }

            public ConfigFileProvider Open()
            {
                return new ConfigFileProvider(_folders, new CacheManager(), Proxy<IEventAggregator>((_, _) => null), Disk,
                    Options.Create(new PostgresOptions()), Options.Create(new AuthOptions()), Options.Create(new AppOptions()),
                    Options.Create(new ServerOptions()), Options.Create(new UpdateOptions()),
                    Options.Create(new LogOptions()));
            }
        }

        [TestCase("bin", UpdateMechanism.Docker, "main")]
        [TestCase("native", UpdateMechanism.BuiltIn, null)]
        public void package_metadata_is_read_from_the_parent_of_bin(string startupFolder, UpdateMechanism mechanism, string branch)
        {
            var deployment = new Installation(startupFolder).Deployment;

            Assert.That(deployment.PackageUpdateMechanism, Is.EqualTo(mechanism));
            Assert.That(deployment.PackageBranch, Is.EqualTo(branch));
        }

        [TestCase("main", "BuiltIn", UpdateMechanism.Docker)]
        [TestCase("develop", "BuiltIn", UpdateMechanism.Docker)]
        [TestCase("develop", "Script", UpdateMechanism.Script)]
        public void startup_persists_the_docker_channel_and_keeps_explicit_scripts(
            string channel, string storedMechanism, UpdateMechanism mechanism)
        {
            var installation = new Installation(packageBranch: channel, storedMechanism: storedMechanism);
            var config = installation.Open();
            new UpdaterConfigProvider(installation.Deployment, config, LogManager.GetCurrentClassLogger())
                .Handle(new ApplicationStartedEvent());

            var reloaded = installation.Open();
            Assert.That(reloaded.Branch, Is.EqualTo(channel));
            Assert.That(reloaded.UpdateMechanism, Is.EqualTo(mechanism));
        }

        [TestCase("main", HealthCheckResult.Ok)]
        [TestCase("develop", HealthCheckResult.Ok)]
        [TestCase("MAIN", HealthCheckResult.Ok)]
        [TestCase("master", HealthCheckResult.Warning)]
        [TestCase("nightly", HealthCheckResult.Warning)]
        public void health_check_recognizes_the_published_channels(string branch, HealthCheckResult expected)
        {
            var config = Proxy<IConfigFileProvider>((_, _) => branch);
            var localization = Proxy<ILocalizationService>((_, args) => args[0]);

            Assert.That(new ReleaseBranchCheck(config, localization).Check().Type, Is.EqualTo(expected));
        }
    }
}
