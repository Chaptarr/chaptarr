using System;
using System.Collections.Generic;
using System.IO;
using NLog;
using NUnit.Framework;
using NzbDrone.Common.Disk;
using NzbDrone.Core.Books;
using NzbDrone.Core.Books.Calibre;
using NzbDrone.Core.Configuration;
using NzbDrone.Core.MediaFiles;
using NzbDrone.Core.Messaging.Events;
using NzbDrone.Core.Organizer;
using NzbDrone.Core.Parser.Model;
using NzbDrone.Core.Qualities;
using NzbDrone.Core.RootFolders;
using static Chaptarr.Core.Test.Common.InterfaceProxy;

namespace Chaptarr.Core.Test.MediaFiles
{
    [TestFixture]
    public class CalibreImportRoutingFixture
    {
        private string _directory;
        private string _libraryPath;
        private string _downloadPath;
        private string _calibreFilePath;
        private RootFolder _calibreRoot;
        private List<string> _calibreCalls;
        private List<string> _deletedFiles;
        private bool _failAfterAdd;
        private int _deletedCalibreBook;
        private List<string> _removedFormats;

        [SetUp]
        public void SetUp()
        {
            _directory = Directory.CreateTempSubdirectory("chaptarr-calibre-import-").FullName;
            _libraryPath = Path.Combine(_directory, "calibre");
            _downloadPath = Path.Combine(_directory, "downloads", "Dune.epub");
            _calibreFilePath = Path.Combine(_libraryPath, "Frank Herbert", "Dune (12)", "Dune - Frank Herbert.epub");

            Directory.CreateDirectory(Path.GetDirectoryName(_downloadPath));
            Directory.CreateDirectory(Path.GetDirectoryName(_calibreFilePath));
            File.WriteAllText(_downloadPath, "epub");

            _calibreRoot = new RootFolder
            {
                Path = _libraryPath,
                FolderType = FolderType.Ebook,
                IsCalibreLibrary = true,
                CalibreSettings = new CalibreSettings { Host = "localhost", Port = 8080, Library = "Calibre_Library" }
            };

            _calibreCalls = new List<string>();
            _deletedFiles = new List<string>();
            _failAfterAdd = false;
            _deletedCalibreBook = 0;
            _removedFormats = new List<string>();
        }

        [TearDown]
        public void TearDown()
        {
            Directory.Delete(_directory, true);
        }

        private ICalibreProxy CreateCalibre()
        {
            return Proxy<ICalibreProxy>((m, a) =>
            {
                _calibreCalls.Add(m.Name);
                switch (m.Name)
                {
                    case nameof(ICalibreProxy.AddAndConvert):
                        var file = (BookFile)a[0];
                        Assert.That(File.Exists(file.Path), "Calibre must receive the source file before it is removed");
                        File.WriteAllText(_calibreFilePath, "epub");
                        file.CalibreId = 12;
                        if (_failAfterAdd)
                        {
                            throw new CalibreException("set-fields failed");
                        }

                        file.Path = _calibreFilePath;
                        return file;
                    case nameof(ICalibreProxy.DeleteBook):
                        _deletedCalibreBook = ((BookFile)a[0]).CalibreId;
                        return null;
                    case nameof(ICalibreProxy.AddFormat):
                        return null;
                    case nameof(ICalibreProxy.RemoveFormats):
                        _removedFormats.AddRange((IEnumerable<string>)a[1]);
                        return null;
                    case nameof(ICalibreProxy.GetBook):
                        return new CalibreBook
                        {
                            Id = 12,
                            Formats = new Dictionary<string, CalibreBookFormat>
                            {
                                { "epub", new CalibreBookFormat { Path = _calibreFilePath } }
                            }
                        };
                    default:
                        throw new AssertionException($"Unexpected Calibre call {m.Name}");
                }
            });
        }

