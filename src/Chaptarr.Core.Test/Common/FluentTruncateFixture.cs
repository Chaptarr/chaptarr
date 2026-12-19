using System.Text;
using NUnit.Framework;
using NzbDrone.Core;

namespace Chaptarr.Core.Test.Common
{
    [TestFixture]
    public class FluentTruncateFixture
    {
        [Test]
        public void should_not_split_surrogate_pair_after_lone_low_surrogate()
        {
            // lone low surrogate, then a valid pair (U+1F600), then ASCII
            var value = "\uDE00😀x";

            var result = value.Truncate(6);

            Assert.That(result, Is.EqualTo("\uDE00"));
            Assert.That(Encoding.UTF8.GetByteCount(result), Is.LessThanOrEqualTo(6));
        }

        [Test]
        public void should_size_lone_high_surrogate_as_one_char()
        {
            // lone high surrogate (3 bytes as replacement char) followed by ASCII
            var value = "\uD83Dab";

            var result = value.Truncate(3);

            Assert.That(result, Is.EqualTo("\uD83D"));
        }

        [Test]
        public void should_keep_valid_surrogate_pair_whole_or_drop_it()
        {
            var value = "ab😀cd";

            Assert.That(value.Truncate(5), Is.EqualTo("ab"));
            Assert.That(value.Truncate(6), Is.EqualTo("ab😀"));
        }

        [Test]
        public void should_return_short_string_unchanged()
        {
            Assert.That("abc".Truncate(10), Is.EqualTo("abc"));
        }
    }
}
