using System.Collections.Generic;
using System.IO;
using NUnit.Framework;
using NzbDrone.Core.Books;
using NzbDrone.Core.CustomFormats;
using NzbDrone.Core.MediaFiles;
using NzbDrone.Core.Organizer;
using NzbDrone.Core.Qualities;

namespace Chaptarr.Core.Test.Organizer
{
    public partial class FileNameBuilderSeriesTokensFixture
    {
        [TestCase("B002V1OF70", "B000000000", "Grave Peril [B002V1OF70]")]
        [TestCase(null, "B000000000", "Grave Peril [B000000000]")]
        [TestCase(null, null, "Grave Peril")]
        public void asin_token_prefers_audible_and_drops_brackets_when_unknown(string audible, string asin, string folder)
        {
            var config = NamingConfig.Default;
            config.RenameBooks = true;
            config.StandardBookFormat = "{Book Title}{ [ASIN]}/{Book Title}";
            var author = new Author { Name = "Jim Butcher" };
            var edition = new Edition { Title = "Grave Peril", Book = new Book { Author = author }, AudibleASIN = audible, Asin = asin };
            var file = new BookFile { Path = "original", Quality = new QualityModel(Quality.MP3) };

            var name = CreateBuilder().BuildBookFileName(author, edition, file, config, new List<CustomFormat>());

            Assert.That(name, Is.EqualTo(Path.Combine(folder, "Grave Peril")));
        }
    }
}