        private BookFileMovingService CreateService(ICalibreProxy calibre)
        {
            object Throw(System.Reflection.MethodInfo m, object[] a) => throw new AssertionException($"Unexpected call {m.DeclaringType?.Name}.{m.Name}");

            var diskProvider = Proxy<IDiskProvider>((m, a) => m.Name switch
            {
                nameof(IDiskProvider.FileExists) => File.Exists((string)a[0]),
                nameof(IDiskProvider.GetFileSize) => new FileInfo((string)a[0]).Length,
                nameof(IDiskProvider.DeleteFile) => Delete((string)a[0]),
                nameof(IDiskProvider.CopyFile) => Copy((string)a[0], (string)a[1]),
                _ => throw new AssertionException($"Calibre imports must not touch the disk directly: {m.Name}")
            });

            return new BookFileMovingService(
                Proxy<IEditionService>(Throw),
                Proxy<IUpdateBookFileService>(Throw),
                Proxy<IBuildFileNames>(Throw),
                Proxy<IBuildAuthorPaths>(Throw),
                Proxy<INamingConfigService>(Throw),
                Proxy<IEbookColocationPlanner>(Throw),
                Proxy<IDiskTransferService>((m, a) => throw new AssertionException("Calibre imports must not use the disk transfer service")),
                diskProvider,
                Proxy<IRecycleBinProvider>(Throw),
                Proxy<IRootFolderWatchingService>((m, a) => null),
                Proxy<IMediaFileAttributeService>(Throw),
                Proxy<IEventAggregator>(Throw),
                Proxy<IConfigService>(Throw),
                LogManager.GetCurrentClassLogger(),
                rootFolderService: Proxy<IRootFolderService>((m, a) => m.Name == nameof(IRootFolderService.GetBestRootFolder) ? _calibreRoot : throw new AssertionException(m.Name)),
                calibre: calibre);
        }

        private static object Copy(string source, string destination)
        {
            File.Copy(source, destination);
            return null;
        }

        private object Delete(string path)
        {
            _deletedFiles.Add(path);
            File.Delete(path);
            return null;
        }

        private (BookFile File, LocalBook LocalBook) CreateImport()
        {
            var author = new Author { EbookRootFolderPath = _libraryPath };
            var book = new Book { Id = 1, Title = "Dune" };
            var edition = new Edition { Id = 1, BookId = 1, Title = "Dune", Book = book };
            var bookFile = new BookFile { Path = _downloadPath, Quality = new QualityModel(Quality.EPUB), EditionId = 1 };
            var localBook = new LocalBook { Path = _downloadPath, Author = author, Book = book, Edition = edition };

            return (bookFile, localBook);
        }

        [Test]
        public void move_should_add_ebook_to_calibre_and_remove_the_download_once_committed()
        {
            var (bookFile, localBook) = CreateImport();
            var service = CreateService(CreateCalibre());

            var result = service.MoveBookFile(bookFile, localBook);
            Assert.That(File.Exists(_downloadPath), Is.True, "The download is the only safe copy until the database commit");
            service.CompleteCalibreImport(localBook);

            Assert.That(_calibreCalls, Does.Contain(nameof(ICalibreProxy.AddAndConvert)));
            Assert.That(result.Path, Is.EqualTo(_calibreFilePath));
            Assert.That(result.CalibreId, Is.EqualTo(12));
            Assert.That(result.Edition, Is.SameAs(localBook.Edition), "SetFields needs the edition context");
            Assert.That(result.Author, Is.SameAs(localBook.Author), "SetFields needs the author context");
            Assert.That(_deletedFiles, Is.EquivalentTo(new[] { _downloadPath }));
            Assert.That(File.Exists(_downloadPath), Is.False);
        }

