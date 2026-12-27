using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using NLog;
using NUnit.Framework;
using NzbDrone.Common.Cache;
using NzbDrone.Common.Disk;
using NzbDrone.Common.Http;
using NzbDrone.Common.Serializer;
using NzbDrone.Core.Books;
using NzbDrone.Core.Books.Calibre;
using NzbDrone.Core.Configuration;
using NzbDrone.Core.MediaCover;
using NzbDrone.Core.MediaFiles;
using NzbDrone.Core.Qualities;
using NzbDrone.Core.RemotePathMappings;
using static Chaptarr.Core.Test.Common.InterfaceProxy;

namespace Chaptarr.Core.Test.MediaFiles
{
    // "Set Calibre Tags Once": Chaptarr's genres reach Calibre's Tags only when the Calibre book is
    // created. Every later write must leave Calibre's tags (e.g. Calibre-Web per-user tags) alone.
    [TestFixture]
    public class CalibreTagsOnceFixture
    {
        private string _directory;
        private string _bookPath;
        private List<string> _setFieldsBodies;

        [SetUp]
        public void SetUp()
        {
            _directory = Directory.CreateTempSubdirectory("chaptarr-calibre-tags-").FullName;
            _bookPath = Path.Combine(_directory, "Dune.epub");
            File.WriteAllText(_bookPath, "epub");
            _setFieldsBodies = new List<string>();
        }

        [TearDown]
        public void TearDown()
        {
            Directory.Delete(_directory, true);
        }

        private CalibreProxy CreateProxy(IMediaFileService media = null)
        {
            var bookJson = new
            {
                application_id = 7,
                format_metadata = new Dictionary<string, object> { { "epub", new { path = _bookPath, size = 4 } } }
            }.ToJson();

            var httpClient = Proxy<IHttpClient>((m, a) =>
            {
                var request = (HttpRequest)a[0];
                var url = request.Url.ToString();

                if (m.Name == nameof(IHttpClient.Execute))
                {
                    if (url.Contains("/cdb/set-fields/"))
                    {
                        _setFieldsBodies.Add(Encoding.UTF8.GetString(request.ContentData));
                    }

                    // Calibre confirms a write by returning the changed book under its id.
                    return new HttpResponse(request, new HttpHeader(), "{\"7\":{}}", HttpStatusCode.OK);
                }

                if (m.IsGenericMethod && (m.Name == nameof(IHttpClient.Get) || m.Name == nameof(IHttpClient.Post)))
                {
                    var content = url.Contains("/cdb/add-book/") ? new { book_id = 7, id = 7 }.ToJson() : bookJson;
                    var raw = new HttpResponse(request, new HttpHeader { ContentType = "application/json" }, content, HttpStatusCode.OK);
                    return Activator.CreateInstance(m.ReturnType, raw);
                }

                throw new AssertionException($"Unexpected HTTP call {m.Name} {url}");
            });

            return new CalibreProxy(
                httpClient,
                Proxy<IMapCoversToLocal>((m, a) => m.Name == nameof(IMapCoversToLocal.ReadLocalBookCover) ? (Ready: false, Data: (byte[])null) : throw new AssertionException(m.Name)),
                Proxy<IRemotePathMappingService>((m, a) => a[1]),
                Proxy<IRootFolderWatchingService>((m, a) => null),
                media ?? Proxy<IMediaFileService>((m, a) => null),
                Proxy<IConfigService>((m, a) => m.Name == "get_EmbedMetadata" ? (object)false : throw new AssertionException(m.Name)),
                Proxy<ICacheManager>((m, a) => m.Name == nameof(ICacheManager.GetCache) ? Proxy<ICached<CalibreBook>>((cm, ca) => null) : throw new AssertionException(m.Name)),
                Proxy<IFileMutationSafetyService>((m, a) => throw new AssertionException(m.Name)),
                Proxy<ICalibreLibraryGate>((m, a) => throw new AssertionException(m.Name)),
                LogManager.GetCurrentClassLogger());
        }

        private BookFile CreateFile(int calibreId)
        {
            var book = new Book { Id = 1, Title = "Dune", Genres = new List<string> { "science-fiction" } };
            var edition = new Edition { Id = 1, BookId = 1, Title = "Dune", Book = book };

            return new BookFile
            {
                Path = _bookPath,
                CalibreId = calibreId,
                Quality = new QualityModel(Quality.EPUB),
                Author = new Author { Name = "Frank Herbert" },
                Edition = edition
            };
        }

        private static CalibreSettings Settings(bool tagsOnce) => new CalibreSettings
        {
            Host = "localhost", Port = 8080, Library = "Calibre_Library", SetTagsOnAddOnly = tagsOnce
        };

        private static bool HasTags(string body) => body.Contains("\"tags\"", StringComparison.Ordinal);

        [Test]
        public void later_metadata_writes_keep_calibre_tags_when_set_once()
        {
            CreateProxy().SetFields(CreateFile(7), Settings(tagsOnce: true));

            Assert.That(_setFieldsBodies, Has.Count.EqualTo(1));
            Assert.That(HasTags(_setFieldsBodies[0]), Is.False, _setFieldsBodies[0]);
            Assert.That(_setFieldsBodies[0], Does.Contain("\"title\""), "Other metadata must still be written");
        }

        [TestCase(7, 1)]
        [TestCase(0, 0)]
        public void retag_does_not_bring_back_an_id_that_a_library_change_cleared(int storedId, int saves)
        {
            var saved = 0;
            var file = CreateFile(7);
            file.Id = 5;
            var media = Proxy<IMediaFileService>((m, a) =>
            {
                if (m.Name == nameof(IMediaFileService.GetExisting)) return new List<BookFile> { new() { Id = 5, CalibreId = storedId } };
                saved++;
                return null;
            });

            CreateProxy(media).SetFields(file, Settings(tagsOnce: false));

            Assert.That(saved, Is.EqualTo(saves));
        }

        [Test]
        public void later_metadata_writes_send_tags_by_default()
        {
            CreateProxy().SetFields(CreateFile(7), Settings(tagsOnce: false));

            Assert.That(HasTags(_setFieldsBodies.Single()), Is.True);
            Assert.That(_setFieldsBodies.Single(), Does.Contain("Science Fiction"));
        }

        [Test]
        public void new_calibre_book_gets_tags_when_set_once()
        {
            var file = CreateProxy().AddAndConvert(CreateFile(0), Settings(tagsOnce: true));

            Assert.That(file.CalibreId, Is.EqualTo(7));
            Assert.That(HasTags(_setFieldsBodies.Single()), Is.True);
        }

        [Test]
        public void format_added_to_existing_calibre_book_keeps_tags_when_set_once()
        {
            CreateProxy().AddAndConvert(CreateFile(7), Settings(tagsOnce: true));

            // First body adds the format, second sets metadata.
            Assert.That(_setFieldsBodies, Has.Count.EqualTo(2));
            Assert.That(_setFieldsBodies[0], Does.Contain("added_formats"));
            Assert.That(_setFieldsBodies.Any(HasTags), Is.False);
        }
    }
}
