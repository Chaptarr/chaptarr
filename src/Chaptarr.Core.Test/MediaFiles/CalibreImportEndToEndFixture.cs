using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;
using NLog;
using NUnit.Framework;
using NzbDrone.Common.Cache;
using NzbDrone.Common.Disk;
using NzbDrone.Common.Http;
using NzbDrone.Common.Serializer;
using NzbDrone.Core.Books;
using NzbDrone.Core.Books.Calibre;
using NzbDrone.Core.Configuration;
using NzbDrone.Core.Http;
using NzbDrone.Core.MediaCover;
using NzbDrone.Core.MediaFiles;
using NzbDrone.Core.Parser.Model;
using NzbDrone.Core.Qualities;
using NzbDrone.Core.RemotePathMappings;
using NzbDrone.Core.RootFolders;
using static Chaptarr.Core.Test.Common.InterfaceProxy;

namespace Chaptarr.Core.Test.MediaFiles
{
    // Runs the real import routing through the real Calibre client against a fake Content Server that
    // stores files, confirms writes and reports formats as Calibre does.
    [TestFixture]
    public class CalibreImportEndToEndFixture
    {
        private const int ExistingId = 40;

        private string _directory;
        private string _library;
        private string _download;
        private RootFolder _root;
        private Dictionary<int, Dictionary<string, string>> _calibre;
        private List<JObject> _metadataWrites;
        private string _metadataFailure;
        private int _nextId;

        [SetUp]
        public void SetUp()
        {
            _directory = Directory.CreateTempSubdirectory("chaptarr-calibre-e2e-").FullName;
            _library = Directory.CreateDirectory(Path.Combine(_directory, "calibre")).FullName;
            _download = Path.Combine(Directory.CreateDirectory(Path.Combine(_directory, "downloads")).FullName, "release.epub");
            File.WriteAllText(_download, "new epub");
            _calibre = new Dictionary<int, Dictionary<string, string>>();
            _metadataWrites = new List<JObject>();
            _metadataFailure = null;
            _nextId = 12;
            _root = new RootFolder
            {
                Path = _library,
                FolderType = FolderType.Ebook,
                IsCalibreLibrary = true,
                CalibreSettings = new CalibreSettings { Host = "localhost", Port = 8080, Library = "books", SetTagsOnAddOnly = true }
            };
        }

        [TearDown]
        public void TearDown() => Directory.Delete(_directory, true);

        private void Store(int id, string format, byte[] content, DateTime? modified = null)
        {
            var path = Path.Combine(_library, "Frank Herbert", $"Dune ({id})", "Dune - Frank Herbert." + format.ToLowerInvariant());
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            File.WriteAllBytes(path, content);
            if (modified.HasValue) File.SetLastWriteTimeUtc(path, modified.Value);
            if (!_calibre.TryGetValue(id, out var formats)) _calibre[id] = formats = new Dictionary<string, string>();
            formats[format.ToLowerInvariant()] = path;
        }

        private string BookJson(int id) => new
        {
            application_id = id,
            // Calibre still lists a format whose file is gone, but without a path.
            format_metadata = _calibre[id].ToDictionary(x => x.Key, x => File.Exists(x.Value)
                ? (object)new { path = x.Value, size = new FileInfo(x.Value).Length, mtime = File.GetLastWriteTimeUtc(x.Value) }
                : new { })
        }.ToJson();

