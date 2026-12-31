using System;
using System.Collections.Generic;
using System.Linq;
using NLog;
using NzbDrone.Core.Books;
using NzbDrone.Core.Books.Commands;
using NzbDrone.Core.Messaging.Commands;

namespace Chaptarr.Api.V1.Author
{
    /// <summary>An author's folder settings before a change, so they can be put back.</summary>
    internal sealed record AuthorFolders(string Path, string AudiobookPath, string EbookPath, string AudiobookRootFolderPath, string EbookRootFolderPath)
    {
        internal static AuthorFolders Of(NzbDrone.Core.Books.Author author) =>
            new(author.Path, author.AudiobookPath, author.EbookPath, author.AudiobookRootFolderPath, author.EbookRootFolderPath);

        internal void RestoreTo(NzbDrone.Core.Books.Author author)
        {
            author.Path = Path;
            author.AudiobookPath = AudiobookPath;
            author.EbookPath = EbookPath;
            author.AudiobookRootFolderPath = AudiobookRootFolderPath;
            author.EbookRootFolderPath = EbookRootFolderPath;
        }
    }

    internal static class AuthorFolderMoves
    {
        private static readonly Logger Logger = LogManager.GetCurrentClassLogger();

        /// <summary>
        /// Queues the moves for authors whose new folders are already saved. The files stay in the old folders when
        /// queueing fails, so the old folders are saved again before the error is passed on.
        /// </summary>
        internal static void Queue(IManageCommandQueue commandQueueManager, IAuthorService authorService, List<MoveAuthorCommand> moves,
            IEnumerable<NzbDrone.Core.Books.Author> savedAuthors, IReadOnlyDictionary<int, AuthorFolders> previousFolders)
        {
            if (moves.Count == 0)
            {
                return;
            }

            moves.ForEach(move => move.Trigger = CommandTrigger.Manual);

            try
            {
                commandQueueManager.PushMany(moves);
            }
            catch
            {
                var movedAuthorIds = moves.Select(move => move.AuthorId).ToHashSet();
                foreach (var author in savedAuthors.Where(author => movedAuthorIds.Contains(author.Id)))
                {
                    try
                    {
                        previousFolders[author.Id].RestoreTo(author);
                        authorService.UpdateAuthor(author);
                    }
                    catch (Exception ex)
                    {
                        Logger.Error(ex, "Unable to restore the folders of {0} after its move could not be queued", author.Name);
                    }
                }

                throw;
            }
        }
    }
}
