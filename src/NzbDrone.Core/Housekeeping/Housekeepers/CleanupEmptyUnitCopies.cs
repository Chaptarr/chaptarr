using System;
using System.Collections.Generic;
using System.Linq;
using Dapper;
using NLog;
using NzbDrone.Core.Books;
using NzbDrone.Core.Datastore;
using NzbDrone.Core.Queue;

namespace NzbDrone.Core.Housekeeping.Housekeepers
{
    // Import creates "<slug>_copy_<n>" books to hold a second physical copy of a book. A copy that never
    // received a file is left over from an import that was refused. It is monitored, so it shows as missing
    // and keeps getting searched. Remove those once they are old enough that no import is still running.
    public class CleanupEmptyUnitCopies : IHousekeepingTask
    {
        private static readonly TimeSpan MinimumAge = TimeSpan.FromDays(1);

        private readonly IMainDatabase _database;
        private readonly IBookService _bookService;
        private readonly IQueueService _queueService;
        private readonly Logger _logger;

        public CleanupEmptyUnitCopies(IMainDatabase database, IBookService bookService, IQueueService queueService, Logger logger)
        {
            _database = database;
            _bookService = bookService;
            _queueService = queueService;
            _logger = logger;
        }

        public void Clean()
        {
            var candidates = GetCandidateIds();
            if (candidates.Count == 0)
            {
                return;
            }

            var removed = 0;
            foreach (var bookId in candidates)
            {
                // Read the queue again for each copy, so a release grabbed for it while this task runs keeps it.
                if (IsQueued(bookId))
                {
                    continue;
                }

                _bookService.DeleteBook(bookId, deleteFiles: false);
                removed++;
            }

            if (removed > 0)
            {
                _logger.Info("Removed {0} empty copy books left behind by refused imports", removed);
            }
        }

        private bool IsQueued(int bookId)
        {
            return (_queueService.GetQueue(false) ?? new List<Queue.Queue>())
                .Any(item => (item.GetTargetBookIds() ?? new List<int>()).Contains(bookId));
        }

        private List<int> GetCandidateIds()
        {
            using var connection = _database.OpenConnection();

            // A copy is only removed while a book of the same work, author and format stays behind: one that is
            // not a copy, or that holds a file. Two empty copies of each other are both kept. The copy itself
            // has no files, no user-pinned edition and no wanted narrator.
            return connection.Query<int>(@"
                SELECT b.""Id"" FROM ""Books"" b
                WHERE b.""TitleSlug"" LIKE '%\_copy\_%' ESCAPE '\'
                  AND b.""WantedNarratorId"" IS NULL
                  AND b.""Added"" < @cutoff
                  AND b.""BaseBookId"" IS NOT NULL AND b.""BaseBookId"" <> ''
                  AND NOT EXISTS (
                      SELECT 1 FROM ""Editions"" e
                      JOIN ""BookFiles"" f ON f.""EditionId"" = e.""Id""
                      WHERE e.""BookId"" = b.""Id"")
                  AND NOT EXISTS (
                      SELECT 1 FROM ""Editions"" e
                      WHERE e.""BookId"" = b.""Id"" AND e.""ManualAdd"" = @manualAdd)
                  AND EXISTS (
                      SELECT 1 FROM ""Books"" o
                      WHERE o.""Id"" <> b.""Id""
                        AND o.""AuthorId"" = b.""AuthorId""
                        AND o.""MediaType"" = b.""MediaType""
                        AND o.""BaseBookId"" = b.""BaseBookId""
                        AND (o.""TitleSlug"" NOT LIKE '%\_copy\_%' ESCAPE '\'
                             OR EXISTS (
                                 SELECT 1 FROM ""Editions"" oe
                                 JOIN ""BookFiles"" obf ON obf.""EditionId"" = oe.""Id""
                                 WHERE oe.""BookId"" = o.""Id"")))
                ORDER BY b.""Id""",
                new { cutoff = DateTime.UtcNow.Subtract(MinimumAge), manualAdd = true }).ToList();
        }
    }
}
