using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Chaptarr.Core.Test.Common;
using NLog;
using NUnit.Framework;
using NzbDrone.Common.Cache;
using NzbDrone.Common.Disk;
using NzbDrone.Common.Extensions;
using NzbDrone.Common.Http;
using NzbDrone.Common.Serializer;
using NzbDrone.Core.Books.Calibre;
using NzbDrone.Core.Datastore.Events;
using NzbDrone.Core.Http;
using NzbDrone.Core.MediaFiles;
using NzbDrone.Core.MediaFiles.Commands;
using NzbDrone.Core.Messaging.Commands;
using NzbDrone.Core.Messaging.Events;
using NzbDrone.Core.Parser.Model;
using NzbDrone.Core.Qualities;
using NzbDrone.Core.RemotePathMappings;
using NzbDrone.Core.RootFolders;
using static Chaptarr.Core.Test.Common.InterfaceProxy;

namespace Chaptarr.Core.Test.RootFolders
{
    // Changes the Calibre settings of a saved root folder, against a real database.
    [TestFixture]
    [NonParallelizable]
    public class CalibreRootFolderUpdateFixture
    {
        private static readonly string LibraryPath = @"C:\calibre".AsOsAgnostic();

        private static void SetCalibre(RootFolder root, bool calibre, string library, string host)
        {
            root.IsCalibreLibrary = calibre;
            root.CalibreSettings = calibre ? new CalibreSettings { Host = host, Library = library } : null;
        }

        private static (int Inside, int Outside, List<Command> Pushed) Change(bool postgres, bool before, bool after, string library = "books", string host = "localhost", bool diskFails = false, bool remove = false)
        {
            (int, int, List<Command>) result = default;
            DualDatabaseFixture.Run(postgres, database =>
            {
                var events = Proxy<IEventAggregator>((_, _) => null);
                var roots = new RootFolderRepository(database, events);
                var files = new MediaFileRepository(database, events);
                var root = new RootFolder { Name = "Books", Path = LibraryPath, FolderType = FolderType.Ebook };
                SetCalibre(root, before, "books", "localhost");
                roots.Insert(root);
                BookFile File(string path) => files.Insert(new BookFile
                {
                    Path = path.AsOsAgnostic(), CalibreId = 12, Size = 1, Modified = DateTime.UtcNow, DateAdded = DateTime.UtcNow,
                    Quality = new QualityModel(), MediaInfo = new MediaInfoModel(), MediaType = "ebook"
                });
                var inside = File(@"C:\calibre\Test Writer\Sample Book (12)\Sample.epub");
                var outside = File(@"C:\calibre two\Test Writer\Sample Book (12)\Sample.epub");

                var pushed = new List<Command>();
                var service = new RootFolderService(roots, null,
                    Proxy<IDiskProvider>((m, _) => m.Name switch
                    {
                        nameof(IDiskProvider.GetAvailableSpace) => diskFails ? throw new IOException("Disk went away") : 1000L,
                        nameof(IDiskProvider.GetTotalSize) => 1000L,
                        _ => true
                    }),
                    Proxy<IManageCommandQueue>((_, a) =>
                    {
                        pushed.Add((Command)a[0]);
                        return null;
                    }),
                    LogManager.GetCurrentClassLogger());

                if (remove)
                {
                    service.Remove(root.Id);
                    result = (files.Get(inside.Id).CalibreId, files.Get(outside.Id).CalibreId, pushed);
                    return;
                }

                var changed = roots.Get(root.Id);
                SetCalibre(changed, after, library, host);
                if (diskFails) Assert.Catch(() => service.Update(changed));
                else service.Update(changed);

                Assert.That(roots.Get(root.Id).IsCalibreLibrary, Is.EqualTo(after));
                Assert.That(roots.Get(root.Id).CalibreSettings?.Library, Is.EqualTo(after ? library : null));
                result = (files.Get(inside.Id).CalibreId, files.Get(outside.Id).CalibreId, pushed);
            });
            return result;
        }

