using Chaptarr.Core.Test.Common;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Chaptarr.Core.Test;
using NLog;
using NUnit.Framework;
using NzbDrone.Core.Authors;
using NzbDrone.Core.Books;
using NzbDrone.Core.Configuration;
using NzbDrone.Core.MediaFiles;
using NzbDrone.Core.MediaFiles.BookImport;
using NzbDrone.Core.MediaFiles.BookImport.Services;
using NzbDrone.Core.Messaging.Events;
using NzbDrone.Core.MetadataSource.BookInfo;
using NzbDrone.Core.RootFolders;

namespace Chaptarr.Core.Test.MediaFiles.BookImport
{
    [TestFixture]
    public class StrictPathFallbackSafetyFixture
    {
        private sealed class NullMatchingUploadLogger : IMatchingUploadLogger
        {
            public void LogMatchAttempt(string filePath, Dictionary<string, List<string>> extractedTags, MatchResult result, int? commandId = null, string correlationId = null)
            {
            }

            public void LogV5Request(string query, Dictionary<string, List<string>> tags, string mediaType, string response, string filePath = null, int? commandId = null, string correlationId = null)
            {
            }

            public void LogFinalDecision(string filePath, MatchResult matchResult, Dictionary<string, List<string>> extractedTags = null, int? commandId = null, string correlationId = null) { }

            public void LogFinalDecision(string filePath, string decision, string reason, Dictionary<string, List<string>> extractedTags = null, string authorMatched = null, string bookMatched = null, string editionMatched = null, List<CandidateRejection> rejections = null, int? commandId = null, string correlationId = null)
            {
            }

            public List<MatchingLogEntry> GetRecentLogs(int maxEntries = 1000)
            {
                return new List<MatchingLogEntry>();
            }

            public void ClearLogs()
            {
            }
        }

        private sealed class RecordingV5MatchingService : IV5MatchingService
        {
            public List<Dictionary<string, List<string>>> Requests { get; } = new();
            public List<string> FilePaths { get; } = new();

            public void ProcessSeriesLinks(List<Book> books) { }

            public List<V5MatchedAuthor> SearchV5Matching(string query, IDictionary<string, List<string>> tags, string mediaType, string filePath)
            {
                FilePaths.Add(filePath);
                Requests.Add((tags ?? new Dictionary<string, List<string>>())
                    .ToDictionary(pair => pair.Key, pair => pair.Value?.ToList() ?? new List<string>(), StringComparer.OrdinalIgnoreCase));
                return new List<V5MatchedAuthor>
                {
                    new V5MatchedAuthor { id = "hc:brian-herbert", name = "Brian Herbert" }
                };
            }
        }

        private sealed class StubAuthorService : IAuthorService
        {
            private readonly List<Author> _authors;

            public StubAuthorService(params Author[] authors)
            {
                _authors = authors.ToList();
            }

            public Author GetAuthor(int authorId) => _authors.FirstOrDefault(author => author.Id == authorId);

            public List<Author> GetExistingAuthors(IEnumerable<int> authorIds) => throw new NotImplementedException();

            public List<Author> GetAuthors(IEnumerable<int> authorIds) => throw new NotImplementedException();
            public Author AddAuthor(Author newAuthor, bool doRefresh) => throw new NotImplementedException();
            public List<Author> AddAuthors(List<Author> newAuthors, bool doRefresh) => throw new NotImplementedException();
            public Author FindByProviderId(string provider, string providerId) => throw new NotImplementedException();
            public Author FindByName(string title) => throw new NotImplementedException();
            public List<Author> GetCandidates(string title) => _authors.Where(author => string.Equals(author.Name, title, StringComparison.OrdinalIgnoreCase)).ToList();
            public List<Author> GetReportCandidates(string reportTitle) => throw new NotImplementedException();
            public void DeleteAuthor(int authorId, bool deleteFiles, bool addImportListExclusion = false) => throw new NotImplementedException();
            public void DeleteAuthors(List<int> authorIds, bool deleteFiles, bool addImportListExclusion = false, BookMediaType? mediaType = null, bool applyToBothFormats = false, bool deleteOtherAuthorsFiles = false) => throw new NotImplementedException();
            public List<Author> GetAllAuthors(bool bypassCache = false) => _authors;
            public Dictionary<int, List<int>> GetAllAuthorTags() => throw new NotImplementedException();
            public List<Author> AllForTag(int tagId) => throw new NotImplementedException();
            public Author UpdateAuthor(Author author, System.Action<System.Data.IDbConnection, System.Data.IDbTransaction> beforeSave) => throw new System.NotSupportedException();
            public Author UpdateAuthor(Author author) => throw new NotImplementedException();
            public Author UpdateAuthorProgressiveSettings(Author author, int? audiobookQualityProfileId, int? audiobookMetadataProfileId, int? audiobookMonitorExisting, bool? audiobookMonitorFuture, int? ebookQualityProfileId, int? ebookMetadataProfileId, int? ebookMonitorExisting, bool? ebookMonitorFuture, string rootFolderPath) => throw new NotImplementedException();
            public List<Author> UpdateAuthors(List<Author> authors, bool useExistingRelativeFolder) => throw new NotImplementedException();
            public List<KeyValuePair<int, string>> AllAuthorPaths() => throw new NotImplementedException();
            public bool AuthorPathExists(string folder) => throw new NotImplementedException();
            public void SetAddOptions(Author author) => throw new NotImplementedException();
            public void SetMediaTypeMonitoring(int authorId, string mediaType, bool monitored) => throw new NotImplementedException();
            public long GetAuthorSizeForMediaType(int authorId, string mediaType) => throw new NotImplementedException();
            public void UpdateLastSelectedMediaType(int authorId, string mediaType) => throw new NotImplementedException();
            public List<Book> GetAuthorBooksFromCache(int authorId) => throw new NotImplementedException();
            public List<int> GetAuthorIdsByMetadataProfileId(int metadataProfileId) => new List<int>();
            public void ClearAuthorCache() => throw new NotImplementedException();
        }