        private (HttpStatusCode Status, string Content) Answer(HttpRequest request)
        {
            var url = request.Url.ToString();
            var id = int.TryParse(Regex.Match(url, @"/(?:set-fields|delete-books|ajax/book)/(\d+)").Groups[1].Value, out var parsed) ? parsed : 0;

            if (url.Contains("/cdb/add-book/"))
            {
                Store(_nextId, "epub", request.ContentData);
                return (HttpStatusCode.OK, new { book_id = _nextId, id = "1" }.ToJson());
            }

            if (url.Contains("/cdb/delete-books/"))
            {
                foreach (var path in _calibre[id].Values) File.Delete(path);
                _calibre.Remove(id);
                return (HttpStatusCode.OK, "{}");
            }

            if (url.Contains("/cdb/set-fields/"))
            {
                var changes = (JObject)JObject.Parse(Encoding.UTF8.GetString(request.ContentData))["changes"];
                if (changes["title"] != null)
                {
                    if (_metadataFailure == "server-error") return (HttpStatusCode.InternalServerError, "");
                    if (_metadataFailure == "unconfirmed") return (HttpStatusCode.OK, "");
                    _metadataWrites.Add(changes);
                }
                else
                {
                    // Calibre writes every field it is sent, so any other field would overwrite the book's own.
                    Assert.That(changes.Properties().Select(x => x.Name), Is.SubsetOf(new[] { "added_formats", "removed_formats" }));
                }

                foreach (var format in changes["removed_formats"] as JArray ?? new JArray())
                {
                    var key = ((string)format).ToLowerInvariant();
                    if (_calibre[id].Remove(key, out var removed)) File.Delete(removed);
                }

                foreach (var format in changes["added_formats"] as JArray ?? new JArray())
                {
                    Store(id, ((string)format["ext"]).TrimStart('.'), Convert.FromBase64String((string)format["data_url"]));
                }

                return (HttpStatusCode.OK, "{\"" + id + "\":" + BookJson(id) + "}");
            }

            if (url.Contains("/ajax/book/")) return _calibre.ContainsKey(id) ? (HttpStatusCode.OK, BookJson(id)) : (HttpStatusCode.NotFound, "No book with id: " + id);

            throw new AssertionException("Unexpected Calibre request " + url);
        }

        private BookFileMovingService CreateService()
        {
            var logger = LogManager.GetCurrentClassLogger();
            var http = Proxy<IHttpClient>((m, a) =>
            {
                var request = (HttpRequest)a[0];
                var answer = Answer(request);
                var response = new HttpResponse(request, new HttpHeader { ContentType = "application/json" }, answer.Content, answer.Status);
                if (m.IsGenericMethod && response.HasHttpError) throw new HttpException(response);
                return m.IsGenericMethod ? Activator.CreateInstance(m.ReturnType, response) : response;
            });
            var watcher = Proxy<IRootFolderWatchingService>((m, a) => null);
            var calibre = new CalibreProxy(
                http,
                Proxy<IMapCoversToLocal>((m, a) => (Ready: false, Data: (byte[])null)),
                Proxy<IRemotePathMappingService>((m, a) => a[1]),
                watcher,
                Proxy<IMediaFileService>((m, a) => null),
                Proxy<IConfigService>((m, a) => false),
                new CacheManager(),
                Proxy<IFileMutationSafetyService>((m, a) => false),
                new CalibreLibraryGate(new HttpServiceHealth(logger)),
                logger);

            return new BookFileMovingService(null, null, null, null, null, null, null,
                Chaptarr.Core.Test.Common.RealDiskProvider.Create(logger), null, watcher, null, null, null, logger,
                Proxy<IRootFolderService>((m, a) => _root), calibre);
        }

        private (BookFile File, LocalBook Local) CreateImport(int calibreId = 0)
        {
            var author = new Author { Name = "Frank Herbert", EbookRootFolderPath = _library };
            var book = new Book { Id = 1, Title = "Dune", Genres = new List<string> { "science-fiction" } };
            var edition = new Edition { Id = 1, BookId = 1, Title = "Dune", Language = "en", Book = book };
            return (new BookFile { Path = _download, CalibreId = calibreId, Quality = new QualityModel(Quality.EPUB), EditionId = 1 },
                new LocalBook { Path = _download, Author = author, Book = book, Edition = edition });
        }

