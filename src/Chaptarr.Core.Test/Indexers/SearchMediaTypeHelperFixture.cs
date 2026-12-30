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

            Assert.That(filtered, Is.EqualTo(new List<int> { 3000, 3010, 3030, 3040, 3050, 7000, 8010 }));
        }

        [Test]
        public void should_only_use_book_categories_for_ebook_searches()
        {
            var categories = new[] { 2000, 3000, 3030, 5000, 7000, 7010, 7020, 7030, 7040, 8010, 7020 };

            var filtered = SearchMediaTypeHelper.FilterCategoriesForMediaType(categories, BookMediaType.Ebook);

            Assert.That(filtered, Is.EqualTo(new List<int> { 7000, 7010, 7020, 7030, 7040, 8010 }));
        }

        [Test]
        public void should_keep_custom_categories_for_both_media_types()
        {
            // Prowlarr exposes indexer-specific categories as 100000 + id (#407). Jackett's per-tracker
            // ids don't follow that pattern: Knaben's "EBooks" is 9101000, which % 100000 looks like Console.
            var categories = new[] { 3030, 7020, 103030, 107020, 100001, 9101000, 9105000 };

            Assert.That(SearchMediaTypeHelper.FilterCategoriesForMediaType(categories, BookMediaType.Audiobook),
                Is.EqualTo(new List<int> { 3030, 103030, 107020, 100001, 9101000, 9105000 }));
            Assert.That(SearchMediaTypeHelper.FilterCategoriesForMediaType(categories, BookMediaType.Ebook),
                Is.EqualTo(new List<int> { 7020, 103030, 107020, 100001, 9101000, 9105000 }));
        }

        [Test]
        public void should_keep_other_categories_for_both_media_types()
        {
            var categories = new[] { 3030, 7020, 8000, 8010 };

            Assert.That(SearchMediaTypeHelper.FilterCategoriesForMediaType(categories, BookMediaType.Audiobook),
                Is.EqualTo(new List<int> { 3030, 8000, 8010 }));
            Assert.That(SearchMediaTypeHelper.FilterCategoriesForMediaType(categories, BookMediaType.Ebook),
                Is.EqualTo(new List<int> { 7020, 8000, 8010 }));
        }

        [Test]
        public void should_still_drop_standard_categories_of_the_other_format_and_non_book_media()
        {
            var categories = new[] { 2000, 3030, 5000, 7020 };

            Assert.That(SearchMediaTypeHelper.FilterCategoriesForMediaType(categories, BookMediaType.Audiobook),
                Is.EqualTo(new List<int> { 3030 }));
            Assert.That(SearchMediaTypeHelper.FilterCategoriesForMediaType(categories, BookMediaType.Ebook),
                Is.EqualTo(new List<int> { 7020 }));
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
