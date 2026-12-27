using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Chaptarr.Core.Test.Common;
using NLog;
using NUnit.Framework;
using NzbDrone.Core.Books;
using NzbDrone.Core.Books.Calibre;
using NzbDrone.Core.Datastore;
using NzbDrone.Core.MediaFiles;
using NzbDrone.Core.MediaFiles.BookImport;
using NzbDrone.Core.Messaging.Commands;
using NzbDrone.Core.Messaging.Events;
using NzbDrone.Core.Parser.Model;
using NzbDrone.Core.Qualities;
using NzbDrone.Core.RootFolders;
using static Chaptarr.Core.Test.Common.InterfaceProxy;

namespace Chaptarr.Core.Test.MediaFiles
{
    // Scans a real folder into a real database; only matching and the Calibre server are supplied.
    [TestFixture]
    [NonParallelizable]
    public class CalibreScanLinkFixture
    {
        // Set by a test that changes the root folder during a scan.
        private static RootFolder _current;

        [SetUp]
        public void SetUp() => _current = null;

        private static object Default(Type type) => type == typeof(void) || !type.IsValueType ? null : Activator.CreateInstance(type);

        private static void Set(object target, string name, object value) =>
            target.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance).SetValue(target, value);

        private static void Run(bool postgres, bool calibreLibrary, Action<string, Func<string, int, BookFile>, Func<Func<List<int>, List<CalibreBook>>, Dictionary<string, int>>> test)
        {
            DualDatabaseFixture.Run(postgres, database =>
            {
                var library = Directory.CreateTempSubdirectory("chaptarr-calibre-scan-").FullName;
                try
                {
                    var logger = LogManager.GetCurrentClassLogger();
                    var disk = RealDiskProvider.Create(logger);
                    var events = Proxy<IEventAggregator>((m, _) => Default(m.ReturnType));
                    var rows = new MediaFileRepository(database, events);
                    BookFile Track(string path, int calibreId) => rows.Insert(new BookFile
                    {
                        Path = path, CalibreId = calibreId, Size = new FileInfo(path).Length, Modified = File.GetLastWriteTimeUtc(path),
                        DateAdded = DateTime.UtcNow, Quality = new QualityModel(), MediaInfo = new MediaInfoModel(), MediaType = "ebook"
                    });

                    var queue = Proxy<IIngestQueueRepository>((m, a) =>
                    {
                        if (m.Name == nameof(IIngestQueueRepository.InsertBatch))
                        {
                            foreach (var item in (List<IngestQueueItem>)a[0])
                            {
                                if (rows.GetFileWithPath(item.Path) == null) Track(item.Path, 0);
                            }
                        }

                        return Default(m.ReturnType);
                    });
                    var media = new MediaFileService(rows, events, queue, disk, logger);
                    var stage = (ImportOrchestratorV2)RuntimeHelpers.GetUninitializedObject(typeof(ImportOrchestratorV2));
                    Set(stage, "_diskProvider", disk);
                    Set(stage, "_mediaFileRepository", rows);
                    Set(stage, "_ingestQueue", queue);
                    Set(stage, "_logger", logger);
                    var stageMethod = typeof(ImportOrchestratorV2).GetMethod("StageFilesAsync", BindingFlags.Instance | BindingFlags.NonPublic);
                    async Task<OrchestratorImportResult> Stage(object[] args)
                    {
                        var task = (Task)stageMethod.Invoke(stage, args);
                        await task;
                        var result = task.GetType().GetProperty("Result").GetValue(task);
                        return new OrchestratorImportResult
                        {
                            ScannedFilePaths = (List<string>)result.GetType().GetProperty("SeenFilePaths").GetValue(result),
                            CleanupSafe = (bool)result.GetType().GetProperty("CleanupSafe").GetValue(result)
                        };
                    }

                    var root = new RootFolder
                    {
                        Path = library, FolderType = FolderType.Ebook, IsCalibreLibrary = calibreLibrary,
                        CalibreSettings = new CalibreSettings { Host = "localhost", Library = "books" }
                    };

                    Dictionary<string, int> Scan(Func<List<int>, List<CalibreBook>> calibreBooks)
                    {
                        var unexpected = new List<string>();
                        var calibre = Proxy<ICalibreProxy>((m, a) =>
                        {
                            if (m.Name == nameof(ICalibreProxy.GetBooks)) return calibreBooks((List<int>)a[0]);
                            unexpected.Add(m.Name);
                            return null;
                        });
                        new DiskScanService(null, disk, calibre, media, null, queue, Proxy<IImportOrchestrator>((_, a) => Stage(a)),
                            Proxy<IAuthorService>((_, _) => new List<Author>()), Proxy<IRootFolderService>((_, _) => _current ?? root),
                            new MediaFileTableCleanupService(media, disk, logger), Proxy<IManageCommandQueue>((m, _) => Default(m.ReturnType)), events, logger)
                            .Scan(new List<string> { library }, FilterFilesType.Known);
                        Assert.That(unexpected, Is.Empty);
                        return rows.All().ToDictionary(x => Path.GetFileName(x.Path), x => x.CalibreId);
                    }

                    test(library, Track, Scan);
                }
                finally
                {
                    Directory.Delete(library, true);
                }
            });
        }