        [Test]
        public void copy_should_add_ebook_to_calibre_and_keep_the_download()
        {
            var (bookFile, localBook) = CreateImport();

            var service = CreateService(CreateCalibre());

            var result = service.CopyBookFile(bookFile, localBook);
            service.CompleteCalibreImport(localBook);

            Assert.That(result.Path, Is.EqualTo(_calibreFilePath));
            Assert.That(_deletedFiles, Is.Empty);
            Assert.That(File.Exists(_downloadPath), Is.True);
        }

        [Test]
        public void should_not_upload_a_file_calibre_already_tracks()
        {
            var (bookFile, localBook) = CreateImport();
            File.WriteAllText(_calibreFilePath, "epub");
            bookFile.Path = _calibreFilePath;
            bookFile.CalibreId = 12;

            var result = CreateService(CreateCalibre()).MoveBookFile(bookFile, localBook);

            Assert.That(result.Path, Is.EqualTo(_calibreFilePath));
            Assert.That(_calibreCalls, Is.Empty);
            Assert.That(_deletedFiles, Is.Empty);
        }

        [Test]
        public void should_fail_when_calibre_root_has_no_connection_settings()
        {
            var (bookFile, localBook) = CreateImport();
            _calibreRoot.CalibreSettings = null;

            Assert.Throws<CalibreException>(() => CreateService(CreateCalibre()).MoveBookFile(bookFile, localBook));
            Assert.That(File.Exists(_downloadPath), Is.True);
        }

        [Test]
        public void failure_after_calibre_created_the_book_removes_it_and_keeps_the_download()
        {
            var (bookFile, localBook) = CreateImport();
            _failAfterAdd = true;

            Assert.Throws<CalibreException>(() => CreateService(CreateCalibre()).MoveBookFile(bookFile, localBook));

            Assert.That(_deletedCalibreBook, Is.EqualTo(12), "The half-added Calibre book must be removed so a retry does not duplicate it");
            Assert.That(bookFile.CalibreId, Is.Zero);
            Assert.That(bookFile.Path, Is.EqualTo(_downloadPath));
            Assert.That(File.Exists(_downloadPath), Is.True);
            Assert.That(localBook.CalibreImport, Is.Null);
        }

        [Test]
        public void failure_adding_a_format_calibre_already_had_does_not_remove_it()
        {
            var (bookFile, localBook) = CreateImport();
            bookFile.CalibreId = 12;
            _failAfterAdd = true;

            Assert.Throws<CalibreException>(() => CreateService(CreateCalibre()).MoveBookFile(bookFile, localBook));

            Assert.That(_deletedCalibreBook, Is.Zero, "An existing Calibre book is never deleted");
            Assert.That(_removedFormats, Is.Empty, "The format existed before the import and was replaced in place");
            Assert.That(bookFile.CalibreId, Is.EqualTo(12));
        }

        [Test]
        public void rollback_after_a_failed_commit_keeps_the_download_and_removes_the_new_calibre_book()
        {
            var (bookFile, localBook) = CreateImport();
            var service = CreateService(CreateCalibre());
            service.MoveBookFile(bookFile, localBook);

            Assert.That(service.RollbackCalibreImport(localBook), Is.True);

            Assert.That(File.ReadAllText(_downloadPath), Is.EqualTo("epub"));
            Assert.That(_deletedCalibreBook, Is.EqualTo(12));
            Assert.That(localBook.CalibreImport, Is.Null);
            Assert.That(service.RollbackCalibreImport(localBook), Is.False, "Rollback runs once");
        }

        [Test]
        public void organize_should_skip_calibre_files()
        {
            var (bookFile, localBook) = CreateImport();
            bookFile.Path = _calibreFilePath;
            bookFile.CalibreId = 12;
            bookFile.Edition = localBook.Edition;

            var plan = CreateService(CreateCalibre()).GetOrganizeDestination(bookFile, localBook.Author, moveToCanonicalAuthorFolder: true);

            Assert.That(plan.CanOrganize, Is.False);
            Assert.That(_calibreCalls, Is.Empty);
        }
    }
}