        [Test]
        public void new_ebook_is_stored_once_in_calibre_with_its_tags()
        {
            var (file, local) = CreateImport();
            var service = CreateService();

            var result = service.MoveBookFile(file, local);
            service.CompleteCalibreImport(local);

            Assert.That(_calibre.Keys, Is.EqualTo(new[] { 12 }));
            Assert.That(result.CalibreId, Is.EqualTo(12));
            Assert.That(result.Path, Is.EqualTo(_calibre[12]["epub"]));
            Assert.That(result.Size, Is.EqualTo(new FileInfo(result.Path).Length));
            Assert.That(File.ReadAllText(result.Path), Is.EqualTo("new epub"));
            Assert.That(File.Exists(_download), Is.False);
            Assert.That(_metadataWrites.Single()["tags"].Values<string>(), Is.EqualTo(new[] { "Science Fiction" }));
        }

        [Test]
        public void upgrade_tracks_the_new_format_keeps_calibre_tags_and_drops_only_the_replaced_format()
        {
            // The old format is older, so the "original format" rule would pick it.
            Store(ExistingId, "mobi", Encoding.UTF8.GetBytes("old mobi"), new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));
            Store(ExistingId, "pdf", Encoding.UTF8.GetBytes("unrelated pdf"), new DateTime(2021, 1, 1, 0, 0, 0, DateTimeKind.Utc));
            var replaced = new BookFile { Path = _calibre[ExistingId]["mobi"], CalibreId = ExistingId };
            var (file, local) = CreateImport(ExistingId);
            var service = CreateService();

            var result = service.MoveBookFile(file, local);
            service.RemoveReplacedCalibreFormat(replaced, result);

            Assert.That(_calibre.Keys, Is.EqualTo(new[] { ExistingId }), "An upgrade must not create a second Calibre book");
            Assert.That(_calibre[ExistingId].Keys, Is.EquivalentTo(new[] { "epub", "pdf" }));
            Assert.That(result.Path, Is.EqualTo(_calibre[ExistingId]["epub"]));
            Assert.That(_metadataWrites.Single()["tags"], Is.Null, "Set Calibre Tags Once must leave Calibre's tags alone");
        }

        [TestCase(true)]
        [TestCase(false)]
        public void upgrade_keeps_a_format_calibre_converted_again_and_drops_a_stale_one(bool convertedAgain)
        {
            _root.CalibreSettings.OutputFormat = "azw3";
            Store(ExistingId, "epub", Encoding.UTF8.GetBytes("new epub"));
            Store(ExistingId, "azw3", Encoding.UTF8.GetBytes("converted from the new epub"));
            var replaced = new BookFile { Path = _calibre[ExistingId]["azw3"], CalibreId = ExistingId };
            if (!convertedAgain) File.Delete(replaced.Path);

            CreateService().RemoveReplacedCalibreFormat(replaced, new BookFile { Path = _calibre[ExistingId]["epub"], CalibreId = ExistingId });

            Assert.That(_calibre[ExistingId].Keys, Is.EquivalentTo(convertedAgain ? new[] { "epub", "azw3" } : new[] { "epub" }));
        }

        [TestCase("server-error")]
        [TestCase("unconfirmed")]
        public void failed_metadata_write_removes_the_new_calibre_book_and_keeps_the_download(string failure)
        {
            _metadataFailure = failure;
            var (file, local) = CreateImport();

            Assert.Catch(() => CreateService().MoveBookFile(file, local));

            Assert.That(_calibre, Is.Empty, "A retry would otherwise add a duplicate");
            Assert.That(File.ReadAllText(_download), Is.EqualTo("new epub"));
            Assert.That((file.CalibreId, file.Path), Is.EqualTo((0, _download)));
        }

        [TestCase("server-error")]
        [TestCase("unconfirmed")]
        public void failed_upgrade_removes_only_the_format_it_added(string failure)
        {
            Store(ExistingId, "mobi", Encoding.UTF8.GetBytes("old mobi"));
            _metadataFailure = failure;
            var (file, local) = CreateImport(ExistingId);

            Assert.Catch(() => CreateService().MoveBookFile(file, local));

            Assert.That(_calibre[ExistingId].Keys, Is.EqualTo(new[] { "mobi" }));
            Assert.That(File.ReadAllText(_calibre[ExistingId]["mobi"]), Is.EqualTo("old mobi"));
            Assert.That(File.Exists(_download), Is.True);
        }

