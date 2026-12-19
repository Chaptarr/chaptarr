using System;
using System.Linq;
using Chaptarr.Core.Test.Common;
using NLog;
using NUnit.Framework;
using NzbDrone.Common.Messaging;
using NzbDrone.Core.Books;
using NzbDrone.Core.Books.Extensions;
using NzbDrone.Core.Messaging.Events;

namespace Chaptarr.Core.Test.Books
{
    [TestFixture]
    public class BookCleanTitlePersistenceFixture
    {
        private sealed class NoopEventAggregator : IEventAggregator
        {
            public void PublishEvent<TEvent>(TEvent message)
                where TEvent : class, IEvent
            {
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void should_derive_clean_title_when_a_book_is_inserted_without_one(bool postgres)
        {
            DualDatabaseFixture.Run(postgres, database =>
            {
                var events = new NoopEventAggregator();
                var author = new AuthorRepository(database, events, LogManager.GetCurrentClassLogger()).Insert(new Author
                {
                    Name = "Alex Michaelides", CleanName = "alexmichaelides", TitleSlug = "alex-michaelides", Path = "/books/Alex Michaelides", Added = DateTime.UtcNow
                });
                var books = new BookRepository(database, events);

                var book = books.Insert(new Book
                {
                    AuthorId = author.Id, Title = "De Stille Patiënt", TitleSlug = "de-stille-patient",
                    MediaType = BookMediaType.Ebook, AnyEditionOk = true, Added = DateTime.UtcNow
                });

                var stored = books.Get(book.Id);
                Assert.That(stored.CleanTitle, Is.EqualTo(StringSuperNormalizer.ComputeBookComparisonKey("De Stille Patiënt")));
                Assert.That(stored.CleanTitle, Is.Not.Empty);
            });
        }

        [TestCase(false)]
        [TestCase(true)]
        public void should_derive_clean_title_when_an_update_writes_a_null_clean_title(bool postgres)
        {
            DualDatabaseFixture.Run(postgres, database =>
            {
                var events = new NoopEventAggregator();
                var author = new AuthorRepository(database, events, LogManager.GetCurrentClassLogger()).Insert(new Author
                {
                    Name = "Alex Michaelides", CleanName = "alexmichaelides", TitleSlug = "alex-michaelides", Path = "/books/Alex Michaelides", Added = DateTime.UtcNow
                });
                var books = new BookRepository(database, events);
                var book = books.Insert(new Book
                {
                    AuthorId = author.Id, Title = "Pending Import", CleanTitle = "pendingimport", TitleSlug = "pending-import",
                    MediaType = BookMediaType.Ebook, AnyEditionOk = true, Added = DateTime.UtcNow
                });

                book.Title = "The Silent Patient";
                book.CleanTitle = null;
                books.SetFields(book, b => b.Title, b => b.CleanTitle);

                Assert.That(books.Get(book.Id).CleanTitle, Is.EqualTo(StringSuperNormalizer.ComputeBookComparisonKey("The Silent Patient")));
            });
        }

        [Test]
        public void should_keep_an_existing_clean_title()
        {
            var book = new Book { Title = "Title", CleanTitle = "custom-key" };

            book.PrepareForPersistence(null).ToList();

            Assert.That(book.CleanTitle, Is.EqualTo("custom-key"));
        }
    }
}