        [Test]
        public void turning_calibre_on_clears_ids_from_a_removed_library_and_rescans()
        {
            var result = Change(false, before: false, after: true);
            Assert.That((result.Inside, result.Outside), Is.EqualTo((0, 12)));
            Assert.That(((RescanFoldersCommand)result.Pushed.Single()).Folders, Is.EqualTo(new[] { LibraryPath }));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void turning_calibre_off_clears_only_this_folders_ids(bool postgres)
        {
            var result = Change(postgres, before: true, after: false);
            Assert.That((result.Inside, result.Outside), Is.EqualTo((0, 12)));
            Assert.That(result.Pushed, Is.Empty);
        }

        [TestCase(false, "other", "localhost")]
        [TestCase(true, "other", "localhost")]
        [TestCase(false, "books", "calibre.local")]
        public void another_library_or_server_clears_the_ids_with_the_change_and_rescans(bool postgres, string library, string host)
        {
            var result = Change(postgres, before: true, after: true, library, host);
            Assert.That((result.Inside, result.Outside), Is.EqualTo((0, 12)));
            Assert.That(result.Pushed.Single(), Is.TypeOf<RescanFoldersCommand>());
        }

        [Test]
        public void removing_a_calibre_root_folder_clears_ids_of_files_a_parent_keeps()
        {
            var version = CalibreLibraryLock.Shared.Version;
            var result = Change(false, before: true, after: true, remove: true);
            Assert.That((result.Inside, result.Outside), Is.EqualTo((0, 12)));
            Assert.That(CalibreLibraryLock.Shared.Version, Is.EqualTo(version + 1), "Imports that are still queued must notice");
        }

        [Test]
        public void unchanged_library_keeps_its_ids()
        {
            var result = Change(false, before: true, after: true);
            Assert.That(result.Inside, Is.EqualTo(12));
            Assert.That(result.Pushed, Is.Empty);
        }

        [Test]
        public void failed_disk_details_do_not_skip_the_rescan()
        {
            var result = Change(false, before: true, after: true, library: "other", diskFails: true);
            Assert.That(result.Inside, Is.Zero);
            Assert.That(result.Pushed.Single(), Is.TypeOf<RescanFoldersCommand>());
        }

        [Test]
        public void library_change_waits_for_a_running_import()
        {
            var libraryLock = new CalibreLibraryLock();
            var finished = false;
            using var importing = new ManualResetEventSlim();
            var import = Task.Run(() =>
            {
                using var outer = libraryLock.BeginUse();
                using (libraryLock.BeginUse())
                {
                    // An import started by another on the same thread must not release it.
                }

                importing.Set();
                Thread.Sleep(300);
                finished = true;
            });
            importing.Wait();

            using (var change = libraryLock.TryBeginLibraryChange(TimeSpan.FromSeconds(30)))
            {
                Assert.That(change, Is.Not.Null);
                Assert.That(finished, Is.True);
            }

            import.Wait();
        }

        [Test]
        public void library_change_gives_up_and_lets_imports_continue()
        {
            var libraryLock = new CalibreLibraryLock();
            using var importing = new ManualResetEventSlim();
            using var finish = new ManualResetEventSlim();
            var import = Task.Run(() =>
            {
                using var use = libraryLock.BeginUse();
                importing.Set();
                finish.Wait();
            });
            importing.Wait();

            Assert.That(libraryLock.TryBeginLibraryChange(TimeSpan.FromMilliseconds(50)), Is.Null);
            Assert.That(Task.Run(() => libraryLock.BeginUse()).Wait(5000), Is.True, "A refused change must not block imports");

            finish.Set();
            import.Wait();
        }

        [Test]
        public void library_change_can_use_the_library_itself()
        {
            var libraryLock = new CalibreLibraryLock();
            var finished = Task.Run(() =>
            {
                using var change = libraryLock.TryBeginLibraryChange(TimeSpan.Zero);
                using var use = libraryLock.BeginUse();
            });

            Assert.That(finished.Wait(5000), Is.True, "An event handler of the change must not wait for the change");
        }

        [TestCase(0, 1)]
        [TestCase(-1, 0)]
        public void catalog_read_for_another_library_version_is_not_cached(int versionOffset, int cached)
        {
            var cache = new CacheManager();
            var http = Proxy<IHttpClient>((_, args) =>
            {
                var request = (HttpRequest)args[0];
                if (request.Url.ToString().Contains("ajax/category"))
                {
                    return new HttpResponse<CalibreCategory>(new HttpResponse(request, new HttpHeader(), new CalibreCategory { TotalNum = 1, BookIds = new List<int> { 12 } }.ToJson()));
                }

                var books = new Dictionary<int, CalibreBook> { [12] = new() { Id = 12, Formats = new() { ["epub"] = new CalibreBookFormat { Path = "/library/Sample.epub" } } } };
                return new HttpResponse<Dictionary<int, CalibreBook>>(new HttpResponse(request, new HttpHeader(), books.ToJson()));
            });
            var logger = LogManager.GetCurrentClassLogger();
            var proxy = new CalibreProxy(http, null, Proxy<IRemotePathMappingService>((_, args) => args[1]), null, null, null, cache, null,
                new CalibreLibraryGate(new HttpServiceHealth(logger)), logger);

            var paths = proxy.GetAllBookFilePaths(new CalibreSettings { Host = "localhost", Library = "books" }, CalibreLibraryLock.Shared.Version + versionOffset);

            Assert.That(paths, Has.Count.EqualTo(1));
            Assert.That(cache.GetCache<CalibreBook>(typeof(CalibreProxy)).Count, Is.EqualTo(cached));
        }

        [Test]
        public void version_changes_only_with_a_completed_library_change()
        {
            var libraryLock = new CalibreLibraryLock();
            using (libraryLock.BeginUse())
            {
                Assert.That(Task.Run(() => libraryLock.TryBeginLibraryChange(TimeSpan.FromMilliseconds(50))).Result, Is.Null);
            }

            Assert.That(libraryLock.Version, Is.Zero);
            libraryLock.TryBeginLibraryChange(TimeSpan.Zero).Dispose();
            Assert.That(libraryLock.Version, Is.EqualTo(1));
        }

        [Test]
        public void saves_compare_with_the_stored_library_one_at_a_time()
        {
            var steps = new List<string>();
            var service = new RootFolderService(
                Proxy<IRootFolderRepository>((m, _) =>
                {
                    lock (steps) steps.Add(m.Name);
                    if (m.Name != nameof(IRootFolderRepository.Get)) return null;
                    Thread.Sleep(200);
                    var stored = new RootFolder { Id = 1, Path = LibraryPath };
                    SetCalibre(stored, true, "books", "localhost");
                    return stored;
                }),
                null, Proxy<IDiskProvider>((m, _) => m.ReturnType == typeof(bool) ? true : 1000L), null, LogManager.GetCurrentClassLogger());

            Task Save() => Task.Run(() =>
            {
                var root = new RootFolder { Id = 1, Path = LibraryPath };
                SetCalibre(root, true, "books", "localhost");
                service.Update(root);
            });
            Task.WaitAll(Save(), Save());

            var saves = steps.Where(step => step is nameof(IRootFolderRepository.Get) or nameof(IRootFolderRepository.Update));
            Assert.That(saves, Is.EqualTo(new[] { "Get", "Update", "Get", "Update" }));
        }

        [Test]
        public void refused_library_change_saves_nothing()
        {
            var service = new RootFolderService(
                Proxy<IRootFolderRepository>((m, _) => m.Name == nameof(IRootFolderRepository.Get)
                    ? new RootFolder { Id = 1, Path = LibraryPath }
                    : throw new AssertionException(m.Name)),
                null, Proxy<IDiskProvider>((_, _) => true), null, LogManager.GetCurrentClassLogger())
            {
                LibraryChangeTimeout = TimeSpan.FromMilliseconds(50)
            };
            var root = new RootFolder { Id = 1, Path = LibraryPath };
            SetCalibre(root, true, "books", "localhost");

            using (CalibreLibraryLock.Shared.BeginUse())
            {
                Assert.Throws<FluentValidation.ValidationException>(() => Task.Run(() => service.Update(root)).GetAwaiter().GetResult());
            }
        }

        [Test]
        public void library_is_added_and_removed_only_between_uses()
        {
            var service = new RootFolderService(
                Proxy<IRootFolderRepository>((m, _) => m.Name switch
                {
                    nameof(IRootFolderRepository.Get) => new RootFolder { Id = 1, Path = LibraryPath, IsCalibreLibrary = true },
                    nameof(IRootFolderRepository.All) => new List<RootFolder>(),
                    _ => throw new AssertionException(m.Name)
                }),
                null, Proxy<IDiskProvider>((_, _) => true), null, LogManager.GetCurrentClassLogger())
            {
                LibraryChangeTimeout = TimeSpan.FromMilliseconds(50)
            };
            var added = new RootFolder { Path = LibraryPath, FolderType = FolderType.Ebook };
            SetCalibre(added, true, "books", "localhost");

            using (CalibreLibraryLock.Shared.BeginUse())
            {
                Assert.Throws<FluentValidation.ValidationException>(() => Task.Run(() => service.Add(added)).GetAwaiter().GetResult());
                Assert.Throws<FluentValidation.ValidationException>(() => Task.Run(() => service.Remove(1)).GetAwaiter().GetResult());
            }
        }

        [Test]
        public void changed_root_folder_forgets_cached_ids()
        {
            var cache = new CacheManager();
            var books = cache.GetCache<CalibreBook>(typeof(CalibreProxy));
            books.Set("Sample.epub", new CalibreBook { Id = 12 });
            var proxy = new CalibreProxy(null, null, null, null, null, null, cache, null, null, LogManager.GetCurrentClassLogger());

            proxy.Handle(new ModelEvent<RootFolder>(new RootFolder(), ModelAction.Updated));

            Assert.That(books.Count, Is.Zero, "The next scan would bring the old ids back");
        }
    }
}
