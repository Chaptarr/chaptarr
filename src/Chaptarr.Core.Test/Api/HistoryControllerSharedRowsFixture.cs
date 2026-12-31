using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using Chaptarr.Api.V1.History;
using Chaptarr.Core.Test.Common;
using Chaptarr.Http;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using NLog;
using NUnit.Framework;
using NzbDrone.Core.Books;
using NzbDrone.Core.CustomFormats;
using NzbDrone.Core.Datastore;
using NzbDrone.Core.DecisionEngine.Specifications;
using NzbDrone.Core.History;
using NzbDrone.Core.MediaFiles;
using NzbDrone.Core.Messaging.Events;
using NzbDrone.Core.Parser.Model;
using NzbDrone.Core.Qualities;
using static Chaptarr.Core.Test.Common.InterfaceProxy;

namespace Chaptarr.Core.Test.Api
{
    [TestFixture]
    [NonParallelizable]
    public class HistoryControllerSharedRowsFixture
    {
        [Test]
        public void rows_of_one_book_read_its_files_and_editions_once(
            [Values(false, true)] bool postgres, [Values("paged", "since", "author", "book")] string route)
        {
            DualDatabaseFixture.Run(postgres, database =>
            {
                var logger = LogManager.GetCurrentClassLogger();
                var events = Proxy<IEventAggregator>((_, _) => null);
                var sql = new List<string>();
                var observed = Proxy<IMainDatabase>((method, args) =>
                {
                    if (method.Name != nameof(IMainDatabase.OpenConnection)) return method.Invoke(database, args);
                    var connection = database.OpenConnection();
                    return Proxy<IDbConnection>((connectionMethod, connectionArgs) =>
                    {
                        var value = connectionMethod.Invoke(connection, connectionArgs);
                        return value is IDbCommand command ? Proxy<IDbCommand>((commandMethod, commandArgs) =>
                        {
                            if (commandMethod.Name == nameof(IDbCommand.ExecuteReader)) sql.Add(command.CommandText);
                            return commandMethod.Invoke(command, commandArgs);
                        }) : value;
                    });
                });

                var author = new AuthorRepository(database, events, logger).Insert(new Author
                {
                    Name = "Writer", CleanName = "writer", SortName = "writer", TitleSlug = "writer", Path = "/fixture/writer", Added = DateTime.UtcNow
                });
                var historyRows = new HistoryRepository(observed, events);
                var books = Enumerable.Range(0, 2).Select(index =>
                {
                    var book = new BookRepository(database, events).Insert(new Book
                    {
                        AuthorId = author.Id, Title = "Book " + index, TitleSlug = "book-" + index, CleanTitle = "book" + index,
                        MediaType = BookMediaType.Audiobook, Added = DateTime.UtcNow
                    });
                    var edition = new EditionRepository(database, events).Insert(new Edition
                    {
                        BookId = book.Id, Title = "Edition " + index, TitleSlug = "edition-" + index, ForeignEditionId = "gr:" + index,
                        Monitored = true
                    });
                    // Only the first book has files: rows must keep their own book's values.
                    for (var part = 0; index == 0 && part < 3; part++)
                    {
                        new MediaFileRepository(database, events).Insert(new BookFile
                        {
                            EditionId = edition.Id, Path = $"/fixture/writer/{part}.mp3", Part = part, MediaType = "audiobook",
                            Quality = new QualityModel(Quality.MP3), MediaInfo = new MediaInfoModel(), Modified = DateTime.UtcNow, DateAdded = DateTime.UtcNow
                        });
                    }

                    for (var row = 0; row < 5; row++)
                    {
                        historyRows.Insert(new EntityHistory
                        {
                            AuthorId = author.Id, BookId = book.Id, SourceTitle = $"Row {index}-{row}", Quality = new QualityModel(Quality.MP3),
                            Date = DateTime.UtcNow, EventType = EntityHistoryEventType.BookFileImported
                        });
                    }

                    return book;
                }).ToList();

                var controller = new HistoryController(new SeriesBookLinkService(new SeriesBookLinkRepository(database, events)),
                    Proxy<IHistoryService>((method, args) => method.Name switch
                    {
                        nameof(IHistoryService.Paged) => historyRows.GetPaged((PagingSpec<EntityHistory>)args[0]),
                        nameof(IHistoryService.Since) => historyRows.Since((DateTime)args[0], null),
                        nameof(IHistoryService.GetByAuthor) => historyRows.GetByAuthor((int)args[0], null),
                        nameof(IHistoryService.GetByBook) => historyRows.GetByBook((int)args[0], null),
                        _ => throw new NotImplementedException(method.Name)
                    }),
                    Proxy<ICustomFormatCalculationService>((_, _) => new List<CustomFormat>()),
                    Proxy<IUpgradableSpecification>((_, _) => false), null, Proxy<IAuthorService>((_, _) => author))
                {
                    ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
                };

                sql.Clear();
                var result = route switch
                {
                    "paged" => controller.GetHistory(new PagingRequestResource { Page = 1, PageSize = 20 }, true, true, null, null, null).Records,
                    "since" => controller.GetHistorySince(DateTime.UtcNow.AddDays(-1), includeAuthor: true, includeBook: true),
                    _ => controller.GetAuthorHistory(author.Id, route == "book" ? books[0].Id : null, includeAuthor: true, includeBook: true)
                };

                var returnedBooks = route == "book" ? 1 : 2;
                Assert.Multiple(() =>
                {
                    Assert.That(result.Select(row => row.SourceTitle), Is.EquivalentTo(
                        Enumerable.Range(0, returnedBooks).SelectMany(index => Enumerable.Range(0, 5).Select(row => $"Row {index}-{row}"))));
                    Assert.That(result.All(row => row.Book.Id == row.BookId && row.Book.HasFiles == (row.BookId == books[0].Id)), Is.True);
                    Assert.That(result.All(row => row.Author.Id == author.Id), Is.True);
                    Assert.That(sql.Count(text => text.Contains("FROM \"BookFiles\"")), Is.EqualTo(returnedBooks));
                    Assert.That(sql.Count(text => text.Contains("FROM \"Editions\"")), Is.EqualTo(returnedBooks));
                });
            });
        }
    }
}
