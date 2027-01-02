using System;
using System.Collections.Generic;
using System.Linq;
using Chaptarr.Core.Test.Common;
using NLog;
using NUnit.Framework;
using NzbDrone.Common.Cache;
using NzbDrone.Core.Books;
using NzbDrone.Core.Configuration;
using NzbDrone.Core.MediaFiles;
using NzbDrone.Core.MediaFiles.BookImport;
using NzbDrone.Core.MediaFiles.BookImport.Services;
using NzbDrone.Core.MediaFiles.TagExtraction;
using NzbDrone.Core.Messaging.Events;
using static Chaptarr.Core.Test.Common.InterfaceProxy;

namespace Chaptarr.Core.Test.MediaFiles.BookImport
{
    [TestFixture]
    public class SeriesTagMatchingFixture
    {
        [Test]
        public void series_tags_preserve_the_selected_qualified_edition_on_both_databases(
            [Values(false, true)] bool postgres,
            [Values("Seven and the Swift (International Edition)", "Seven and the Swift: An Epic Romantic Fantasy", "Seven and the Swift: An Epic Romantic Fantasy (Shield of Sparrows Book 3)")] string title)
        {
            DualDatabaseFixture.Run(postgres, database =>
            {
                var logger = LogManager.GetCurrentClassLogger();
                var events = Proxy<IEventAggregator>((_, _) => null);
                var authors = new AuthorRepository(database, events, logger);
                var author = authors.Insert(new Author { Name = "Devney Perry", CleanName = "devneyperry", SortName = "Devney Perry", TitleSlug = "devney-perry", Path = "/library", Added = DateTime.UtcNow });
                var books = new BookRepository(database, events);
                var editions = new EditionRepository(database, events);
                var links = new SeriesBookLinkRepository(database, events);
                var series = new NzbDrone.Core.Datastore.BasicRepository<Series>(database, events).Insert(new Series { Title = "Shield of Sparrows", GoodreadsSeriesId = "gr:1", MediaType = BookMediaType.Audiobook });
                Edition Seed(int id, string bookTitle, string editionTitle, string position)
                {
                    var book = books.Insert(new Book { AuthorId = author.Id, Title = bookTitle, CleanTitle = bookTitle.ToLowerInvariant(), TitleSlug = "book-" + id,
                        MediaType = BookMediaType.Audiobook, Added = DateTime.UtcNow, HardcoverBookId = "hc:" + id, BaseBookId = "hc:" + id, AnyEditionOk = true, SeriesName = series.Title, SeriesPosition = position });
                    links.Insert(new SeriesBookLink { BookId = book.Id, SeriesId = series.Id, Position = position });
                    return editions.Insert(new Edition { BookId = book.Id, Title = editionTitle, Subtitle = id == 1 ? "An Epic Romantic Fantasy" : null,
                        MatchingTitle = NzbDrone.Core.Books.Extensions.StringSuperNormalizer.ComputeMatchingTitle(editionTitle), ForeignEditionId = "gr:" + id,
                        Format = "audiobook", ReadingFormatId = 2, Language = "eng", Monitored = true });
                }
                var target = Seed(1, "Seven and the Swift", title, "3");
                Seed(2, "Shield of Sparrows", "Shield of Sparrows", "1");
                Seed(3, "Shield of Sparrows (Part 1 of 2) [Dramatized Adaptation]", "Shield of Sparrows (Part 1 of 2) [Dramatized Adaptation]", "1, Part 1");
                var aliases = new ProviderAliasService(new ProviderAliasRepository(database, events));
                var authorService = new AuthorService(authors, events, null, null, null, new CacheManager(), books, null, logger, null, null, null, database, aliases);
                var editionService = new EditionService(editions, events, logger);
                var bookService = new BookService(books, editionService, events, authorService, null, null, links, null, logger, providerAliasService: aliases);
                var fts = new EditionFtsRepository(database, logger);
                fts.RebuildIndex();
                var matcher = new FileMatchingService(Proxy<IMatchingUploadLogger>((_, _) => null), null, new ContainmentValidator(new TagNormalizer(), logger), null, null, null, null,
                    ConfigServiceTestProxy.Create(usePathAsTagsFallback: false), authorService, events, null, fts, bookService, editionService, editions, null, logger);
                foreach (var prefix in new[] { "", "ID3v2:TXXX:", "MP4:----:com.apple.iTunes:", "MP4:----:com.pilabor.tone:", "XIPH:", "ASF:", "APE:" })
                {
                    var tags = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase) { ["TITLE"] = new() { title }, ["ALBUM"] = new() { "Seven and the Swift" }, ["ARTIST"] = new() { author.Name } };
                    if (prefix.Length != 0)
                    {
                        tags[prefix + "SERIES"] = new() { series.Title };
                        tags[prefix + (prefix.Contains("com.pilabor.tone") ? "PART" : "SERIES-PART")] = new() { "3 - Shield of Sparrows" };
                        TagCanonicalizer.AddCanonicalKeys(tags);
                    }
                    var result = matcher.HolyGrailMatchFile(new DiscoveredFileWithMetadata { Path = "/downloads/book.m4b", AllTags = tags }, BookMediaType.Audiobook, restrictToAuthorId: author.Id);
                    Assert.That(result, Is.Not.Null, prefix);
                    Assert.That(result.EditionId, Is.EqualTo(target.Id), prefix);
                    Assert.That(result.BookId, Is.EqualTo(target.BookId), prefix);
                }
            });
        }

