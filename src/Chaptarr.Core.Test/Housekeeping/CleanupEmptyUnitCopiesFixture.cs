using System;
using System.Collections.Generic;
using System.Linq;
using Chaptarr.Core.Test.Common;
using Dapper;
using NLog;
using NUnit.Framework;
using NzbDrone.Core.Books;
using NzbDrone.Core.Datastore;
using NzbDrone.Core.Download.Pending;
using NzbDrone.Core.Housekeeping.Housekeepers;
using NzbDrone.Core.Queue;

namespace Chaptarr.Core.Test.Housekeeping
{
    [TestFixture]
    public class CleanupEmptyUnitCopiesFixture
    {
        [TestCase(false)]
        [TestCase(true)]
        public void should_remove_only_old_empty_copies_that_have_a_sibling_that_stays(bool postgres)
        {
            DualDatabaseFixture.Run(postgres, database =>
            {
                using var connection = database.OpenConnection();
                var old = DateTime.UtcNow.AddDays(-3);
                var now = DateTime.UtcNow;

                var authorId = connection.ExecuteScalar<int>(@"INSERT INTO ""Authors"" (""Name"", ""CleanName"", ""SearchName"", ""Path"", ""Monitored"", ""Added"")
                    VALUES ('Honour Rae', 'honourrae', 'honour rae', '/audiobooks/Honour Rae', @monitored, @now) RETURNING ""Id"";",
                    new { monitored = true, now });

                int AddBook(string slug, string baseBookId, DateTime added, bool withFile = false, bool manualAdd = false)
                {
                    var bookId = connection.ExecuteScalar<int>(@"INSERT INTO ""Books"" (""AuthorId"", ""Title"", ""CleanTitle"", ""TitleSlug"", ""BaseBookId"", ""MediaType"", ""Added"", ""AnyEditionOk"")
                        VALUES (@authorId, 'All the Skills 5', 'alltheskills5', @slug, @baseBookId, @mediaType, @added, @anyEditionOk) RETURNING ""Id"";",
                        new { authorId, slug, baseBookId, mediaType = (int)BookMediaType.Audiobook, added, anyEditionOk = true });
                    var editionId = connection.ExecuteScalar<int>(@"INSERT INTO ""Editions"" (""BookId"", ""Title"", ""Monitored"", ""ManualAdd"")
                        VALUES (@bookId, 'All the Skills 5', @monitored, @manualAdd) RETURNING ""Id"";",
                        new { bookId, monitored = true, manualAdd });
                    if (withFile)
                    {
                        connection.Execute(@"INSERT INTO ""BookFiles"" (""Path"", ""Size"", ""Modified"", ""DateAdded"", ""Quality"", ""MediaInfo"", ""EditionId"", ""CalibreId"", ""Part"")
                            VALUES (@path, 1, @now, @now, '{}', '{}', @editionId, 0, 1);",
                            new { path = $"/audiobooks/{slug}.m4b", now, editionId });
                    }

                    return bookId;
                }

                var original = AddBook("all-the-skills-5", "hc:1720450", old, withFile: true);
                var emptyOldCopy = AddBook("all-the-skills-5_copy_02938866", "hc:1720450", old);
                var emptyNewCopy = AddBook("all-the-skills-5_copy_32375164", "hc:1720450", now);
                var copyWithFile = AddBook("all-the-skills-5_copy_62705430", "hc:1720450", old, withFile: true);
                var pinnedCopy = AddBook("all-the-skills-5_copy_36398754", "hc:1720450", old, manualAdd: true);
                var queuedCopy = AddBook("all-the-skills-5_copy_90575182", "hc:1720450", old);
                var loneCopy = AddBook("all-the-skills-6_copy_11111111", "hc:9999999", old);
                var copyOfCopy = AddBook("all-the-skills-7_copy_22222222", "hc:7777777", old);
                var copyOfCopyTwin = AddBook("all-the-skills-7_copy_22222222_copy_33333333", "hc:7777777", old);
                var pendingCopy = AddBook("all-the-skills-5_copy_44444444", "hc:1720450", old);
                var lateFileCopy = AddBook("all-the-skills-5_copy_55555555", "hc:1720450", old);
                var lateFileEditionId = connection.ExecuteScalar<int>(@"SELECT ""Id"" FROM ""Editions"" WHERE ""BookId"" = @lateFileCopy", new { lateFileCopy });

                var deleted = new List<int>();
                var bookService = InterfaceProxy.Proxy<IBookService>((method, args) =>
                {
                    Assert.That(method.Name, Is.EqualTo(nameof(IBookService.DeleteBook)));
                    Assert.That(args[1], Is.EqualTo(false), "copies must be removed without deleting files");
                    deleted.Add((int)args[0]);

                    // A manual import gives lateFileCopy a file while the task is running.
                    connection.Execute(@"INSERT INTO ""BookFiles"" (""Path"", ""Size"", ""Modified"", ""DateAdded"", ""Quality"", ""MediaInfo"", ""EditionId"", ""CalibreId"", ""Part"")
                        VALUES ('/audiobooks/late.m4b', 1, @now, @now, '{}', '{}', @lateFileEditionId, 0, 1);",
                        new { now, lateFileEditionId });
                    return null;
                });
                // The release for queuedCopy is grabbed after the task first read the queue.
                var queueReads = 0;
                var queueService = InterfaceProxy.Proxy<IQueueService>((method, args) =>
                    queueReads++ == 0
                        ? new List<NzbDrone.Core.Queue.Queue>()
                        : new List<NzbDrone.Core.Queue.Queue> { new NzbDrone.Core.Queue.Queue { Book = new Book { Id = queuedCopy } } });

                var pendingReleases = InterfaceProxy.Proxy<IPendingReleaseRepository>((method, args) =>
                    new List<PendingRelease> { new PendingRelease { AdditionalInfo = new PendingReleaseAdditionalInfo { BookIds = new List<int> { pendingCopy } } } });

                new CleanupEmptyUnitCopies(database, bookService, queueService, pendingReleases, LogManager.GetCurrentClassLogger()).Clean();

                Assert.That(deleted, Is.EqualTo(new[] { emptyOldCopy }));
                Assert.That(deleted, Has.None.AnyOf(original, emptyNewCopy, copyWithFile, pinnedCopy, queuedCopy, loneCopy, copyOfCopy, copyOfCopyTwin, pendingCopy, lateFileCopy));
            });
        }
    }
}
