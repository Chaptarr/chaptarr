using NzbDrone.Common.Messaging;
using System.Collections.Generic;
using System.Linq;

namespace NzbDrone.Core.Books.Events
{
    public class BookDeletedEvent : IEvent
    {
        public Book Book { get; private set; }
        public bool DeleteFiles { get; private set; }
        public bool FilesAlreadyDeleted { get; private set; }
        public bool AddImportListExclusion { get; private set; }
        public bool ApplyToBothFormats { get; private set; }
        public IReadOnlyList<Book> DeletedBooks { get; private set; }

        // Set when this book is being deleted as part of a larger author delete. The author delete already sends
        // a single OnAuthorDelete notification, so a per-book OnBookDelete notification for every one of the
        // author's books is exactly the "one notification per episode when a whole series is deleted" noise
        // Sonarr/Radarr deliberately avoid.
        public bool PartOfAuthorDelete { get; private set; }

        public BookDeletedEvent(Book book, bool deleteFiles, bool addImportListExclusion, bool applyToBothFormats = false, IEnumerable<Book> deletedBooks = null, bool filesAlreadyDeleted = false, bool partOfAuthorDelete = false)
        {
            Book = book;
            DeleteFiles = deleteFiles;
            FilesAlreadyDeleted = filesAlreadyDeleted;
            AddImportListExclusion = addImportListExclusion;
            ApplyToBothFormats = applyToBothFormats;
            PartOfAuthorDelete = partOfAuthorDelete;
            DeletedBooks = (deletedBooks ?? Enumerable.Repeat(book, 1))
                .Where(item => item != null)
                .ToList();
        }
    }
}
