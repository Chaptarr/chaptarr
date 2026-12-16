using Chaptarr.Core.Test.Common;
using System;
using System.Collections.Generic;
using System.Linq;
using NLog;
using NUnit.Framework;
using Chaptarr.Core.Test;
using NzbDrone.Common.Cache;
using NzbDrone.Core.Authors;
using NzbDrone.Core.Books;
using NzbDrone.Core.MediaFiles.BookImport;
using NzbDrone.Core.MediaFiles.BookImport.Services;
using NzbDrone.Core.Messaging.Events;
using static Chaptarr.Core.Test.Common.InterfaceProxy;

namespace Chaptarr.Core.Test.MediaFiles.BookImport
{
    [TestFixture]
    public class EbookTieBreakFixture
    {
        [Test]
        public void equally_matching_editions_prefer_monitored_regardless_of_row_or_order(
            [Values(false, true)] bool postgres,
            [Values(BookMediaType.Ebook, BookMediaType.Audiobook)] BookMediaType mediaType,
            [Values(false, true)] bool clonedBook,
            [Values(false, true)] bool monitoredFirst)
        {
            DualDatabaseFixture.Run(postgres, database =>
            {
                var logger = LogManager.GetCurrentClassLogger();
                var events = Proxy<IEventAggregator>((_, _) => null);
                var authors = new AuthorRepository(database, events, logger);
                var author = authors.Insert(new Author { Name = "Louisa May Alcott", CleanName = "louisamayalcott",
                    SortName = "louisamayalcott", TitleSlug = "louisa-may-alcott", Path = "/library/Alcott", Added = DateTime.UtcNow });
                var books = new BookRepository(database, events);
                var editions = new EditionRepository(database, events);
                var candidates = new List<Edition>();
                Book book = null;
                for (var index = 0; index < 2; index++)
                {
                    if (book == null || clonedBook)
                    {
                        book = books.Insert(new Book { AuthorId = author.Id, Title = "The Annotated Little Women",
                            CleanTitle = "the annotated little women", TitleSlug = "little-women-" + index,
                            MediaType = mediaType, BaseBookId = "gr:little-women", Added = DateTime.UtcNow, AnyEditionOk = true });
                    }

                    candidates.Add(editions.Insert(new Edition { BookId = book.Id, Title = book.Title,
                        MatchingTitle = book.CleanTitle, ForeignEditionId = "gr:constructed-little-women-" + index,
                        Publisher = "W. W. Norton & Company", ReleaseDate = new DateTime(2015, 1, 1), Language = "eng",
                        ReadingFormatId = mediaType == BookMediaType.Ebook ? 3 : 2,
                        DurationSeconds = mediaType == BookMediaType.Audiobook ? 36000 : null,
                        NarratorNames = mediaType == BookMediaType.Audiobook ? new() { "Alice Reader" } : new(),
                        Monitored = (index == 0) == monitoredFirst }));
                }

                var aliases = new ProviderAliasService(new ProviderAliasRepository(database, events));
                var authorService = new AuthorService(authors, events, null, null, null, new CacheManager(), books,
                    null, logger, null, null, null, database, aliases);
                var editionService = new EditionService(editions, events, logger);
                var bookService = new BookService(books, editionService, events, authorService, null, null,
                    new SeriesBookLinkRepository(database, events), null, logger, providerAliasService: aliases);
                var fts = new EditionFtsRepository(database, logger);
                fts.RebuildIndex();
                var matcher = new FileMatchingService(null, null, new ContainmentValidator(new TagNormalizer(), logger),
                    null, null, null, null, ConfigServiceTestProxy.Create(usePathAsTagsFallback: false), authorService,
                    events, null, fts, bookService, editionService, editions, null, logger);
                var file = new DiscoveredFileWithMetadata
                {
                    Path = "/matching-tie/book." + (mediaType == BookMediaType.Ebook ? "epub" : "m4b"),
                    DurationSeconds = mediaType == BookMediaType.Audiobook ? 36000 : null,
                    AllTags = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["TITLE"] = new() { book.Title }, ["ARTIST"] = new() { author.Name },
                        ["PUBLISHER"] = new() { "W. W. Norton & Company" }, ["YEAR"] = new() { "2015" }
                    }
                };
                if (mediaType == BookMediaType.Audiobook) file.AllTags["NARRATOR"] = new() { "Alice Reader" };

                var match = matcher.HolyGrailMatchFile(file, mediaType, author.Id);
                Assert.That(match?.EditionId, Is.EqualTo(candidates.Single(edition => edition.Monitored).Id));

                var unmonitored = candidates.Single(edition => !edition.Monitored);
                // Same year, different days. Keep the calendar day written in the file, even across UTC midnight.
                unmonitored.ReleaseDate = new DateTime(2015, 9, 8);
                editions.Update(unmonitored);
                file.AllTags["custom"] = new() { "2015-09-06", "2015-09-08T00:30:00+11:00" };
                var day = matcher.HolyGrailMatchFile(file, mediaType, author.Id);
                Assert.That(day?.EditionId, Is.EqualTo(unmonitored.Id));
                var signal = day.Provenance.SupportingSignals.Single(s => s.Type == "publication_date");
                Assert.That(signal.Observed, Is.EqualTo("2015-09-08T00:30:00+11:00"));
                Assert.That(signal.Expected, Is.EqualTo("2015-09-08"));
                var range = day.Provenance.EvidenceValues.Single(v => v.Value == signal.Observed)
                    .Ranges.Single(r => r.Type == signal.Type);
                Assert.That(signal.Observed[range.Start..range.End], Is.EqualTo("2015-09-08"));
                file.AllTags.Remove("custom");

                unmonitored.ReleaseDate = new DateTime(2016, 1, 1);
                editions.Update(unmonitored);
                file.AllTags["YEAR"] = new() { "2020" };
                Assert.That(matcher.HolyGrailMatchFile(file, mediaType, author.Id)?.EditionId,
                    Is.EqualTo(candidates.Single(edition => edition.Monitored).Id), "unmatched years have no preference");
                file.AllTags["YEAR"] = new() { "2016-07-01", "2016-11-01T12:00:00Z" };
                var exact = matcher.HolyGrailMatchFile(file, mediaType, author.Id);
                Assert.That(exact?.EditionId, Is.EqualTo(unmonitored.Id));
                Assert.That(exact.Provenance.SupportingSignals.Single(s => s.Type == "publication_year").Observed,
                    Is.EqualTo("2016-07-01"));
                file.AllTags["YEAR"] = new() { "2015" };
                unmonitored.Isbn13 = "9781596067318";
                editions.Update(unmonitored);
                file.AllTags["custom"] = new() { unmonitored.Isbn13 };
                var byIsbn = matcher.HolyGrailMatchFile(file, mediaType, author.Id);
                Assert.That(byIsbn?.EditionId, Is.EqualTo(unmonitored.Id));
                Assert.That(byIsbn.Provenance.MatchedVia, Is.EqualTo("provider_identifier"));

                // The monitored edition must not win a tie outside the ISBN subset.
                var sibling = editions.Insert(new Edition
                {
                    BookId = unmonitored.BookId, Title = book.Title, MatchingTitle = book.CleanTitle,
                    ForeignEditionId = "gr:constructed-little-women-2", ReadingFormatId = unmonitored.ReadingFormatId,
                    Isbn13 = unmonitored.Isbn13, ReleaseDate = new DateTime(2017, 1, 1),
                    DurationSeconds = unmonitored.DurationSeconds, NarratorNames = unmonitored.NarratorNames,
                    Publisher = unmonitored.Publisher, Language = unmonitored.Language
                });
                fts.RebuildIndex();
                file.AllTags["YEAR"] = new() { "2017" };
                var shared = matcher.HolyGrailMatchFile(file, mediaType, author.Id);
                Assert.That(shared?.EditionId, Is.EqualTo(sibling.Id));
                Assert.That(shared.Provenance.SupportingSignals.Select(s => s.Type),
                    Does.Contain("provider_identifier").And.Contain("publication_year"));
                Assert.That(shared.Provenance.SupportingSignals.Single(s => s.Type == "provider_identifier").Observed,
                    Is.EqualTo(unmonitored.Isbn13));

                file.AllTags["YEAR"] = new() { "2015" };
                var outside = matcher.HolyGrailMatchFile(file, mediaType, author.Id);
                Assert.That(outside?.EditionId, Is.AnyOf(sibling.Id, unmonitored.Id));
                Assert.That(outside.Provenance.MatchedVia, Is.EqualTo("provider_identifier"));

                if (mediaType == BookMediaType.Audiobook && !clonedBook)
                {
                    // A fully evidenced competing narrator must still defeat both ISBN hits.
                    var other = candidates.Single(edition => edition.Monitored);
                    other.NarratorNames = new() { "Susan Parker" };
                    editions.Update(other);
                    file.AllTags["NARRATOR"] = new() { "Susan Parker" };
                    file.AllTags["YEAR"] = new() { "2017" };
                    var byNarrator = matcher.HolyGrailMatchFile(file, mediaType, author.Id);
                    Assert.That(byNarrator?.EditionId, Is.EqualTo(other.Id));
                    Assert.That(byNarrator.Provenance.MatchedVia, Is.Not.EqualTo("provider_identifier"));
                }
            });
        }