        private static string Write(string library, string folder, string name)
        {
            var path = Path.Combine(library, "Test Writer", folder, name);
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            File.WriteAllText(path, name);
            return path;
        }

        private static CalibreBook Book(int id, params string[] paths) => new()
        {
            Id = id,
            Formats = paths.ToDictionary(x => Path.GetExtension(x).TrimStart('.'), x => new CalibreBookFormat { Path = x })
        };

        [TestCase(false)]
        [TestCase(true)]
        public void copy_converted_by_calibre_gets_its_calibre_id_and_is_not_looked_up_again(bool postgres)
        {
            Run(postgres, true, (library, track, scan) =>
            {
                var epub = Write(library, "Sample Book (12)", "Sample.epub");
                track(epub, 12);
                var azw3 = Write(library, "Sample Book (12)", "Sample.azw3");
                var lookups = new List<int[]>();
                List<CalibreBook> Calibre(List<int> ids)
                {
                    lookups.Add(ids.ToArray());
                    return new List<CalibreBook> { Book(12, epub, azw3) };
                }

                Assert.That(scan(Calibre), Is.EquivalentTo(new Dictionary<string, int> { ["Sample.epub"] = 12, ["Sample.azw3"] = 12 }));
                scan(Calibre);
                Assert.That(lookups, Is.EqualTo(new[] { new[] { 12 } }), "Linked files must not be read from Calibre on every scan");
            });
        }

        [TestCase(false)]
        [TestCase(true)]
        public void id_from_a_folder_name_is_not_used_unless_calibre_confirms_the_file(bool postgres)
        {
            Run(postgres, true, (library, track, scan) =>
            {
                Write(library, "Sample Book (12)", "Sample.epub");
                Write(library, "No Id", "Stray.epub");
                var other = Path.Combine(library, "Someone Else", "Another Book (12)", "Another.epub");

                Assert.That(scan(_ => new List<CalibreBook> { Book(12, other) }).Values, Is.All.EqualTo(0),
                    "In another library the same id is another book");
            });
        }

        [Test]
        public void unavailable_calibre_leaves_the_scan_complete_and_the_next_one_links()
        {
            Run(false, true, (library, track, scan) =>
            {
                var epub = Write(library, "Sample Book (12)", "Sample.epub");

                Assert.That(scan(_ => throw new CalibreException("down")), Is.EqualTo(new Dictionary<string, int> { ["Sample.epub"] = 0 }));
                Assert.That(scan(_ => new List<CalibreBook> { Book(12, epub) }), Is.EqualTo(new Dictionary<string, int> { ["Sample.epub"] = 12 }));
            });
        }

        [Test]
        public void ids_from_the_previous_library_are_dropped_when_it_changes_during_the_lookup()
        {
            Run(false, true, (library, track, scan) =>
            {
                var epub = Write(library, "Sample Book (12)", "Sample.epub");

                Assert.That(scan(_ =>
                {
                    _current = new RootFolder { Path = library, IsCalibreLibrary = true, CalibreSettings = new CalibreSettings { Host = "localhost", Library = "other" } };
                    return new List<CalibreBook> { Book(12, epub) };
                }).Values, Is.All.EqualTo(0));
            });
        }

        [Test]
        public void ids_are_not_saved_while_the_library_is_changing()
        {
            Run(false, true, (library, track, scan) =>
            {
                var epub = Write(library, "Sample Book (12)", "Sample.epub");
                var changing = false;

                Assert.That(scan(_ =>
                {
                    // The change comes from another thread than the scan, as it does in the app.
                    var change = Task.Run(() => CalibreLibraryLock.Shared.TryBeginLibraryChange(TimeSpan.FromSeconds(5))).Result;
                    changing = change != null;
                    if (!changing) return new List<CalibreBook>();
                    Task.Run(async () =>
                    {
                        await Task.Delay(200);
                        _current = new RootFolder { Path = library, IsCalibreLibrary = true, CalibreSettings = new CalibreSettings { Host = "localhost", Library = "other" } };
                        change.Dispose();
                    });
                    return new List<CalibreBook> { Book(12, epub) };
                }).Values, Is.All.EqualTo(0));
                Assert.That(changing, Is.True, "The scan logs a failed lookup, so this is checked here");
            });
        }

        [Test]
        public void ordinary_root_folder_never_asks_calibre()
        {
            Run(false, false, (library, track, scan) =>
            {
                Write(library, "Sample Book (12)", "Sample.epub");

                var lookups = 0;
                Assert.That(scan(_ =>
                {
                    lookups++;
                    return new List<CalibreBook>();
                }).Values, Is.All.EqualTo(0));
                Assert.That(lookups, Is.Zero, "The scan logs a failed lookup, so a thrown assertion would be hidden");
            });
        }
    }
}
