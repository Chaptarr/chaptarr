using System;
using System.Collections.Generic;
using NUnit.Framework;
using NzbDrone.Core.Download;
using NzbDrone.Core.MediaFiles;
using NzbDrone.Core.MediaFiles.Commands;
using NzbDrone.Core.Messaging.Commands;

namespace Chaptarr.Core.Test.Messaging
{
    [TestFixture]
    public class CommandQueueImportPriorityFixture
    {
        [Test]
        public void high_priority_import_should_run_between_queued_rescan_batches()
        {
            var queue = new CommandQueue();
            var queuedAt = DateTime.UtcNow;
            var running = Model(1, Rescan("/books/a"), CommandPriority.Normal, queuedAt);
            var waiting = Model(2, Rescan("/books/b"), CommandPriority.Normal, queuedAt.AddSeconds(1));
            var import = Model(3, new ProcessMonitoredDownloadsCommand(), CommandPriority.High, queuedAt.AddSeconds(2));

            queue.Add(running);
            Assert.That(queue.TryGet(out var first), Is.True);
            Assert.That(first, Is.SameAs(running));

            queue.Add(waiting);
            queue.Add(import);

            // the running scan holds the disk access slot
            Assert.That(queue.TryGet(out _), Is.False);

            running.Status = CommandStatus.Completed;

            Assert.That(queue.TryGet(out var next), Is.True);
            Assert.That(next, Is.SameAs(import));
        }

        private static RescanFoldersCommand Rescan(string folder)
        {
            return new RescanFoldersCommand(new List<string> { folder }, FilterFilesType.Known, null);
        }

        private static CommandModel Model(int id, Command body, CommandPriority priority, DateTime queuedAt)
        {
            return new CommandModel
            {
                Id = id,
                Name = body.Name,
                Body = body,
                Priority = priority,
                QueuedAt = queuedAt,
                Status = CommandStatus.Queued
            };
        }
    }
}
