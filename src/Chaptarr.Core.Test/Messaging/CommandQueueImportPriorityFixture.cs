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

        [Test]
        public void identical_rescan_should_wait_for_a_paused_one()
        {
            var queue = new CommandQueue();
            var paused = Model(1, Rescan("/books/a"), CommandPriority.Normal, DateTime.UtcNow);
            var followUp = Model(2, Rescan("/books/a"), CommandPriority.Normal, DateTime.UtcNow);
            paused.Status = CommandStatus.Paused;

            queue.Add(paused);
            queue.Add(followUp);

            Assert.That(queue.TryGet(out _), Is.False);

            paused.Status = CommandStatus.Completed;

            Assert.That(queue.TryGet(out var next), Is.True);
            Assert.That(next, Is.SameAs(followUp));
        }

        [Test]
        public void only_a_full_library_rescan_should_update_the_scheduled_task()
        {
            Assert.That(new RescanFoldersCommand().UpdateScheduledTask, Is.True);

            // an empty path list still scans every root folder
            Assert.That(new RescanFoldersCommand { Paths = new List<string>() }.UpdateScheduledTask, Is.True);
            Assert.That(new RescanFoldersCommand { Paths = new List<string> { "/books/a.epub" } }.UpdateScheduledTask, Is.False);
            Assert.That(Rescan("/books/a").UpdateScheduledTask, Is.False);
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