        private sealed class StubEditionFtsRepository : StagedEditionFtsStub
        {
            private readonly List<EditionFtsMatch> _results;

            public StubEditionFtsRepository(List<EditionFtsMatch> results)
            {
                _results = results ?? new List<EditionFtsMatch>();
            }

            public override bool FtsTableExists() => true;
            public override void RebuildIndex() { }

            protected override List<EditionFtsMatch> SelectEditions(int? authorId, IEnumerable<string> tokens, BookMediaType mediaType, int limit)
            {
                return _results;
            }

        }

        private sealed class StubAuthorService : IAuthorService
        {
            private readonly Author _author;

            public StubAuthorService(Author author)
            {
                _author = author;
            }

            public Author GetAuthor(int authorId) => _author;
            public List<Author> GetExistingAuthors(IEnumerable<int> authorIds) => throw new NotImplementedException();
            public List<Author> GetAuthors(IEnumerable<int> authorIds) => throw new NotImplementedException();
            public Author AddAuthor(Author newAuthor, bool doRefresh) => throw new NotImplementedException();
            public List<Author> AddAuthors(List<Author> newAuthors, bool doRefresh) => throw new NotImplementedException();
            public Author FindByProviderId(string provider, string providerId) => throw new NotImplementedException();
            public Author FindByName(string title) => throw new NotImplementedException();
            public List<Author> GetCandidates(string title) => throw new NotImplementedException();
            public List<Author> GetReportCandidates(string reportTitle) => throw new NotImplementedException();
            public void DeleteAuthor(int authorId, bool deleteFiles, bool addImportListExclusion = false) => throw new NotImplementedException();
            public void DeleteAuthors(List<int> authorIds, bool deleteFiles, bool addImportListExclusion = false, BookMediaType? mediaType = null, bool applyToBothFormats = false, bool deleteOtherAuthorsFiles = false) => throw new NotImplementedException();
            public List<Author> GetAllAuthors(bool bypassCache = false) => new List<Author> { _author };
            public Dictionary<int, List<int>> GetAllAuthorTags() => throw new NotImplementedException();
            public List<Author> AllForTag(int tagId) => throw new NotImplementedException();
            public void SetTags(Author author, HashSet<int> tags) => throw new NotImplementedException();
            public Author UpdateAuthor(Author author, System.Action<System.Data.IDbConnection, System.Data.IDbTransaction> beforeSave) => throw new System.NotSupportedException();
            public Author UpdateAuthor(Author author) => throw new NotImplementedException();
            public Author UpdateAuthorProgressiveSettings(Author author, int? audiobookQualityProfileId, int? audiobookMetadataProfileId, int? audiobookMonitorExisting, bool? audiobookMonitorFuture, int? ebookQualityProfileId, int? ebookMetadataProfileId, int? ebookMonitorExisting, bool? ebookMonitorFuture, string rootFolderPath) => throw new NotImplementedException();
            public List<Author> UpdateAuthors(List<Author> author, bool useExistingRelativePath) => throw new NotImplementedException();
            public List<KeyValuePair<int, string>> AllAuthorPaths() => throw new NotImplementedException();
            public bool AuthorPathExists(string folder) => throw new NotImplementedException();
            public void UpdateMany(List<Author> authors) => throw new NotImplementedException();
            public bool AuthorPathIsValid(Author author) => throw new NotImplementedException();
            public void SetAddOptions(Author author) => throw new NotImplementedException();
            public void SetMediaTypeMonitoring(int authorId, string mediaType, bool monitored) => throw new NotImplementedException();
            public long GetAuthorSizeForMediaType(int authorId, string mediaType) => throw new NotImplementedException();
            public void UpdateLastSelectedMediaType(int authorId, string mediaType) => throw new NotImplementedException();
            public List<Book> GetAuthorBooksFromCache(int authorId) => throw new NotImplementedException();
            public Author AddWantedEdition(int authorId, int editionId) => throw new NotImplementedException();
            public void SetMonitored(int authorId, bool monitored) => throw new NotImplementedException();
            public List<int> GetAuthorIdsByMetadataProfileId(int metadataProfileId) => throw new NotImplementedException();
            public void ClearAuthorCache() => throw new NotImplementedException();
        }