        [Test]
        public void failed_upgrade_puts_back_a_format_calibre_already_had()
        {
            Store(ExistingId, "mobi", Encoding.UTF8.GetBytes("tracked mobi"));
            Store(ExistingId, "epub", Encoding.UTF8.GetBytes("epub added in calibre"));
            _root.CalibreSettings.OutputFormat = "azw3";
            _metadataFailure = "server-error";
            var (file, local) = CreateImport(ExistingId);

            Assert.Catch(() => CreateService().MoveBookFile(file, local));

            Assert.That(_calibre[ExistingId].Keys, Is.EquivalentTo(new[] { "mobi", "epub" }));
            Assert.That(File.ReadAllText(_calibre[ExistingId]["epub"]), Is.EqualTo("epub added in calibre"));
            Assert.That(Directory.GetFiles(_library), Is.Empty, "The backup is removed once it is back in Calibre");
        }

        [Test]
        public void upgrade_of_a_book_deleted_in_calibre_adds_it_again()
        {
            var (file, local) = CreateImport(ExistingId);

            var result = CreateService().MoveBookFile(file, local);

            Assert.That(_calibre.Keys, Is.EqualTo(new[] { 12 }));
            Assert.That((result.CalibreId, result.Path), Is.EqualTo((12, _calibre[12]["epub"])));
            Assert.That(local.CalibreImport.CreatedBook, Is.True);
        }

        [Test]
        public void upgrade_keeps_a_converted_format_after_calibre_renamed_the_folder()
        {
            _root.CalibreSettings.OutputFormat = "azw3";
            Store(ExistingId, "epub", Encoding.UTF8.GetBytes("new epub"));
            Store(ExistingId, "azw3", Encoding.UTF8.GetBytes("converted from the new epub"));
            var replaced = new BookFile { Path = Path.Combine(_library, "Frank Herbert", "Old Title (40)", "Old Title.azw3"), CalibreId = ExistingId };

            CreateService().RemoveReplacedCalibreFormat(replaced, new BookFile { Path = _calibre[ExistingId]["epub"], CalibreId = ExistingId });

            Assert.That(_calibre[ExistingId].Keys, Is.EquivalentTo(new[] { "epub", "azw3" }));
        }

        [Test]
        public void old_file_goes_back_through_calibre_as_its_own_format()
        {
            Store(ExistingId, "epub", Encoding.UTF8.GetBytes("other format"));
            var backup = Path.Combine(_library, "Old Title.mobi.chaptarr-upgrade~1");
            File.WriteAllText(backup, "old mobi");
            var file = new BookFile { Path = Path.Combine(_library, "Frank Herbert", "Old Title (40)", "Old Title.mobi"), CalibreId = ExistingId };

            var path = CreateService().RestoreCalibreFormat(file, backup);

            Assert.That(path, Is.EqualTo(_calibre[ExistingId]["mobi"]));
            Assert.That(File.ReadAllText(path), Is.EqualTo("old mobi"));
            Assert.That(File.Exists(backup), Is.False);
        }

        [Test]
        public void replaced_file_in_another_library_is_not_taken_for_the_same_book()
        {
            // Both libraries use id 40, but only the old one is this root folder.
            Store(ExistingId, "epub", Encoding.UTF8.GetBytes("old epub"));
            var replaced = new BookFile { Path = _calibre[ExistingId]["epub"], CalibreId = ExistingId };
            var elsewhere = new BookFile { Path = Path.Combine(_directory, "other", "Dune.epub"), CalibreId = ExistingId };

            CreateService().RemoveReplacedCalibreFormat(replaced, elsewhere);

            Assert.That(_calibre[ExistingId].Keys, Is.Empty);
        }

        [Test]
        public void failed_database_commit_keeps_the_download_and_removes_the_calibre_book()
        {
            var (file, local) = CreateImport();
            var service = CreateService();
            service.MoveBookFile(file, local);

            Assert.That(service.RollbackCalibreImport(local), Is.True);

            Assert.That(_calibre, Is.Empty);
            Assert.That(File.ReadAllText(_download), Is.EqualTo("new epub"));
        }
    }
}
