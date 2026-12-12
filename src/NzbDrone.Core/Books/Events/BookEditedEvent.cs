using NzbDrone.Common.Messaging;

namespace NzbDrone.Core.Books.Events
{
    public class BookEditedEvent : IEvent
    {
        public Book Book { get; private set; }
        public Book OldBook { get; private set; }
        public bool IsSingleMonitorToggle { get; }

        public BookEditedEvent(Book book, Book oldBook, bool isSingleMonitorToggle = false)
        {
            Book = book;
            OldBook = oldBook;
            IsSingleMonitorToggle = isSingleMonitorToggle;
        }
    }
}