        private static FileMatchingService CreateSut(List<EditionFtsMatch> candidates)
        {
            return new FileMatchingService(
                matchingLogger: null,
                v5MatchingService: null,
                containmentValidator: new ContainmentValidator(new TagNormalizer(), LogManager.GetCurrentClassLogger()),
                pendingAuthorImportService: null,
                commandQueue: null,
                authorFolderMatchingService: null,
                rootFolderService: null,
                configService: ConfigServiceTestProxy.Create(),
                authorService: new StubAuthorService(new Author { Id = 25, Name = "Test Author" }),
                eventAggregator: null,
                authorLibraryService: null,
                editionFtsRepository: new StubEditionFtsRepository(candidates),
                bookService: null,
                editionService: null,
                editionRepository: null,
                mediaInfoExtractor: null,
                logger: LogManager.GetCurrentClassLogger());
        }

        [Test]
        public void audiobook_narrator_and_duration_outweigh_an_exact_release_day()
        {
            var editions = new[] { 2022, 2016 }.Select(year => new EditionFtsMatch
            {
                EditionId = year, Monitored = year == 2022, BookId = 1, AuthorId = 25, AuthorName = "Test Author",
                EditionTitle = "Paper Lanterns", BookTitle = "Paper Lanterns", ReadingFormatId = 2,
                NarratorNames = "Alice Reader", DurationSeconds = 36000, ReleaseDate = new DateTime(year, 9, 8)
            }).ToList();
            var file = new DiscoveredFileWithMetadata
            {
                Path = "/audio/book.m4b", DurationSeconds = 36000,
                AllTags = new() { ["title"] = new() { "Paper Lanterns" }, ["voice"] = new() { "Alice Reader" } }
            };

            int? Winner() => CreateSut(editions).HolyGrailMatchFile(file, BookMediaType.Audiobook, 25)?.EditionId;
            Assert.That(Winner(), Is.EqualTo(2022), "Without a date the monitored recording wins");
            file.AllTags["custom"] = new() { "2016-09-08" };
            Assert.That(Winner(), Is.EqualTo(2016), "The date breaks a tie between recordings");

            var dated = editions[1];
            dated.DurationSeconds = null;
            Assert.That(Winner(), Is.EqualTo(2022), "Both narrators match, but only one recording has a matching duration");
            dated.DurationSeconds = 36000;
            dated.NarratorNames = null;
            Assert.That(Winner(), Is.EqualTo(2022), "Both durations match, but only one recording credits the narrator");
        }