        private sealed class PathSensitiveEditionFtsRepository : StagedEditionFtsStub
        {
            public readonly List<(int? AuthorId, List<string> Tokens)> Calls = new List<(int? AuthorId, List<string> Tokens)>();

            public override bool FtsTableExists() => true;
            public override void RebuildIndex()
            {
            }

            protected override List<EditionFtsMatch> SelectEditions(int? authorId, IEnumerable<string> tokens, BookMediaType mediaType, int limit)
            {
                return Evaluate(authorId, tokens);
            }

            private List<EditionFtsMatch> Evaluate(int? authorId, IEnumerable<string> tokens)
            {
                var tokenList = (tokens ?? Array.Empty<string>())
                    .Where(t => !string.IsNullOrWhiteSpace(t))
                    .Select(t => t.ToLowerInvariant())
                    .ToList();

                Calls.Add((authorId, tokenList));

                // Simulate the exact bad case we care about: path-derived tokens can recover the wrong author/book.
                // Embedded-title-only queries should stay unmatched.
                if (tokenList.Contains("brian") && tokenList.Contains("herbert") && tokenList.Contains("whipping"))
                {
                    return new List<EditionFtsMatch>
                    {
                        new EditionFtsMatch
                        {
                            EditionId = 675,
                            BookId = 224,
                            EditionTitle = "Whipping Star",
                            BookTitle = "Whipping Star",
                            AuthorId = 6,
                            AuthorName = "Frank Herbert"
                        }
                    };
                }

                return new List<EditionFtsMatch>();
            }
        }

        private sealed class CompetingAuthorEditionFtsRepository : StagedEditionFtsStub
        {
            public readonly List<List<string>> Calls = new();
            public readonly List<int[]> ScopedOwners = new();
            public override List<BookFtsMatch> RecallBooksForAuthors(IReadOnlyCollection<int> ids, IEnumerable<string> tokens,
                BookMediaType mediaType, Action<EditionFtsTraceEvent> trace = null, int limit = 20)
            {
                ScopedOwners.Add(ids.OrderBy(id => id).ToArray());
                return base.RecallBooksForAuthors(ids, tokens, mediaType, trace, limit);
            }

            public override bool FtsTableExists() => true;
            public override void RebuildIndex() { }
            protected override List<EditionFtsMatch> SelectEditions(int? authorId, IEnumerable<string> tokens, BookMediaType mediaType, int limit) => Evaluate(tokens);

            private List<EditionFtsMatch> Evaluate(IEnumerable<string> tokens)
            {
                var tokenList = (tokens ?? Array.Empty<string>())
                    .Where(token => !string.IsNullOrWhiteSpace(token))
                    .Select(token => token.ToLowerInvariant())
                    .ToList();
                Calls.Add(tokenList);

                var candidates = new List<EditionFtsMatch>
                {
                    new EditionFtsMatch
                    {
                        EditionId = 675,
                        BookId = 224,
                        EditionTitle = "Whipping Star",
                        BookTitle = "Whipping Star",
                        AuthorId = 6,
                        AuthorName = "Frank Herbert",
                        NarratorNames = "Brian Herbert",
                        MatchScore = 12
                    },
                    new EditionFtsMatch
                    {
                        EditionId = 676,
                        BookId = 225,
                        EditionTitle = "Dreamer of Dune",
                        BookTitle = "Dreamer of Dune",
                        AuthorId = 31,
                        AuthorName = "Brian Herbert",
                        MatchScore = 8
                    }
                };
                return candidates.Where(candidate => candidate.AuthorId == 6
                    ? tokenList.Contains("whipping") && tokenList.Contains("star")
                    : tokenList.Contains("brian")).ToList();
            }
        }