        // Each case: series | other book, its position and edition | the file's own book and position |
        // file tags (TITLE, ALBUM, GROUPING) | folder. The file must never be matched to the other book.
        private static readonly string[] SiblingCases =
        {
            // Book 1 is titled like the series, so the tags of every later book contain its title.
            "Legacy Earth|Legacy Earth|1|Legacy Earth|P. O. W.||P.O.W.|Series: Legacy Earth, Book 8||Ross Buzzell - Legacy Earth 08 - P.O.W",
            "Legacy Earth|Legacy Earth|1|Legacy Earth|P. O. W.|||||Ross Buzzell - Legacy Earth 08 - P.O.W",
            "The Example Saga|The Example Saga|1|The Example Saga: Volume 1|The Sixth Book|6|The Sixth Book: The Example Saga, Book 6|The Sixth Book: The Example Saga, Book 6: The Sixth Book|The Example Saga #6|The Sixth Book",
            "Beware of Chicken|Beware of Chicken|1|Beware of Chicken|Beware of Chicken 2|2|Beware of Chicken 2: A Xianxia Cultivation Novel|Beware of Chicken 2: A Xianxia Cultivation Novel: Book 2||2 Beware of Chicken 2",
            "Author's Nightmare|Author's Nightmare: A Grimdark Isekai LitRPG|1|Author's Nightmare: A Grimdark Isekai LitRPG|Author's Nightmare 2|2|Author's Nightmare 2: A Grimdark Isekai LitRPG|Author's Nightmare 2: A Grimdark Isekai LitRPG||2 Author's Nightmare 2",

            // Without the series name and number, these titles come down to "the", "all the" and "the path of".
            "The Primal Hunter|The Primal Hunter 15|15|The Primal Hunter 15|The Primal Hunter 7|7|The Primal Hunter 7 - A LitRPG Adventure|The Primal Hunter 7 - A LitRPG Adventure: Book Seven||7 The Primal Hunter 7",
            "All the Skills|All The Skills 5|5|All the Skills 5|All the Skills 3|3|All the Skills 3: A Deck-Building LitRPG: All the Skills, Book 3|All the Skills 3: A Deck-Building LitRPG||3 All the Skills 3",
            "The Path of Ascension|The Path of Ascension 11|11|The Path of Ascension 11|The Path of Ascension 8|8|The Path of Ascension 8: A LitRPG Adventure|The Path of Ascension 8: A LitRPG Adventure: A LitRPG Adventure||8 The Path of Ascension 8"
        };