        [TestCase("2020", "2019-06-07", 2)]
        [TestCase("2010", "2019-06-07", 1)] // Both match the year only. Monitoring breaks the tie.
        [TestCase("2019-01-01", "2010-06-07", 2)]
        [TestCase("2019-01-01", "2010-01-01", 1)]
        [TestCase("2019-01-01", "2019-11-25", 2)]
        [TestCase("2019-01", "2010-07-05", 1)]
        [TestCase("2019", "2026-05-21", 2)]
        [TestCase("2019", "2010-05-04", 1)]
        [TestCase("2019-02-29", "2010-05-04", 1)]
        [TestCase("2019-06-07", "2010-05-04", 1)]
        [TestCase("2019-06-07", "2022-02-14T01:02:03.456Z", 2)]
        [TestCase("2019-06-07", "2010-02-14T01:02:03.456Z", 1)]
        [TestCase("2019-02-29", "no date", 1)]
        [TestCase("2019-04", "2010", 1)]
        [TestCase("2019/01/01", "2010", 2)]
        [TestCase("2019-01-01T00:00:00+11:00", "2010", 2)]
        [TestCase("urn:uuid:abc-2019-xyz", "not a date", 1)]
        [TestCase("42b03c97-2010-427c-a944-8d7c8483e2f7", "2019-06-07", 2)]
        [TestCase("first printed in 2019", "1234567890", 1)]
        public void each_edition_uses_its_best_date_regardless_of_tag_order(string a, string b, int expected)
        {
            var candidates = new[] { 2010, 2019 }.Select((year, index) => new EditionFtsMatch
            {
                EditionId = index + 1, BookId = 1, EditionTitle = "Some Book", BookTitle = "Some Book",
                AuthorId = 25, AuthorName = "Test Author", ReleaseDate = new DateTime(year, 1, 1), Monitored = index == 0
            }).ToList();
            foreach (var reverse in new[] { false, true })
            {
                var file = new DiscoveredFileWithMetadata
                {
                    Path = "/ebooks/Test Author/Some Book.epub",
                    AllTags = new Dictionary<string, List<string>>
                    {
                        ["title"] = new() { "Some Book" }, ["YEAR"] = new() { reverse ? b : a },
                        ["custom"] = new() { reverse ? a : b }, ["comment"] = new() { "2019-01-01" }
                    }
                };
                var match = CreateSut(candidates).HolyGrailMatchFile(file, BookMediaType.Ebook, 25);
                Assert.That(match?.EditionId, Is.EqualTo(expected), $"reverse = {reverse}");
            }
        }

