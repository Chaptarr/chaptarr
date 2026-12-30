using System.Collections.Generic;
using System.Linq;
using System.Web;
using Chaptarr.Core.Test.Common;
using NLog;
using NUnit.Framework;
using NzbDrone.Core.Books;
using NzbDrone.Core.Indexers;
using NzbDrone.Core.Indexers.Newznab;
using NzbDrone.Core.Indexers.Torznab;
using NzbDrone.Core.IndexerSearch.Definitions;

namespace Chaptarr.Core.Test.Indexers
{
    [TestFixture(false)]
    [TestFixture(true)]
    public class NewznabApostropheFallbackFixture
    {
        private readonly bool _torznab;

        public NewznabApostropheFallbackFixture(bool torznab)
        {
            _torznab = torznab;
        }

        [TestCase("Pirateaba", "Memory's Flame", "Memory's Flame", "Memorys Flame")]
        [TestCase("Pirateaba", "Memory\u2019s Flame", "Memory\u2019s Flame", "Memorys Flame")]
        [TestCase("Pirateaba", "Memory`s Flame", "Memory`s Flame", "Memorys Flame")]
        [TestCase("Terry Mancour", "The Spellmonger's Honeymoon: A Spellmonger Novella", "Spellmonger's Honeymoon", "Spellmongers Honeymoon")]
        public void should_append_apostrophe_stripped_fallback_tiers_for_apostrophe_and_backtick_titles(
            string authorName,
            string bookTitle,
            string expectedOriginalQuery,
            string expectedStrippedQuery)
        {
            var generator = CreateGenerator();
            var chain = generator.GetSearchRequests(Criteria(authorName, bookTitle));

            Assert.That(chain.Tiers, Is.EqualTo(6));
            Assert.That(TierQueries(chain, 0), Is.EqualTo(new[] { $"book|{authorName}|{expectedOriginalQuery}" }));
            Assert.That(TierQueries(chain, 1), Is.EqualTo(new[] { $"book||{expectedOriginalQuery}" }));
            Assert.That(TierQueries(chain, 2), Is.EqualTo(new[]
            {
                $"{expectedOriginalQuery} {authorName}",
                $"{authorName} {expectedOriginalQuery}"
            }));
            Assert.That(TierQueries(chain, 3), Is.EqualTo(new[] { expectedOriginalQuery }));
            Assert.That(TierQueries(chain, 4), Is.EqualTo(new[] { $"{expectedStrippedQuery} {authorName}" }));
            Assert.That(TierQueries(chain, 5), Is.EqualTo(new[] { expectedStrippedQuery }));
        }

        [Test]
        public void should_append_apostrophe_stripped_book_fallback_when_indexer_supports_only_book_search()
        {
            var capabilities = new NewznabCapabilities
            {
                SupportedSearchParameters = null,
                SupportedBookSearchParameters = new[] { "author", "title" }
            };
            var generator = CreateGenerator(capabilities);

            var chain = generator.GetSearchRequests(Criteria("Pirateaba", "Memory's Flame"));

            Assert.That(chain.Tiers, Is.EqualTo(4));
            Assert.That(TierQueries(chain, 0), Is.EqualTo(new[] { "book|Pirateaba|Memory's Flame" }));
            Assert.That(TierQueries(chain, 1), Is.EqualTo(new[] { "book||Memory's Flame" }));
            Assert.That(TierQueries(chain, 2), Is.EqualTo(new[] { "book|Pirateaba|Memorys Flame" }));
            Assert.That(TierQueries(chain, 3), Is.EqualTo(new[] { "book||Memorys Flame" }));
        }

        [TestCase("Storm Front")]
        [TestCase("++!")]
        public void should_not_add_extra_tiers_when_book_query_has_no_apostrophe(string bookTitle)
        {
            var generator = CreateGenerator();

            var chain = generator.GetSearchRequests(Criteria("Jim Butcher", bookTitle));

            Assert.That(chain.Tiers, Is.EqualTo(4));
            Assert.That(chain.GetAllTiers().SelectMany(page => page).Count(), Is.EqualTo(5));
        }

        [Test]
        public void should_not_emit_empty_fallback_when_stripping_apostrophes_leaves_nothing()
        {
            var generator = CreateGenerator();

            var chain = generator.GetSearchRequests(Criteria("Example Author", "'''"));

            Assert.That(chain.Tiers, Is.EqualTo(4));
        }

        private NewznabRequestGenerator CreateGenerator(NewznabCapabilities capabilities = null)
        {
            var logger = LogManager.GetLogger(nameof(NewznabApostropheFallbackFixture));
            var provider = InterfaceProxy.Proxy<INewznabCapabilitiesProvider>((_, _) => capabilities ?? new NewznabCapabilities());
            NewznabRequestGenerator generator = _torznab
                ? new TorznabRequestGenerator(provider, logger, "Test Indexer")
                : new NewznabRequestGenerator(provider, logger, "Test Indexer");
            generator.Settings = new NewznabSettings
            {
                BaseUrl = "https://indexer.example",
                Categories = new[] { 3030 }
            };
            generator.MaxPages = 1;
            return generator;
        }

        private static BookSearchCriteria Criteria(string authorName, string bookTitle)
        {
            return new BookSearchCriteria
            {
                Author = new Author { Name = authorName },
                BookTitle = bookTitle,
                Books = new List<Book> { new Book { MediaType = BookMediaType.Audiobook } }
            };
        }

        private static List<string> TierQueries(IndexerPageableRequestChain chain, int tierIndex)
        {
            return chain.GetTier(tierIndex)
                .Select(page => SearchText(page.First()))
                .ToList();
        }

        private static string SearchText(IndexerRequest request)
        {
            var query = HttpUtility.ParseQueryString(request.Url.Query);
            return query["q"] ?? $"{query["t"]}|{query["author"]}|{query["title"]}";
        }
    }
}