        [Test]
        public void file_is_not_matched_to_another_book_of_its_series(
            [ValueSource(nameof(SiblingCases))] string scenario,
            [Values(true, false)] bool ownBookInLibrary)
        {
            var c = scenario.Split('|');
            var titles = MatchInSeries(c[0], ownBookInLibrary ? new[] { (c[1], c[2], c[3]), (c[4], c[5], c[4]) } : new[] { (c[1], c[2], c[3]) },
                c[6], c[7], c[8], c[9]);
            Assert.That(titles, ownBookInLibrary ? Is.EqualTo(c[4]) : Is.Null);
        }

        // The same titles still match the files that belong to them.
        [TestCase("Beware of Chicken", "Beware of Chicken", "1", "Beware of Chicken", "Beware of Chicken: A Xianxia Cultivation Novel", "Beware of Chicken: Book 1")]
        [TestCase("Beware of Chicken", "Beware of Chicken", "1", "Beware of Chicken", "Beware of Chicken 1: A Xianxia Cultivation Novel", "Beware of Chicken")]
        [TestCase("The Primal Hunter", "The Primal Hunter 15", "15", "The Primal Hunter 15", "The Primal Hunter 15 - A LitRPG Adventure", "The Primal Hunter 15")]
        [TestCase("Author's Nightmare", "Author's Nightmare", "1", "Author's Nightmare: A Grimdark Isekai LitRPG", "Author's Nightmare: A Grimdark Isekai LitRPG", "Author's Nightmare, Book 1")]
        [TestCase("The Primal Hunter", "The Primal Hunter 7", "8", "The Primal Hunter 7: A LitRPG Adventure", "The Primal Hunter 7: A LitRPG Adventure", "The Primal Hunter 7")]
        [TestCase("Jack & Jill", "Dawn of Forever", "3", "Dawn of Forever: Jack & Jill Series, Book 3", "Dawn of Forever", "Dawn of Forever")]
        [TestCase("Legacy Earth", "Legacy Earth Box Set", "1-3", "Legacy Earth: Books 1-3", "Legacy Earth: Books 1-3", "Legacy Earth 1-3 - Box Set")]
        public void file_still_matches_its_own_book(string seriesName, string bookTitle, string position, string editionTitle, string titleTag, string albumTag)
        {
            Assert.That(MatchInSeries(seriesName, new[] { (bookTitle, position, editionTitle) }, titleTag, albumTag, null, "book"), Is.EqualTo(bookTitle));
        }

        // Each series name states its own number, so the number after one is not a position in the other.
        [TestCase("Solar Empire 2: Dawn (Collected Adventures)", true)]
        [TestCase("Solar Empire 3: Dawn (Collected Adventures)", false)]
        public void number_after_a_series_name_is_only_compared_with_that_series(string titleTag, bool expected)
        {
            var matched = MatchInSeries("Solar Empire", new[] { ("Dawn", "2", "Dawn") }, titleTag, null, null, "book",
                secondSeries: ("Collected Adventures", "5"), usePath: false, strictness: BookMatchingStrictness.Strict);
            Assert.That(matched, expected ? Is.EqualTo("Dawn") : Is.Null);
        }

        // "Dune Messiah" names one book; only "Dune: Subtitle" is as generic as the series name.
        [Test]
        public void title_that_starts_with_the_series_name_is_not_a_generic_series_title()
        {
            Assert.That(MatchInSeries("Dune", new[] { ("Dune Messiah", "2", "Dune Messiah") }, "Dune Messiah (Dune Book 1)", null, null, "book",
                usePath: false), Is.EqualTo("Dune Messiah"));
        }