        [TestCase("calibre:timestamp")]
        [TestCase("XMP:calibre:timestamp")]
        [TestCase("dcterms:modified")]
        [TestCase("date_modification")]
        public void library_and_edit_dates_cannot_choose_an_edition(string field)
        {
            var editions = new[] { 2010, 2019 }.Select(year => new EditionFtsMatch
            {
                EditionId = year, BookId = 1, AuthorId = 25, AuthorName = "Test Author",
                EditionTitle = "Paper Lanterns", BookTitle = "Paper Lanterns", ReadingFormatId = 3,
                ReleaseDate = new DateTime(year, 9, 8), Monitored = year == 2010
            }).ToList();
            const string date = "2019-09-08T01:23:45Z";
            var file = new DiscoveredFileWithMetadata
            {
                Path = "/ebooks/book.epub",
                AllTags = new() { ["title"] = new() { "Paper Lanterns" }, [field] = new() { date } }
            };

            var match = CreateSut(editions).HolyGrailMatchFile(file, BookMediaType.Ebook, 25);
            Assert.That(match?.EditionId, Is.EqualTo(2010));
            Assert.That(match.Provenance.SupportingSignals.Select(s => s.Type),
                Has.None.EqualTo("publication_date").And.None.EqualTo("publication_year"));

            file.AllTags["custom:timestamp"] = new() { date };
            match = CreateSut(editions).HolyGrailMatchFile(file, BookMediaType.Ebook, 25);
            Assert.That(match?.EditionId, Is.EqualTo(2019));
            Assert.That(match.Provenance.SupportingSignals.Single(s => s.Type == "publication_date").Field,
                Is.EqualTo("custom:timestamp"));
        }

