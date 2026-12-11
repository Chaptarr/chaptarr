using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Chaptarr.Core.Test.Common;
using NUnit.Framework;
using NzbDrone.Core.Books;
using NzbDrone.Core.Books.Events;
using NzbDrone.Core.Exceptions;
using NzbDrone.Core.MetadataSource;
using NzbDrone.Core.MetadataSource.BookInfo;
using static Chaptarr.Core.Test.Common.InterfaceProxy;

namespace Chaptarr.Core.Test.Books
{
    public partial class AuthorSyncOptionsFixture
    {
        [Test]
        public void author_reads_after_cancellation_cannot_reuse_a_read_started_before_it([Values] bool postgres)
        {
            DualDatabaseFixture.Run(postgres, database =>
            {
                const string providerId = "hc:123456";
                var h = new Harness(database);
                h.Import(h.Request("audiobook", false));
                h.Scan();
                h.MetadataError = new BookInfoException("Initial metadata outage");
                var request = h.Request("ebook", false);
                request.SearchForMissingBooks = true;
                h.Import(request);
                h.Pending.Handle(new AuthorSetupMetadataRefusedEvent(h.Author, providerId,
                    new AuthorTerminalException("author_no_primary_works", providerId, null, "Declared author stop", true)));
                var pending = h.Pending.GetByProviderId(providerId);
                h.Pending.RetryNow(pending.Id);
                var original = h.AuthorRows.FindByHardcoverId(providerId);
                Assert.That(original.AddOptions?.EbookSetupPendingImportId, Is.EqualTo(pending.Id));
                h.Authors.SetAddOptions(original);

                using var rowRead = new ManualResetEventSlim();
                using var allowReturn = new ManualResetEventSlim();
                var captureFirstRead = 1;
                Set(h.Authors, "_authorRepository", Proxy<IAuthorRepository>((method, args) =>
                {
                    var result = method.Invoke(h.AuthorRows, args);
                    if (method.Name == nameof(IAuthorRepository.Get) && args[0] is int &&
                        Interlocked.Exchange(ref captureFirstRead, 0) == 1)
                    {
                        rowRead.Set();
                        Assert.That(allowReturn.Wait(TimeSpan.FromSeconds(10)), Is.True, "The test did not release the old read.");
                    }
                    return result;
                }));

                var inFlight = Task.Run(() => h.Authors.GetAuthor(original.Id));
                try
                {
                    Assert.That(rowRead.Wait(TimeSpan.FromSeconds(10)), Is.True, "The old read did not reach the repository.");
                    h.Pending.Cancel(pending.Id);
                    Assert.That(h.AuthorRows.Get(original.Id).AddOptions, Is.Null, "Cancellation must be durable before releasing the old read.");
                }
                finally
                {
                    allowReturn.Set();
                }

                Assert.That(inFlight.GetAwaiter().GetResult().AddOptions, Is.Not.Null, "The read captured its snapshot before cancellation.");
                Assert.Multiple(() =>
                {
                    Assert.That(h.Authors.GetAuthor(original.Id).AddOptions, Is.Null);
                    Assert.That(h.Authors.FindByProviderId("hc", "123456").AddOptions, Is.Null);
                    Assert.That(h.Authors.FindByName(original.Name).AddOptions, Is.Null);
                });
            });
        }

        [Test]
        public void a_book_read_reuses_its_joined_author_and_still_loads_an_author_without_editions([Values] bool postgres)
        {
            DualDatabaseFixture.Run(postgres, database =>
            {
                var h = new Harness(database);
                h.Import(h.Request("audiobook", false));
                var author = h.Author;
                var withEdition = h.BookRows.GetBooks(author.Id).Single();
                var withoutEdition = h.BookRows.Insert(new Book
                {
                    AuthorId = author.Id, Title = "Awaiting editions", CleanTitle = "awaitingeditions",
                    TitleSlug = "awaiting-editions", MediaType = BookMediaType.Audiobook, Added = DateTime.UtcNow
                });
                var singleReads = 0;
                Set(h.Authors, "_authorRepository", Proxy<IAuthorRepository>((method, args) =>
                {
                    if (method.Name == nameof(IAuthorRepository.Get) && args[0] is int) singleReads++;
                    return method.Invoke(h.AuthorRows, args);
                }));

                var joined = h.Books.GetBook(withEdition.Id);
                Assert.Multiple(() =>
                {
                    Assert.That(joined.Author.Id, Is.EqualTo(author.Id));
                    Assert.That(joined.Author.AudiobookQualityProfileId, Is.EqualTo(author.AudiobookQualityProfileId));
                    Assert.That(joined.Editions, Has.Count.EqualTo(1));
                    Assert.That(singleReads, Is.Zero);
                });
                Assert.That(h.Books.GetBook(withoutEdition.Id).Author.Id, Is.EqualTo(author.Id));
                Assert.That(singleReads, Is.EqualTo(1));
            });
        }
    }
}
