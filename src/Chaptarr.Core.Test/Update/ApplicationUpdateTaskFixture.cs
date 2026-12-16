using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using NLog;
using NLog.Config;
using NUnit.Framework;
using NzbDrone.Common;
using NzbDrone.Common.EnvironmentInfo;
using NzbDrone.Core.Configuration;
using NzbDrone.Core.Messaging.Commands;
using NzbDrone.Core.Messaging.Events;
using NzbDrone.Core.ProgressMessaging;
using NzbDrone.Core.Update;
using NzbDrone.Core.Update.Commands;
using static Chaptarr.Core.Test.Common.InterfaceProxy;

namespace Chaptarr.Core.Test.Update
{
    [TestFixture]
    public class ApplicationUpdateTaskFixture
    {
        [TestCase(UpdateMechanism.Docker, UpdateMechanism.Docker, true, false, false, 0, 1)]
        [TestCase(UpdateMechanism.Docker, UpdateMechanism.Docker, false, false, false, 0, 1)]
        [TestCase(UpdateMechanism.Docker, UpdateMechanism.Docker, false, false, true, 0, 1)]
        [TestCase(UpdateMechanism.BuiltIn, UpdateMechanism.BuiltIn, true, false, false, 1, 1)]
        [TestCase(UpdateMechanism.BuiltIn, UpdateMechanism.BuiltIn, false, false, true, 1, 1)]
        [TestCase(UpdateMechanism.BuiltIn, UpdateMechanism.BuiltIn, false, true, false, 1, 0)]
        [TestCase(UpdateMechanism.Docker, UpdateMechanism.Script, false, true, false, 1, 0)]
        [TestCase(UpdateMechanism.Apt, UpdateMechanism.Apt, false, true, false, 1, 0)]
        public void manual_check_reports_the_real_command_outcome(
            UpdateMechanism packageMechanism, UpdateMechanism configuredMechanism,
            bool newerRelease, bool installable, bool unavailable, int expectedPackageCalls, int expectedFeedCalls)
        {
            using var logs = new LogFactory();
            var logger = logs.GetLogger(nameof(ApplicationUpdateTaskFixture));
            var events = Proxy<IEventAggregator>((_, _) => null);
            var id = 0;
            var repository = Proxy<ICommandRepository>((method, args) =>
            {
                if (method.Name == nameof(ICommandRepository.Insert))
                {
                    var inserted = (CommandModel)args[0];
                    inserted.Id = ++id;
                    return inserted;
                }

                return null;
            });
            var queue = new CommandQueueManager(repository, null, null, logger);
            logs.Configuration = new LoggingConfiguration();
            logs.Configuration.AddRule(LogLevel.Trace, LogLevel.Fatal, new ProgressMessageTarget(events, queue));
            logs.ReconfigExistingLoggers();

            var config = Proxy<IConfigFileProvider>((method, _) => method.Name switch
            {
                "get_Branch" => "main",
                "get_UpdateAutomatically" => false,
                "get_UpdateMechanism" => configuredMechanism,
                _ => throw new AssertionException(method.Name)
            });
            var deployment = Proxy<IDeploymentInfoProvider>((method, _) => method.Name switch
            {
                "get_PackageUpdateMechanism" => packageMechanism,
                "get_IsExternalUpdateMechanism" => packageMechanism >= UpdateMechanism.External,
                _ => throw new AssertionException(method.Name)
            });
            var newer = new UpdatePackage { Version = new Version(BuildInfo.Version.Major, BuildInfo.Version.Minor + 1, 0, 0) };
            var packageCalls = 0;
            var packages = Proxy<IUpdatePackageProvider>((method, args) =>
            {
                Assert.That(method.Name, Is.EqualTo(nameof(IUpdatePackageProvider.GetLatestUpdate)));
                Assert.That(args[0], Is.EqualTo("main"));
                packageCalls++;
                return installable ? newer : null;
            });
            var releaseFeedCalls = 0;
            var recent = Proxy<IRecentUpdateProvider>((_, _) =>
            {
                releaseFeedCalls++;
                if (unavailable)
                {
                    throw new IOException("Planted update feed outage");
                }

                return newerRelease ? new List<UpdatePackage> { newer } : new List<UpdatePackage>();
            });

            var checks = new CheckUpdateService(packages, config, recent, logger);
            var installer = new InstallUpdateService(checks, null, queue, null, null, null, null, null, null, null,
                deployment, config, null, null, null, logger);
            var services = Proxy<IServiceFactory>((_, _) => installer);
            var executor = new CommandExecutor(services, queue, events, logger);
            var command = new ApplicationUpdateCheckCommand { Trigger = CommandTrigger.Manual };
            var model = queue.Push(command, trigger: CommandTrigger.Manual);
            var execute = typeof(CommandExecutor).GetMethod("ExecuteCommand", BindingFlags.NonPublic | BindingFlags.Instance)
                .MakeGenericMethod(typeof(ApplicationUpdateCheckCommand));

            if (unavailable)
            {
                var error = Assert.Throws<TargetInvocationException>(() => execute.Invoke(executor, new object[] { command, model }));
                Assert.That(error.InnerException, Is.TypeOf<CommandFailedException>());
                Assert.That(model.Status, Is.EqualTo(CommandStatus.Failed));
                Assert.That(model.Message, Does.Contain("Unable to check for updates"));
                Assert.That(model.Exception, Does.Contain("Planted update feed outage"));
            }
            else
            {
                execute.Invoke(executor, new object[] { command, model });
                Assert.That(model.Status, Is.EqualTo(CommandStatus.Completed));
                if (packageMechanism == UpdateMechanism.Apt)
                {
                    Assert.That(model.Message, Is.EqualTo("Update available, please use Apt to install"));
                }
                else if (!installable)
                {
                    Assert.That(model.Message, Is.EqualTo(newerRelease ? "New update is available" : "No update available"));
                }
            }

            Assert.That(packageCalls, Is.EqualTo(expectedPackageCalls));
            Assert.That(releaseFeedCalls, Is.EqualTo(expectedFeedCalls));
            var shouldInstall = installable && configuredMechanism is UpdateMechanism.BuiltIn or UpdateMechanism.Script;
            Assert.That(queue.All().Count(item => item.Body is ApplicationUpdateCommand), Is.EqualTo(shouldInstall ? 1 : 0));

            if (packageMechanism == UpdateMechanism.Docker && configuredMechanism == UpdateMechanism.Docker)
            {
                installer.Execute(new ApplicationUpdateCommand { Trigger = CommandTrigger.Manual });
                Assert.That(packageCalls, Is.Zero);
                Assert.That(releaseFeedCalls, Is.EqualTo(expectedFeedCalls));
            }
        }
    }
}