        [TestCase("2022-09-08T21:22:26Z")]
        [TestCase("2022-09-09")]
        public void avonlea_keeps_date_evidence_when_two_years_have_catalog_editions(string published)
        {
            var candidates = new[] { 2016, 2022, 2026 }.Select(year => new EditionFtsMatch
            {
                EditionId = year, BookId = 1, AuthorId = 25, AuthorName = "L. M. Montgomery",
                BookTitle = "Anne of Avonlea", EditionTitle = "Anne of Avonlea",
                Publisher = year == 2016 ? "Lucy Maud Montgomery" : year == 2022 ? "Standard Ebooks" : "DigiCat",
                ReleaseDate = new DateTime(year, 9, 8), Monitored = year == 2016
            }).ToList();
            var file = new DiscoveredFileWithMetadata
            {
                Path = "/ebooks/Avonlea.epub",
                AllTags = new()
                {
                    ["title"] = new() { "Anne of Avonlea" }, ["author"] = new() { "L. M. Montgomery" },
                    ["credit"] = new() { "Lucy Maud Montgomery" }, ["publisher"] = new() { "Standard Ebooks" },
                    ["date"] = new() { published }, ["other"] = new() { "2026-05-21T18:29:06Z" }
                }
            };
            var match = CreateSut(candidates).HolyGrailMatchFile(file, BookMediaType.Ebook, 25);
            Assert.That(match?.EditionId, Is.EqualTo(2022));
        }

        [Test]
        public void a_numeric_edition_title_is_not_its_own_year_evidence()
        {
            var candidates = new[] { 2010, 1984 }.Select((year, index) => new EditionFtsMatch
            {
                EditionId = index + 1, BookId = 1, EditionTitle = "1984", BookTitle = "1984",
                AuthorId = 25, AuthorName = "Test Author", ReleaseDate = new DateTime(year, 1, 1), Monitored = index == 0
            }).ToList();
            var file = new DiscoveredFileWithMetadata
            {
                Path = "/ebooks/Test Author/1984.epub",
                AllTags = new Dictionary<string, List<string>> { ["title"] = new() { "1984" }, ["artist"] = new() { "Test Author" } }
            };

            var sut = CreateSut(candidates);
            Assert.That(sut.HolyGrailMatchFile(file, BookMediaType.Ebook, 25)?.EditionId, Is.EqualTo(1));
            file.AllTags["custom"] = new() { "1984-03-01" };
            var match = sut.HolyGrailMatchFile(file, BookMediaType.Ebook, 25);
            Assert.That(match?.EditionId, Is.EqualTo(2));
            var source = match.Provenance.EvidenceValues.Single(v => v.Ranges.Any(r => r.Type == "publication_year"));
            Assert.That(source.Value, Is.EqualTo("1984-03-01"));
            Assert.That(source.Fields, Is.EquivalentTo(new[] { "custom" }));
        }