        private sealed class NarratorConflictEditionFtsRepository : StagedEditionFtsStub
        {
            public int CallCount { get; private set; }
            public override bool FtsTableExists() => true;
            public override void RebuildIndex() { }
            protected override List<EditionFtsMatch> SelectEditions(int? authorId, IEnumerable<string> tokens, BookMediaType mediaType, int limit) => Evaluate(tokens);

            private List<EditionFtsMatch> Evaluate(IEnumerable<string> tokens)
            {
                CallCount++;
                if (!(tokens ?? Array.Empty<string>()).Any(token => string.Equals(token, "hobbit", StringComparison.OrdinalIgnoreCase)))
                {
                    return new List<EditionFtsMatch>();
                }

                return new List<EditionFtsMatch>
                {
                    new EditionFtsMatch
                    {
                        EditionId = 1001,
                        BookId = 500,
                        EditionTitle = "The Hobbit",
                        BookTitle = "The Hobbit",
                        AuthorId = 50,
                        AuthorName = "J.R.R. Tolkien",
                        NarratorNames = "Andy Serkis",
                        ReadingFormatId = 2,
                        DurationSeconds = 37500,
                        MatchScore = 12
                    },
                    new EditionFtsMatch
                    {
                        EditionId = 1002,
                        BookId = 500,
                        EditionTitle = "There and Back Again",
                        BookTitle = "The Hobbit",
                        AuthorId = 50,
                        AuthorName = "J.R.R. Tolkien",
                        NarratorNames = "Rob Inglis",
                        ReadingFormatId = 2,
                        DurationSeconds = 39966,
                        MatchScore = 11
                    }
                };
            }
        }

        [Test]
        public async Task author_confirmed_rematch_should_not_recover_via_path_tags()
        {
            var logger = LogManager.GetCurrentClassLogger();
            var containment = new ContainmentValidator(new TagNormalizer(), logger);
            var fts = new PathSensitiveEditionFtsRepository();
            var author = new Author
            {
                Id = 31,
                Name = "Brian Herbert",
                Path = "/audiobooks/Brian Herbert"
            };

            var svc = new FileMatchingService(
                matchingLogger: new NullMatchingUploadLogger(),
                v5MatchingService: null,
                containmentValidator: containment,
                pendingAuthorImportService: null,
                commandQueue: null,
                authorFolderMatchingService: null,
                rootFolderService: null,
                configService: ConfigServiceTestProxy.Create(strictness: BookMatchingStrictness.Balanced, usePathAsTagsFallback: true),
                authorService: new StubAuthorService(author),
                eventAggregator: null,
                authorLibraryService: null,
                editionFtsRepository: fts,
                bookService: null,
                editionService: null,
                editionRepository: null,
                mediaInfoExtractor: null,
                logger: logger);

            var file = new DiscoveredFileWithMetadata
            {
                Path = "/audiobooks/Brian Herbert/Whipping Star/Whipping Star.m4b",
                AllTags = new Dictionary<string, List<string>>
                {
                    { "TITLE", new List<string> { "Whipping Star" } }
                }
            };
            var context = new MatchingContext
            {
                AllowV5Identification = false,
                AllowAuthorImport = false,
                DeferUnmatchedToAuthorReady = false,
                AllowUnscopedFallback = true,
                DisablePathFallback = true,
                PerFileMatching = true
            };

            var result = await svc.MatchFilesToLibraryAsync(new[] { file }, restrictToAuthorId: author.Id, context);

            Assert.That(result.MatchedFiles, Is.Empty);
            Assert.That(result.UnmatchedFiles, Has.Length.EqualTo(1));
            Assert.That(fts.Calls, Is.Empty);
            Assert.That(fts.AuthorScopedCalls, Is.Not.Empty);
            Assert.That(fts.AuthorScopedCalls.All(call => call.AuthorIds.Count == 0 && call.Terms.Contains("whipping")), Is.True);
        }

