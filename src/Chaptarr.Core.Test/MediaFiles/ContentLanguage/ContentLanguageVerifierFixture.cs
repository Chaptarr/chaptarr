using System;
using System.Collections.Generic;
using System.IO;
using NLog;
using NUnit.Framework;
using NzbDrone.Core.Books;
using NzbDrone.Core.Configuration;
using NzbDrone.Core.MediaFiles.ContentLanguage;
using NzbDrone.Core.Profiles.Metadata;
using static Chaptarr.Core.Test.Common.InterfaceProxy;
using static Chaptarr.Core.Test.MediaFiles.ContentLanguage.ContentLanguageDetectorFixture;

namespace Chaptarr.Core.Test.MediaFiles.ContentLanguage
{
    [TestFixture]
    public class ContentLanguageVerifierFixture
    {
        private string _dir;

        [SetUp]
        public void SetUp()
        {
            _dir = Path.Combine(Path.GetTempPath(), "content-language-" + Guid.NewGuid());
            Directory.CreateDirectory(_dir);
        }

        [TearDown]
        public void TearDown()
        {
            Directory.Delete(_dir, true);
        }

        [Test]
        public void rejects_ebook_in_a_language_the_profile_does_not_allow()
        {
            var rejection = Subject(enabled: true, allowed: "deu").Verify(Author(), BookMediaType.Ebook, new[] { Book("book.epub", English) });

            Assert.That(rejection, Is.Not.Null);
            Assert.That(rejection.Category, Is.EqualTo(ContentLanguageVerifier.RejectionCategory));
            Assert.That(rejection.Reason, Does.Contain("English").And.Contain("German").And.Contain("book.epub"));
        }

        [Test]
        public void accepts_ebook_in_an_allowed_language()
        {
            Assert.That(Subject(enabled: true, allowed: "deu, eng").Verify(Author(), BookMediaType.Ebook, new[] { Book("book.epub", English) }), Is.Null);
        }

        [Test]
        public void accepts_when_any_classified_file_is_allowed()
        {
            var files = new[] { Book("de.epub", German), Book("en.epub", English) };
            Assert.That(Subject(enabled: true, allowed: "deu").Verify(Author(), BookMediaType.Ebook, files), Is.Null);
        }

        [Test]
        public void accepts_when_the_language_cannot_be_determined()
        {
            Assert.That(Subject(enabled: true, allowed: "deu").Verify(Author(), BookMediaType.Ebook, new[] { Book("short.epub", "Hallo") }), Is.Null);
        }

        [Test]
        public void does_nothing_when_disabled()
        {
            Assert.That(Subject(enabled: false, allowed: "deu").Verify(Author(), BookMediaType.Ebook, new[] { Book("book.epub", English) }), Is.Null);
        }

        [Test]
        public void does_nothing_without_a_language_filter_in_the_profile()
        {
            Assert.That(Subject(enabled: true, allowed: "").Verify(Author(), BookMediaType.Ebook, new[] { Book("book.epub", English) }), Is.Null);
        }

        [Test]
        public void uses_audio_language_tags()
        {
            var path = Path.Combine(_dir, "part1.mp3");
            File.WriteAllBytes(path, new byte[16]);
            var tags = new Dictionary<string, Dictionary<string, List<string>>>
            {
                [path] = new Dictionary<string, List<string>> { ["ID3v2:TLAN"] = new List<string> { "eng" } }
            };

            var rejection = Subject(enabled: true, allowed: "deu").Verify(Author(), BookMediaType.Audiobook, new[] { path }, tags);

            Assert.That(rejection?.Category, Is.EqualTo(ContentLanguageVerifier.RejectionCategory));
        }

        private string Book(string name, string paragraph)
        {
            var path = Path.Combine(_dir, name);
            using var epub = Epub(Repeat(paragraph, 30));
            File.WriteAllBytes(path, epub.ToArray());
            return path;
        }

        private static Author Author() => new Author { EbookMetadataProfileId = 1, AudiobookMetadataProfileId = 1 };

        private static ContentLanguageVerifier Subject(bool enabled, string allowed)
        {
            var profile = new MetadataProfile { Id = 1, Name = "Test Profile", AllowedLanguages = allowed };

            var config = Proxy<IConfigService>((method, _) => method.Name == "get_" + nameof(IConfigService.VerifyContentLanguageOnImport)
                ? enabled
                : throw new NotSupportedException(method.Name));

            var profiles = Proxy<IMetadataProfileService>((method, _) => method.Name switch
            {
                nameof(IMetadataProfileService.Exists) => true,
                nameof(IMetadataProfileService.Get) => profile,
                _ => throw new NotSupportedException(method.Name)
            });

            return new ContentLanguageVerifier(config, profiles, LogManager.GetLogger(nameof(ContentLanguageVerifierFixture)));
        }
    }
}