        private static string MatchInSeries(string seriesName, (string Title, string Position, string EditionTitle)[] seeds,
            string titleTag, string albumTag, string groupingTag, string folder,
            (string Name, string Position)? secondSeries = null, bool usePath = true, BookMatchingStrictness strictness = BookMatchingStrictness.Balanced)
        {
            string matched = null;
            DualDatabaseFixture.Run(false, database =>
            {
                var logger = LogManager.GetCurrentClassLogger();
                var events = Proxy<IEventAggregator>((_, _) => null);
                var authors = new AuthorRepository(database, events, logger);
                var author = authors.Insert(new Author { Name = "Ross Buzzell", CleanName = "rossbuzzell", SortName = "Ross Buzzell", TitleSlug = "ross-buzzell", Path = "/library", Added = DateTime.UtcNow });
                var books = new BookRepository(database, events);
                var editions = new EditionRepository(database, events);
                var links = new SeriesBookLinkRepository(database, events);
                var series = new NzbDrone.Core.Datastore.BasicRepository<Series>(database, events).Insert(new Series { Title = seriesName, GoodreadsSeriesId = "gr:1", MediaType = BookMediaType.Audiobook });
                var second = secondSeries == null ? null : new NzbDrone.Core.Datastore.BasicRepository<Series>(database, events).Insert(new Series { Title = secondSeries.Value.Name, GoodreadsSeriesId = "gr:2", MediaType = BookMediaType.Audiobook });
                var titlesById = new Dictionary<int, string>();
                foreach (var seed in seeds)
                {
                    var id = titlesById.Count + 1;
                    var inSeries = !string.IsNullOrEmpty(seed.Position);
                    var book = books.Insert(new Book { AuthorId = author.Id, Title = seed.Title, CleanTitle = seed.Title.ToLowerInvariant(), TitleSlug = "book-" + id,
                        MediaType = BookMediaType.Audiobook, Added = DateTime.UtcNow, HardcoverBookId = "hc:" + id, BaseBookId = "hc:" + id, AnyEditionOk = true,
                        SeriesName = inSeries ? seriesName : null, SeriesPosition = inSeries ? seed.Position : null });
                    if (inSeries) links.Insert(new SeriesBookLink { BookId = book.Id, SeriesId = series.Id, Position = seed.Position });
                    if (second != null) links.Insert(new SeriesBookLink { BookId = book.Id, SeriesId = second.Id, Position = secondSeries.Value.Position });
                    editions.Insert(new Edition { BookId = book.Id, Title = seed.EditionTitle, ForeignEditionId = "gr:" + id,
                        MatchingTitle = NzbDrone.Core.Books.Extensions.StringSuperNormalizer.ComputeMatchingTitle(seed.EditionTitle),
                        Format = "audiobook", ReadingFormatId = 2, Language = "eng", Monitored = true });
                    titlesById[book.Id] = seed.Title;
                }

                var aliases = new ProviderAliasService(new ProviderAliasRepository(database, events));
                var authorService = new AuthorService(authors, events, null, null, null, new CacheManager(), books, null, logger, null, null, null, database, aliases);
                var editionService = new EditionService(editions, events, logger);
                var bookService = new BookService(books, editionService, events, authorService, null, null, links, null, logger, providerAliasService: aliases);
                var fts = new EditionFtsRepository(database, logger);
                fts.RebuildIndex();
                var matcher = new FileMatchingService(Proxy<IMatchingUploadLogger>((_, _) => null), null, new ContainmentValidator(new TagNormalizer(), logger), null, null, null, null,
                    ConfigServiceTestProxy.Create(strictness, usePathAsTagsFallback: usePath), authorService, events, null, fts, bookService, editionService, editions, null, logger);
                var tags = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
                foreach (var (key, value) in new[] { ("TITLE", titleTag), ("ALBUM", albumTag), ("GROUPING", groupingTag) })
                {
                    if (!string.IsNullOrEmpty(value)) tags[key] = new() { value };
                }

                if (tags.Count > 0) tags["ARTIST"] = new() { author.Name };
                var file = new DiscoveredFileWithMetadata { Path = $"/downloads/{author.Name}/{folder}/{folder}.m4b", AllTags = tags, DurationSeconds = 40440 };
                var result = matcher.HolyGrailMatchFile(file, BookMediaType.Audiobook, restrictToAuthorId: author.Id);
                matched = result == null ? null : titlesById[result.BookId];
            });
            return matched;
        }
    }
}
