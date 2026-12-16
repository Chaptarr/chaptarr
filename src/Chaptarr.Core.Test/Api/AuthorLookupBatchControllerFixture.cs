using System.Collections.Generic;
using System.Linq;
using Chaptarr.Api.V1.BookFiles;
using Chaptarr.Api.V1.ManualImport;
using Microsoft.AspNetCore.Mvc;
using NLog;
using NUnit.Framework;
using NzbDrone.Core.Books;
using NzbDrone.Core.Datastore;
using NzbDrone.Core.MediaFiles;
using NzbDrone.Core.MediaFiles.BookImport.Manual;
using NzbDrone.Core.Parser.Model;
using NzbDrone.Core.Qualities;
using static Chaptarr.Core.Test.Common.InterfaceProxy;

namespace Chaptarr.Core.Test.Api
{
    public class AuthorLookupBatchControllerFixture
    {
        [Test]
        public void book_file_query_reads_authors_in_one_batch_without_changing_input_order()
        {
            var authorsRead = new List<int[]>();
            var authors = Proxy<IAuthorService>((method, args) =>
            {
                Assert.That(method.Name, Is.EqualTo(nameof(IAuthorService.GetExistingAuthors)));
                authorsRead.Add(((IEnumerable<int>)args[0]).ToArray());
                return new List<Author> { new() { Id = 11 }, new() { Id = 12 } };
            });
            var books = Proxy<IBookService>((method, args) =>
            {
                Assert.That(method.Name, Is.EqualTo(nameof(IBookService.FindExistingBookRows)));
                Assert.That((IEnumerable<int>)args[0], Is.EqualTo(new[] { 53, 51, 53 }));
                return new List<Book> { new() { Id = 51, AuthorId = 11 }, new() { Id = 53, AuthorId = 12 } };
            });
            var files = Proxy<IMediaFileService>((method, args) =>
            {
                Assert.That(method.Name, Is.EqualTo(nameof(IMediaFileService.GetFilesByBook)));
                return new List<BookFile> { new() { Id = (int)args[0], Quality = new QualityModel(Quality.M4B) } };
            });
            var controller = new BookFileController(null, files, null, null, authors, books, null, null, LogManager.GetCurrentClassLogger(), null);

            var result = controller.GetBookFiles(null, new List<int>(), new List<int> { 53, 51, 53 }, null);

            Assert.That(authorsRead.Single(), Is.EquivalentTo(new[] { 11, 12 }));
            Assert.That(result.Select(file => (file.Id, file.AuthorId)), Is.EqualTo(new[] { (53, 12), (51, 11), (53, 12) }));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void manual_preview_resolves_authors_once_and_checks_missing_ids(bool missing)
        {
            var bookReads = new List<int>();
            var authorReads = new List<int[]>();
            var authors = Proxy<IAuthorService>((method, args) =>
            {
                Assert.That(method.Name, Is.EqualTo(nameof(IAuthorService.GetExistingAuthors)));
                authorReads.Add(((IEnumerable<int>)args[0]).ToArray());
                return missing ? new List<Author>() : new List<Author> { new() { Id = 11 } };
            });
            var books = Proxy<IBookService>((method, args) =>
            {
                Assert.That(method.Name, Is.EqualTo(nameof(IBookService.GetBook)));
                bookReads.Add((int)args[0]);
                return new Book { Id = (int)args[0], AuthorId = 11 };
            });
            var manual = Proxy<IManualImportService>((method, args) =>
            {
                Assert.That(method.Name, Is.EqualTo(nameof(IManualImportService.UpdateItems)));
                var items = (List<ManualImportItem>)args[0];
                Assert.That(items.Select(item => (item.Author?.Id, item.Book?.Id)), Is.EqualTo(new (int?, int?)[] { (11, 51), (11, 51), (null, null) }));
                return new List<ManualImportItem>();
            });
            var controller = new ManualImportController(manual, authors, null, books, null, null, LogManager.GetCurrentClassLogger());
            var resources = new List<ManualImportUpdateResource>
            {
                new() { AuthorId = 11, BookId = 51, Path = "/files/one.m4b" },
                new() { AuthorId = 11, BookId = 51, Path = "/files/two.m4b" },
                new() { Path = "/files/unmatched.m4b" }
            };

            if (missing)
            {
                Assert.That(() => controller.UpdateItems(resources), Throws.TypeOf<ModelNotFoundException>().With.Message.Contains("Author with ID 11"));
                Assert.That(bookReads, Is.Empty);
            }
            else
            {
                Assert.That(controller.UpdateItems(resources), Is.TypeOf<AcceptedResult>());
                Assert.That(bookReads, Is.EqualTo(new[] { 51 }));
            }
            Assert.That(authorReads.Single(), Is.EqualTo(new[] { 11 }));
        }
    }
}