        [Test]
        public async Task unscoped_strict_context_should_not_recover_via_path_tags()
        {
            var logger = LogManager.GetCurrentClassLogger();
            var containment = new ContainmentValidator(new TagNormalizer(), logger);
            var fts = new PathSensitiveEditionFtsRepository();

            var svc = new FileMatchingService(
                matchingLogger: new NullMatchingUploadLogger(),
                v5MatchingService: null,
                containmentValidator: containment,
                pendingAuthorImportService: null,
                commandQueue: null,
                authorFolderMatchingService: null,
                rootFolderService: null,
                configService: ConfigServiceTestProxy.Create(strictness: BookMatchingStrictness.Balanced, usePathAsTagsFallback: true),
                authorService: new StubAuthorService(new Author { Id = 31, Name = "Brian Herbert", Path = "/audiobooks/Brian Herbert" }),
                eventAggregator: null,
                authorLibraryService: null,
                editionFtsRepository: fts,
                bookService: null,
                editionService: null,
                editionRepository: null,
                mediaInfoExtractor: null,
                logger: logger);

            var file = new DiscoveredFileWithMetadata
            {
                Path = "/audiobooks/Brian Herbert/Whipping Star/Whipping Star.m4b",
                AllTags = new Dictionary<string, List<string>>
                {
                    { "TITLE", new List<string> { "Whipping Star" } }
                }
            };
            var secondFile = new DiscoveredFileWithMetadata
            {
                Path = "/audiobooks/Brian Herbert/Whipping Star/Whipping Star Part 2.m4b",
                AllTags = file.AllTags
            };

            var context = new MatchingContext
            {
                AllowV5Identification = false,
                AllowAuthorImport = false,
                DeferUnmatchedToAuthorReady = false,
                AllowUnscopedFallback = false,
                DisablePathFallback = true,
                PerFileMatching = true
            };

            var result = await svc.MatchFilesToLibraryAsync(new[] { file, secondFile }, restrictToAuthorId: null, context);

            Assert.That(result.MatchedFiles, Is.Empty);
            Assert.That(result.UnmatchedFiles, Has.Length.EqualTo(2));
            Assert.That(fts.Calls, Is.Empty);
            Assert.That(fts.AuthorScopedCalls, Is.Not.Empty);
            Assert.That(fts.AuthorScopedCalls.All(call => call.AuthorIds.Count == 0 && call.Terms.Contains("whipping")), Is.True);
        }

        [Test]
        public async Task tagless_group_should_not_inject_path_tags_when_context_disables_fallback()
        {
            var logger = LogManager.GetCurrentClassLogger();
            var containment = new ContainmentValidator(new TagNormalizer(), logger);
            var fts = new PathSensitiveEditionFtsRepository();
            var author = new Author { Id = 31, Name = "Brian Herbert", Path = "/audiobooks/Brian Herbert" };
            var svc = new FileMatchingService(
                matchingLogger: new NullMatchingUploadLogger(),
                v5MatchingService: null,
                containmentValidator: containment,
                pendingAuthorImportService: null,
                commandQueue: null,
                authorFolderMatchingService: null,
                rootFolderService: null,
                configService: ConfigServiceTestProxy.Create(strictness: BookMatchingStrictness.Balanced, usePathAsTagsFallback: true),
                authorService: new StubAuthorService(author),
                eventAggregator: null,
                authorLibraryService: null,
                editionFtsRepository: fts,
                bookService: null,
                editionService: null,
                editionRepository: null,
                mediaInfoExtractor: null,
                logger: logger);

            var file = new DiscoveredFileWithMetadata
            {
                Path = "/audiobooks/Brian Herbert/Whipping Star/Whipping Star.m4b",
                AllTags = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase)
            };

            var result = await svc.MatchFilesToLibraryAsync(new[] { file }, author.Id, new MatchingContext
            {
                AllowV5Identification = false,
                AllowAuthorImport = false,
                DeferUnmatchedToAuthorReady = false,
                AllowUnscopedFallback = false,
                DisablePathFallback = true,
                PerFileMatching = true
            });

            Assert.That(result.MatchedFiles, Is.Empty);
            Assert.That(result.UnmatchedFiles, Has.Length.EqualTo(1));
            Assert.That(fts.Calls, Is.Empty);
        }

        [TestCase(false, true)]
        [TestCase(true, true)]
        [TestCase(false, false)]
        [TestCase(true, false)]
        public async Task path_fallback_setting_controls_recovery_after_embedded_author_scope_miss(bool inferOwner, bool allowPathFallback)
        {
            var logger = LogManager.GetCurrentClassLogger();
            var containment = new ContainmentValidator(new TagNormalizer(), logger);
            var fts = new CompetingAuthorEditionFtsRepository();
            var roots = inferOwner ? InterfaceProxy.Proxy<IRootFolderService>((method, _) => "/audiobooks") : null;

            var svc = new FileMatchingService(
                matchingLogger: new NullMatchingUploadLogger(),
                v5MatchingService: null,
                containmentValidator: containment,
                pendingAuthorImportService: null,
                commandQueue: null,
                authorFolderMatchingService: inferOwner ? new AuthorFolderMatchingService(null, logger) : null,
                rootFolderService: roots,
                configService: ConfigServiceTestProxy.Create(strictness: BookMatchingStrictness.Balanced, usePathAsTagsFallback: allowPathFallback),
                authorService: new StubAuthorService(new Author { Id = 6, Name = "Frank Herbert", Path = "/audiobooks/Frank Herbert" }, new Author { Id = 31, Name = "Brian Herbert" }),
                eventAggregator: null,
                authorLibraryService: null,
                editionFtsRepository: fts,
                bookService: null,
                editionService: null,
                editionRepository: null,
                mediaInfoExtractor: null,
                logger: logger);

            var file = new DiscoveredFileWithMetadata
            {
                Path = "/audiobooks/Frank Herbert/Whipping Star/Whipping Star.m4b",
                AllTags = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase)
                {
                    { "TITLE", new List<string> { "Whipping Star" } },
                    { "ARTIST", new List<string> { "Brian Herbert" } }
                }
            };