        [Test]
        public void should_prefer_publisher_match_when_available()
        {
            var candidates = new List<EditionFtsMatch>
            {
                new EditionFtsMatch { EditionId = 1, BookId = 1, EditionTitle = "Some Book", BookTitle = "Some Book", AuthorId = 25, AuthorName = "Test Author", Publisher = "Penguin", ReleaseDate = new DateTime(2015, 1, 1), Monitored = true },
                new EditionFtsMatch { EditionId = 2, BookId = 1, EditionTitle = "Some Book", BookTitle = "Some Book", AuthorId = 25, AuthorName = "Test Author", Publisher = "Pottermore Publishing", ReleaseDate = new DateTime(2012, 1, 1) }
            };

            var sut = CreateSut(candidates);

            var file = new DiscoveredFileWithMetadata
            {
                Path = "/ebooks/Test Author/Some Book/Some Book.epub",
                AllTags = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase)
                {
                    { "TITLE", new List<string> { "Some Book" } },
                    { "PUBLISHER", new List<string> { "Pottermore Publishing" } }
                }
            };

            var match = sut.HolyGrailMatchFile(file, BookMediaType.Ebook, restrictToAuthorId: 25);

            Assert.That(match, Is.Not.Null);
            Assert.That(match.EditionId, Is.EqualTo(2));
        }

        [Test]
        public void unmatched_years_are_equal_when_publisher_is_unknown()
        {
            var candidates = new List<EditionFtsMatch>
            {
                new EditionFtsMatch { EditionId = 1, BookId = 1, EditionTitle = "Some Book", BookTitle = "Some Book", AuthorId = 25, AuthorName = "Test Author", Publisher = null, ReleaseDate = new DateTime(2010, 1, 1), Monitored = true },
                new EditionFtsMatch { EditionId = 2, BookId = 1, EditionTitle = "Some Book", BookTitle = "Some Book", AuthorId = 25, AuthorName = "Test Author", Publisher = null, ReleaseDate = new DateTime(2019, 1, 1) }
            };

            var sut = CreateSut(candidates);

            var file = new DiscoveredFileWithMetadata
            {
                Path = "/ebooks/Test Author/Some Book/Some Book.epub",
                AllTags = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase)
                {
                    { "TITLE", new List<string> { "Some Book" } },
                    { "YEAR", new List<string> { "2020" } }
                }
            };

            var match = sut.HolyGrailMatchFile(file, BookMediaType.Ebook, restrictToAuthorId: 25);

            Assert.That(match, Is.Not.Null);
            Assert.That(match.EditionId, Is.EqualTo(1));
        }

        [TestCase("2020", 1)]
        [TestCase("2021", 2)]
        [TestCase("1809", 2)]
        public void only_exact_year_wins_over_publisher_match(string year, int expected)
        {
            var candidates = new List<EditionFtsMatch>
            {
                new EditionFtsMatch { EditionId = 1, BookId = 1, EditionTitle = "Some Book", BookTitle = "Some Book", AuthorId = 25, AuthorName = "Test Author", Publisher = "Unknown Press", ReleaseDate = new DateTime(2020, 1, 1), ReadingFormatId = 3, MatchScore = 8.0 },
                new EditionFtsMatch { EditionId = 2, BookId = 1, EditionTitle = "Some Book", BookTitle = "Some Book", AuthorId = 25, AuthorName = "Test Author", Publisher = "Pottermore Publishing", ReleaseDate = new DateTime(2012, 1, 1), ReadingFormatId = 3, MatchScore = 9.0, Monitored = true }
            };

            var sut = CreateSut(candidates);

            var file = new DiscoveredFileWithMetadata
            {
                Path = "/ebooks/Test Author/Some Book/Some Book.epub",
                AllTags = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase)
                {
                    { "TITLE", new List<string> { "Some Book" } },
                    { "PUBLISHER", new List<string> { "Pottermore Publishing" } },
                    { "YEAR", new List<string> { year } }
                }
            };

            var match = sut.HolyGrailMatchFile(file, BookMediaType.Ebook, restrictToAuthorId: 25);

            Assert.That(match, Is.Not.Null);
            Assert.That(match.EditionId, Is.EqualTo(expected));
        }
    }
}
