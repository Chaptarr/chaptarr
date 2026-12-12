using System.Collections.Generic;
using NUnit.Framework;
using NzbDrone.Core.Books;
using NzbDrone.Core.Indexers;

namespace Chaptarr.Core.Test.Indexers
{
    [TestFixture]
    public class SearchMediaTypeHelperFixture
    {
        [Test]
        public void should_use_selected_audio_and_generic_book_categories_for_audiobook_searches()
        {
            var categories = new[] { 2000, 3000, 3010, 3030, 3040, 3050, 5000, 7000, 7020, 8010, 3030, 7000 };

            var filtered = SearchMediaTypeHelper.FilterCategoriesForMediaType(categories, BookMediaType.Audiobook);

            Assert.That(filtered, Is.EqualTo(new List<int> { 3000, 3010, 3030, 3040, 3050, 7000 }));
        }

        [Test]
        public void should_only_use_book_categories_for_ebook_searches()
        {
            var categories = new[] { 2000, 3000, 3030, 5000, 7000, 7010, 7020, 7030, 7040, 8010, 7020 };

            var filtered = SearchMediaTypeHelper.FilterCategoriesForMediaType(categories, BookMediaType.Ebook);

            Assert.That(filtered, Is.EqualTo(new List<int> { 7000, 7010, 7020, 7030, 7040 }));
        }

        [Test]
        public void should_keep_custom_audiobook_categories_for_audiobook_searches()
        {
            // Prowlarr exposes indexer-specific categories as 100000 + id (#407).
            var categories = new[] { 3030, 103030, 103130, 107020 };

            var filtered = SearchMediaTypeHelper.FilterCategoriesForMediaType(categories, BookMediaType.Audiobook);

            Assert.That(filtered, Is.EqualTo(new List<int> { 3030, 103030, 103130 }));
        }

        [Test]
        public void should_keep_custom_ebook_categories_for_ebook_searches()
        {
            var categories = new[] { 7020, 103030, 107020, 107120 };

            var filtered = SearchMediaTypeHelper.FilterCategoriesForMediaType(categories, BookMediaType.Ebook);

            Assert.That(filtered, Is.EqualTo(new List<int> { 7020, 107020, 107120 }));
        }

        [Test]
        public void should_keep_unclassifiable_custom_categories_for_both_media_types()
        {
            var categories = new[] { 3030, 7020, 100001, 125000 };

            Assert.That(SearchMediaTypeHelper.FilterCategoriesForMediaType(categories, BookMediaType.Audiobook),
                Is.EqualTo(new List<int> { 3030, 100001, 125000 }));
            Assert.That(SearchMediaTypeHelper.FilterCategoriesForMediaType(categories, BookMediaType.Ebook),
                Is.EqualTo(new List<int> { 7020, 100001, 125000 }));
        }

        [Test]
        public void should_drop_custom_categories_that_mirror_non_book_categories()
        {
            // 105000 mirrors TV (5000) and 102000 mirrors Movies (2000).
            var categories = new[] { 3030, 102000, 105000 };

            Assert.That(SearchMediaTypeHelper.FilterCategoriesForMediaType(categories, BookMediaType.Audiobook),
                Is.EqualTo(new List<int> { 3030 }));
        }

        [Test]
        public void should_not_add_categories_that_were_not_configured()
        {
            var categories = new[] { 103130 };

            Assert.That(SearchMediaTypeHelper.FilterCategoriesForMediaType(categories, BookMediaType.Audiobook),
                Is.EqualTo(new List<int> { 103130 }));
            Assert.That(SearchMediaTypeHelper.FilterCategoriesForMediaType(categories, BookMediaType.Ebook),
                Is.Empty);
        }

        [Test]
        public void should_keep_all_configured_categories_for_mixed_media_searches()
        {
            var categories = new[] { 2000, 3030, 7020, 7020 };

            var filtered = SearchMediaTypeHelper.FilterCategoriesForMediaType(categories, null);

            Assert.That(filtered, Is.EqualTo(new List<int> { 2000, 3030, 7020 }));
        }
    }
}