            var result = await svc.MatchFilesToLibraryAsync(new[] { file }, null, new MatchingContext
            {
                AllowV5Identification = false,
                AllowAuthorImport = false,
                DeferUnmatchedToAuthorReady = false,
                AllowUnscopedFallback = false,
                PerFileMatching = true
            });

            Assert.That(fts.ScopedOwners, Has.Count.EqualTo(1));
            Assert.That(fts.ScopedOwners.Single(), Is.EqualTo(new[] { 31 }),
                "Only the embedded author scope should be queried before the normal fallback.");
            Assert.That(fts.Calls, Has.Count.EqualTo(allowPathFallback ? 2 : 1));
            if (allowPathFallback)
            {
                Assert.That(result.MatchedFiles.Single().EditionId, Is.EqualTo(675));
                Assert.That(result.UnmatchedFiles, Is.Empty);
            }
            else
            {
                Assert.That(result.MatchedFiles, Is.Empty);
                Assert.That(result.UnmatchedFiles, Has.Length.EqualTo(1));
            }
        }

        [Test]
        public async Task sibling_narrator_evidence_should_block_narrator_blind_path_retry()
        {
            var logger = LogManager.GetCurrentClassLogger();
            var containment = new ContainmentValidator(new TagNormalizer(), logger);
            var fts = new NarratorConflictEditionFtsRepository();
            var svc = new FileMatchingService(
                matchingLogger: new NullMatchingUploadLogger(),
                v5MatchingService: null,
                containmentValidator: containment,
                pendingAuthorImportService: null,
                commandQueue: null,
                authorFolderMatchingService: null,
                rootFolderService: null,
                configService: ConfigServiceTestProxy.Create(strictness: BookMatchingStrictness.Balanced, usePathAsTagsFallback: true),
                authorService: new StubAuthorService(new Author { Id = 50, Name = "J.R.R. Tolkien", Path = "/audiobooks/J.R.R. Tolkien" }),
                eventAggregator: null,
                authorLibraryService: null,
                editionFtsRepository: fts,
                bookService: null,
                editionService: null,
                editionRepository: null,
                mediaInfoExtractor: null,
                logger: logger);

            var file = HobbitFile("/audiobooks/J.R.R. Tolkien/The Hobbit/The Hobbit.m4b");

            var result = await svc.MatchFilesToLibraryAsync(new[] { file }, null, new MatchingContext
            {
                AllowV5Identification = false,
                AllowAuthorImport = false,
                DeferUnmatchedToAuthorReady = false,
                AllowUnscopedFallback = false,
                PerFileMatching = true
            });

            Assert.That(result.MatchedFiles, Is.Empty);
            Assert.That(result.UnmatchedFiles, Has.Length.EqualTo(1));
            Assert.That(fts.CallCount, Is.EqualTo(1), "A sibling narrator conflict must prevent the narrator-blind path retry.");
        }

        [Test]
        public void local_narrator_contradiction_should_also_block_the_v5_path_retry()
        {
            var postgres = !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("CHAPTARR_TEST_POSTGRES_CONNECTION_STRING")) ||
                string.Equals(Environment.GetEnvironmentVariable("CHAPTARR_REQUIRE_POSTGRES"), "true", StringComparison.OrdinalIgnoreCase);
            foreach (var usePostgres in postgres ? new[] { false, true } : new[] { false })
            {
                DualDatabaseFixture.Run(usePostgres, database =>
                {
                    var logger = LogManager.GetCurrentClassLogger();
                    var events = InterfaceProxy.Proxy<IEventAggregator>((_, _) => null);
                    var author = new AuthorRepository(database, events, logger).Insert(new Author
                    {
                        Name = "J. R. R. Tolkien", CleanName = "J R R Tolkien", SortName = "Tolkien, J. R. R.",
                        TitleSlug = "j-r-r-tolkien", Path = "/audiobooks/J. R. R. Tolkien", Added = DateTime.UtcNow
                    });
                    var book = new BookRepository(database, events).Insert(new Book
                    {
                        AuthorId = author.Id, Title = "The Hobbit", CleanTitle = "the hobbit", TitleSlug = "the-hobbit",
                        BaseBookId = "hc:123", AnyEditionOk = true, Added = DateTime.UtcNow, MediaType = BookMediaType.Audiobook
                    });
                    var editions = new EditionRepository(database, events);
                    var serkis = editions.Insert(new Edition
                    {
                        BookId = book.Id, Title = "The Hobbit", MatchingTitle = "the hobbit", ForeignEditionId = "hc:1231",
                        NarratorNames = new() { "Andy Serkis" }, DurationSeconds = 37500, ReadingFormatId = 2, Language = "eng", Monitored = true
                    });
                    book.Editions = new List<Edition> { serkis };
                    var fts = new EditionFtsRepository(database, logger);
                    var v5 = new RecordingV5MatchingService();
                    var books = InterfaceProxy.Proxy<IBookService>((method, _) => method.Name == nameof(IBookService.GetBook) ?
                        book : new List<Book> { book });
                    var svc = new FileMatchingService(new NullMatchingUploadLogger(), v5, new ContainmentValidator(new TagNormalizer(), logger),
                        null, null, null, null, ConfigServiceTestProxy.Create(usePathAsTagsFallback: true), new StubAuthorService(author),
                        null, null, fts, books, null, null, null, logger);
                    var file = HobbitFile(author.Path + "/The Hobbit.m4b");
                    var trace = new List<MatchingTraceEvent>();
                    var context = new MatchingContext
                    {
                        AllowUnscopedFallback = true,
                        PerFileMatching = true,
                        TraceSink = InterfaceProxy.Proxy<IMatchingTraceSink>((_, args) =>
                        {
                            trace.Add((MatchingTraceEvent)args[0]);
                            return null;
                        })
                    };

                    fts.RebuildIndex();
                    var control = svc.MatchFilesToLibraryAsync(new[] { file }, author.Id, context).GetAwaiter().GetResult();
                    Assert.That(trace.Any(item => item.EditionId == serkis.Id), Is.True, "The single-edition control must evaluate the Serkis row.");
                    Assert.That(control.HasContradictoryEmbeddedEvidence, Is.False, "A catalog with only Serkis cannot prove Inglis is another narrator for this work.");

                    book.Editions.Add(editions.Insert(new Edition
                    {
                        BookId = book.Id, Title = "There and Back Again", MatchingTitle = "there and back again", ForeignEditionId = "hc:1232",
                        NarratorNames = new() { "Rob Inglis" }, DurationSeconds = 39966, ReadingFormatId = 2, Language = "eng"
                    }));
                    fts.RebuildIndex();
                    trace.Clear();
                    context.AllowV5Identification = true;
                    var result = svc.MatchFilesToLibraryAsync(new[] { file }, author.Id, context).GetAwaiter().GetResult();
                    var conflicts = trace.Count(item => item.EditionId == serkis.Id && item.Reason == "NARRATOR_CONFLICT");

                    Assert.Multiple(() =>
                    {
                        Assert.That(result.MatchedFiles, Is.Empty);
                        Assert.That(result.UnmatchedFiles, Has.Length.EqualTo(1));
                        Assert.That(result.HasContradictoryEmbeddedEvidence, Is.True);
                        Assert.That(conflicts, Is.GreaterThan(0));
                        Assert.That(trace.Any(item => item.EventType == "fts_author_scope"), Is.True, "The miss must reach the unscoped embedded retry.");
                        Assert.That(v5.Requests, Is.EqualTo(new[] { file.AllTags }), "V5 should get exactly the original tags in one request.");
                        Assert.That(v5.FilePaths, Is.EqualTo(new string[] { null }), "A suppressed path fallback also suppresses the basename hint sent to V5.");
                    });

                    v5.Requests.Clear();
                    v5.FilePaths.Clear();
                    var first = HobbitFile(author.Path + "/Session/01.mp3");
                    var second = new DiscoveredFileWithMetadata
                    {
                        Path = author.Path + "/Session/02.mp3",
                        AllTags = new() { ["ARTIST"] = new() { author.Name } }
                    };
                    var group = svc.MatchFilesToLibraryAsync(new[] { first, second }, author.Id, context).GetAwaiter().GetResult();
                    Assert.Multiple(() =>
                    {
                        Assert.That(group.UnmatchedFiles, Has.Length.EqualTo(2));
                        Assert.That(group.HasContradictoryEmbeddedEvidence, Is.True);
                        Assert.That(v5.Requests, Has.Count.EqualTo(1));
                        Assert.That(v5.Requests.All(request => !request.ContainsKey("COMPOSER")), Is.True, "The chapter-only narrator value is absent from the shared query.");
                        Assert.That(v5.FilePaths, Is.EqualTo(new string[] { null }), "The shared query must retain the blocked path decision from its member.");
                    });
                    TestContext.Progress.WriteLine($"Hobbit V5 guard ({database.DatabaseType}): Serkis-only control selected {control.MatchedFiles.FirstOrDefault()?.EditionId.ToString() ?? "none"}; positive conflicts {conflicts}; single and grouped path hints excluded.");
                });
            }
        }

        private static DiscoveredFileWithMetadata HobbitFile(string path) => new()
        {
            Path = path,
            DurationSeconds = 39966,
            AllTags = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase)
            {
                ["TITLE"] = new() { "The Hobbit" },
                ["ALBUM"] = new() { "The Hobbit" },
                ["ARTIST"] = new() { "J. R. R. Tolkien" },
                ["ALBUMARTIST"] = new() { "J. R. R. Tolkien" },
                ["COMPOSER"] = new() { "Rob Inglis" },
                ["GROUPING"] = new() { "The Lord of the Rings #0.5" }
            }
        };

        private sealed class SameAuthorDuplicateTitleEditionFtsRepository : StagedEditionFtsStub
        {
            public readonly List<(int? AuthorId, List<string> Tokens)> Calls = new List<(int? AuthorId, List<string> Tokens)>();

            public override bool FtsTableExists() => true;
            public override void RebuildIndex() { }
            protected override List<EditionFtsMatch> SelectEditions(int? authorId, IEnumerable<string> tokens, BookMediaType mediaType, int limit) => Evaluate(authorId, tokens);

            private List<EditionFtsMatch> Evaluate(int? authorId, IEnumerable<string> tokens)
            {
                var tokenList = (tokens ?? Array.Empty<string>())
                    .Where(token => !string.IsNullOrWhiteSpace(token))
                    .Select(token => token.ToLowerInvariant())
                    .ToList();
                Calls.Add((authorId, tokenList));

                if (!tokenList.Any(token => token.StartsWith("rebel", StringComparison.OrdinalIgnoreCase)))
                {
                    return new List<EditionFtsMatch>();
                }

                var candidates = new List<EditionFtsMatch>
                {
                    new EditionFtsMatch
                    {
                        EditionId = 801,
                        BookId = 401,
                        EditionTitle = "Rebels",
                        BookTitle = "Rebels",
                        AuthorId = 70,
                        AuthorName = "Callie Hart",
                        MatchScore = 11
                    },
                    new EditionFtsMatch
                    {
                        EditionId = 802,
                        BookId = 402,
                        EditionTitle = "Rebels",
                        BookTitle = "Rebels",
                        AuthorId = 70,
                        AuthorName = "Callie Hart",
                        MatchScore = 10
                    }
                };

                return authorId.HasValue
                    ? candidates.Where(candidate => candidate.AuthorId == authorId.Value).ToList()
                    : candidates;
            }
        }

        private sealed class SingleAuthorTitleEditionFtsRepository : StagedEditionFtsStub
        {
            public readonly List<(int? AuthorId, List<string> Tokens)> Calls = new List<(int? AuthorId, List<string> Tokens)>();

            public override bool FtsTableExists() => true;
            public override void RebuildIndex() { }
            protected override List<EditionFtsMatch> SelectEditions(int? authorId, IEnumerable<string> tokens, BookMediaType mediaType, int limit) => Evaluate(authorId, tokens);

            private List<EditionFtsMatch> Evaluate(int? authorId, IEnumerable<string> tokens)
            {
                var tokenList = (tokens ?? Array.Empty<string>())
                    .Where(token => !string.IsNullOrWhiteSpace(token))
                    .Select(token => token.ToLowerInvariant())
                    .ToList();
                Calls.Add((authorId, tokenList));

                if (!tokenList.Contains("whipping") || !tokenList.Contains("star"))
                {
                    return new List<EditionFtsMatch>();
                }

                return new List<EditionFtsMatch>
                {
                    new EditionFtsMatch
                    {
                        EditionId = 675,
                        BookId = 224,
                        EditionTitle = "Whipping Star",
                        BookTitle = "Whipping Star",
                        AuthorId = 6,
                        AuthorName = "Frank Herbert",
                        MatchScore = 12
                    }
                };
            }
        }

        [Test]
        public async Task near_exact_title_ambiguity_should_stay_insufficient_and_allow_exact_path_title_retry()
        {
            // Near-exact (typo/plural tier) ambiguity across different works is shared
            // weak evidence, NOT positive competing proof. The path retry must stay available so an exact
            // folder title can restore eligibility; ordinary deterministic ordering still chooses among
            // otherwise-identical duplicate works. Reachable shape: SAME-author works with the same title
            // and a typo-tier tag - the per-candidate author gate rejects cross-author shapes earlier as
            // insufficient, so they were never the blocked class.
            var logger = LogManager.GetCurrentClassLogger();
            var containment = new ContainmentValidator(new TagNormalizer(), logger);
            var fts = new SameAuthorDuplicateTitleEditionFtsRepository();
            var svc = new FileMatchingService(
                matchingLogger: new NullMatchingUploadLogger(),
                v5MatchingService: null,
                containmentValidator: containment,
                pendingAuthorImportService: null,
                commandQueue: null,
                authorFolderMatchingService: null,
                rootFolderService: null,
                configService: ConfigServiceTestProxy.Create(strictness: BookMatchingStrictness.Balanced, usePathAsTagsFallback: true),
                authorService: new StubAuthorService(new Author { Id = 70, Name = "Callie Hart", Path = "/audiobooks/Callie Hart" }),
                eventAggregator: null,
                authorLibraryService: null,
                editionFtsRepository: fts,
                bookService: null,
                editionService: null,
                editionRepository: null,
                mediaInfoExtractor: null,
                logger: logger);

            var file = new DiscoveredFileWithMetadata
            {
                Path = "/audiobooks/Callie Hart/Rebels/Rebel.epub",
                AllTags = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase)
                {
                    { "TITLE", new List<string> { "Rebel" } },
                    { "AUTHOR", new List<string> { "Callie Hart" } }
                }
            };

            var result = await svc.MatchFilesToLibraryAsync(new[] { file }, null, new MatchingContext
            {
                AllowV5Identification = false,
                AllowAuthorImport = false,
                DeferUnmatchedToAuthorReady = false,
                AllowUnscopedFallback = false,
                PerFileMatching = true
            });

            Assert.That(result.MatchedFiles, Has.Length.EqualTo(1), "Ambiguous duplicate-title evidence must stay recoverable through exact folder evidence.");
            Assert.That(result.MatchedFiles.Single().EditionId, Is.EqualTo(801), "Once exact path-title evidence restores eligibility, the existing deterministic candidate ordering must choose edition 801.");
            Assert.That(fts.Calls, Has.Count.GreaterThanOrEqualTo(2), "The path retry must run after the ambiguous embedded attempt.");
        }

        [Test]
        public async Task unbridgeable_author_value_without_rival_support_should_stay_insufficient()
        {
            // Contract pin: an author-ish value the containment validator cannot bridge ("F.H." for
            // Frank Herbert) names no rival, so it is insufficient evidence - never a contradiction -
            // and the folder may still confirm the author.
            var logger = LogManager.GetCurrentClassLogger();
            var containment = new ContainmentValidator(new TagNormalizer(), logger);
            var fts = new SingleAuthorTitleEditionFtsRepository();
            var svc = new FileMatchingService(
                matchingLogger: new NullMatchingUploadLogger(),
                v5MatchingService: null,
                containmentValidator: containment,
                pendingAuthorImportService: null,
                commandQueue: null,
                authorFolderMatchingService: null,
                rootFolderService: null,
                configService: ConfigServiceTestProxy.Create(strictness: BookMatchingStrictness.Balanced, usePathAsTagsFallback: true),
                authorService: new StubAuthorService(new Author { Id = 6, Name = "Frank Herbert", Path = "/audiobooks/Frank Herbert" }),
                eventAggregator: null,
                authorLibraryService: null,
                editionFtsRepository: fts,
                bookService: null,
                editionService: null,
                editionRepository: null,
                mediaInfoExtractor: null,
                logger: logger);

            var file = new DiscoveredFileWithMetadata
            {
                Path = "/audiobooks/Frank Herbert/Whipping Star/Whipping Star.epub",
                AllTags = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase)
                {
                    { "TITLE", new List<string> { "Whipping Star" } },
                    { "ARTIST", new List<string> { "F.H." } }
                }
            };

            var result = await svc.MatchFilesToLibraryAsync(new[] { file }, null, new MatchingContext
            {
                AllowV5Identification = false,
                AllowAuthorImport = false,
                DeferUnmatchedToAuthorReady = false,
                AllowUnscopedFallback = false,
                PerFileMatching = true
            });

            Assert.That(result.MatchedFiles, Has.Length.EqualTo(1), "A containment-missed author value with no rival support must not block path recovery.");
            Assert.That(result.MatchedFiles.Single().EditionId, Is.EqualTo(675));
            Assert.That(fts.AuthorScopedCalls.Single().AuthorIds, Is.Empty);
            Assert.That(fts.Calls.Single().Tokens, Does.Contain("herbert"), "The path retry must run after the insufficient embedded attempt.");
        }

    }
}
