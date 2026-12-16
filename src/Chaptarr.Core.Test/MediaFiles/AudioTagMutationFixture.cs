using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Chaptarr.Api.V1.Books;
using Chaptarr.Core.Test.Common;
using NLog;
using NLog.Config;
using NLog.Targets;
using NUnit.Framework;
using NzbDrone.Common.Disk;
using NzbDrone.Core.Books;
using NzbDrone.Core.Configuration;
using NzbDrone.Core.Localization;
using NzbDrone.Core.MediaFiles;
using NzbDrone.Core.MediaFiles.Commands;
using NzbDrone.Core.MediaFiles.Events;
using NzbDrone.Core.MediaFiles.TagExtraction;
using NzbDrone.Core.Messaging.Events;
using NzbDrone.Core.Parser.Model;
using static Chaptarr.Core.Test.Common.InterfaceProxy;

namespace Chaptarr.Core.Test.MediaFiles
{
    [TestFixture]
    [NonParallelizable]
    public partial class AudioTagMutationFixture
    {
        private string _directory;
        private LogFactory _logs;
        private MemoryTarget _warnings;
        private MemoryTarget _allLogs;
        private Action _beforeUpdate;
        private Action<int> _beforeAuthorRead;
        private static string _instrumentedPath;
        private static Action<TagLib.File> _beforeSave;

        private sealed class ObservedAudioFile : TagLib.Mpeg.AudioFile
        {
            public ObservedAudioFile(TagLib.File.IFileAbstraction file, TagLib.ReadStyle style) : base(file, style)
            {
            }

            public override void Save()
            {
                _beforeSave?.Invoke(this);
                base.Save();
            }
        }

        [OneTimeSetUp]
        public void ObserveFixtureSaves() => TagLib.File.AddFileTypeResolver((file, _, style) =>
            file.Name == _instrumentedPath ? new ObservedAudioFile(file, style) : null);

        private IDiskProvider _disk;
        private AudioTagService _service;
        private ILocalizationService _localization;
        private IMediaFileService _media;
        private IConfigService _config;
        private readonly List<BookFile> _files = new List<BookFile>();
        private readonly List<BookFileRetaggedEvent> _events = new List<BookFileRetaggedEvent>();
        private Func<string, bool> _prepare;
        private string _scrubDescription;
        private string _coverPath;
        private bool _coverReady;
        private Func<Edition, string> _coverRead;
        private Func<Edition, (bool Ready, byte[] Data)> _coverSnapshot;
        private int _coverLookups;
        private bool _scrub;
        private bool _embedCover;
        private bool _requireDurationMatch;
        private int _scrubReads;
        private WriteAudioTagsType _mode;
        private Func<WriteAudioTagsType> _readMode;
        private Func<List<int>, List<SeriesBookLink>> _seriesRead;
        private int _queries;
        private bool _fileReadFails;
        private int _updates;
        private int _guards;
        private static readonly string[] TagFormats = { ".mp3", ".m4b", ".flac", ".ogg", ".opus", ".wma", ".wv" };

        private bool ReadScrubSetting()
        {
            _scrubReads++;
            return _scrub;
        }

        [SetUp]
        public void SetUp()
        {
            _directory = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
            Directory.CreateDirectory(_directory);
            _files.Clear();
            _events.Clear();
            _seriesRead = null;
            _scrub = false;
            _embedCover = true;
            _requireDurationMatch = true;
            _coverPath = null;
            _coverReady = true;
            _scrubDescription = null;
            _coverLookups = 0;
            _coverRead = null;
            _coverSnapshot = null;
            _scrubReads = 0;
            _mode = WriteAudioTagsType.Sync;
            _readMode = () => _mode;
            _queries = _updates = _guards = 0;
            _fileReadFails = false;
            _prepare = null;
            _beforeUpdate = null;
            _beforeAuthorRead = null;
            _instrumentedPath = null;
            _beforeSave = null;
            _logs = new LogFactory();
            _warnings = new MemoryTarget { Layout = "${level}: ${message}${exception:format=ToString}" };
            _allLogs = new MemoryTarget { Layout = "${level}: ${message}${exception:format=ToString}" };
            var logging = new LoggingConfiguration();
            logging.AddRule(LogLevel.Trace, LogLevel.Fatal, _allLogs);
            logging.AddRule(LogLevel.Warn, LogLevel.Fatal, _warnings);
            _logs.Configuration = logging;
            var logger = _logs.GetLogger("tag-fixture");
            _disk = RealDiskProvider.Create(logger);
            var config = Proxy<IConfigService>((m, _) => m.Name switch
            {
                "get_WriteAudioTags" => _readMode(),
                "get_ScrubAudioTags" => ReadScrubSetting(),
                "get_EmbedCoverArt" => _embedCover,
                "get_RequireAudioTagDurationMatch" => _requireDurationMatch,
                "get_SetPermissionsLinux" => false,
                _ => throw new NotImplementedException(m.Name)
            });
            _config = config;
            var media = Proxy<IMediaFileService>((m, args) =>
            {
                if (m.Name == "GetFilesByBooks")
                {
                    _queries++;
                    if (_fileReadFails) throw new IOException("Edition lookup unavailable");
                    return _files.ToList();
                }
                if (m.Name == "Update") { _beforeUpdate?.Invoke(); _updates++; return _files[0]; }
                if (m.Name == "GetFilesByAuthor") { _beforeAuthorRead?.Invoke((int)args[0]); return _files.Where(f => f.Author.Id == (int)args[0]).ToList(); }
                return _files.ToList();
            });
            _media = media;
            var safety = new FileMutationSafetyService(_disk, new DiskTransferService(_disk, logger), new MediaFileAttributeService(config, _disk, logger), logger);
            _localization = new LocalizationService(Proxy<IConfigService>((_, _) => 1),
                Proxy<NzbDrone.Common.EnvironmentInfo.IAppFolderInfo>((_, _) => TestContext.CurrentContext.TestDirectory), new NzbDrone.Common.Cache.CacheManager(), logger);
            _service = new AudioTagService(config, media, _disk,
                Proxy<IRootFolderWatchingService>((_, _) => null),
                Proxy<IFileMutationSafetyService>((_, a) => { _guards++; return _prepare != null ? _prepare((string)a[0]) : safety.EnsureMutableFile((string)a[0]); }),
                Proxy<IEventAggregator>((_, a) => { _events.Add((BookFileRetaggedEvent)a[0]); return null; }),
                null, logger, new TagExtractionService(new[] { new TagLibSharpExtractor() }, null, logger),
                Proxy<ISeriesBookLinkService>((_, args) => _seriesRead != null ? _seriesRead((List<int>)args[0]) : throw new AssertionException("Fixture series must be loaded explicitly")), Proxy<ILocalizationService>((_, args) => (string)args[0] == "AudioTagsScrubChanges" && _scrubDescription != null ? _scrubDescription : _localization.GetLocalizedString((string)args[0])), Proxy<NzbDrone.Core.MediaCover.IMapCoversToLocal>((_, args) =>
                {
                    _coverLookups++;
                    if (_coverSnapshot != null) return _coverSnapshot((Edition)args[0]);
                    var path = _coverRead == null ? _coverPath : _coverRead((Edition)args[0]);
                    return (_coverReady, path == null ? (byte[])null : File.ReadAllBytes(path));
                }));
        }

        private TagBatch RetagFiles(RetagFilesCommand command) => _service.RetagFiles(command,
            _files.Where(file => command.Files.Contains(file.Id)).ToList(), new TagBatch());

        private TagBatch RetagAuthors(RetagAuthorCommand command) => _service.RetagAuthor(command,
            _files.Select(file => file.Author).DistinctBy(author => author.Id).Where(author => command.AuthorIds.Contains(author.Id)).ToList(), new TagBatch());

        [TearDown]
        public void TearDown()
        {
            _instrumentedPath = null;
            _beforeSave = null;
            _logs.Dispose();
            Directory.Delete(_directory, true);
        }

        private BookFile Add(string extension = ".mp3", uint track = 0, uint count = 0)
        {
            var path = Path.Combine(_directory, _files.Count + extension);
            File.Copy(Path.Combine(TestContext.CurrentContext.TestDirectory, "Fixtures", "Audio", "silence" + extension), path);
            using (var audio = TagLib.File.Create(path))
            {
                audio.Tag.Track = track;
                audio.Tag.TrackCount = count;
                audio.Save();
            }

            var author = new Author { Id = 1, Name = "Fixture author" };
            var book = new Book { Id = 2, Author = author, Title = "Fixture book", MediaType = BookMediaType.Audiobook, SeriesLinks = new List<SeriesBookLink>() };
            var edition = new Edition { Id = 3, BookId = 2, Book = book, Title = "Fixture title", Publisher = "Fixture publisher", NarratorNames = new List<string> { " First narrator ", "", "Second narrator" }, ReleaseDate = new DateTime(2024, 1, 1) };
            var file = new BookFile { Id = _files.Count + 1, EditionId = 3, Edition = edition, Author = author, Path = path };
            edition.BookFiles = new List<BookFile> { file };
            _files.Add(file);
            return file;
        }

        [TestCase(0u, 0u)]
        [TestCase(1u, 0u)]
        [TestCase(1u, 1u)]
        public void single_file_preview_and_write_take_album_and_title_from_its_matched_edition(uint track, uint total)
        {
            var file = Add(".m4b", track: track, count: total);
            file.Part = 3;
            file.Edition.Book.Title = "Harry Potter och Hemligheternas kammare: Harry Potter-serien 2";
            file.Edition.Title = "Harry Potter and the Chamber of Secrets (Narrated by Stephen Fry)";
            var preview = _service.GetRetagPreviewsByBook(file.Edition.BookId).Single();
            Assert.That(preview.Changes["ALBUM"].Item2, Is.EqualTo(file.Edition.Title));
            Assert.That(preview.Changes["TITLE"].Item2, Is.EqualTo(file.Edition.Title));
            RetagFiles(new RetagFilesCommand { Files = new List<int> { file.Id } });
            using var audio = TagLib.File.Create(file.Path);
            Assert.That(audio.Tag.Album, Is.EqualTo(file.Edition.Title));
            Assert.That(audio.Tag.Title, Is.EqualTo(file.Edition.Title));
            Assert.That(_service.GetRetagPreviewsByBook(file.Edition.BookId), Is.Empty);
        }

        [TestCase(3, false, 0u)]
        [TestCase(3, true, 0u)]
        [TestCase(1, false, 1u)]
        [TestCase(1, true, 1u)]
        public void a_whole_audiobook_still_follows_a_corrected_edition_title_after_a_second_write(int part, bool scrub, uint track)
        {
            _scrub = scrub;
            var file = Add(".m4b");
            file.Part = part;
            file.Edition.Title = "Edition Before";
            _service.SyncTags(new List<Edition> { file.Edition });
            file.Edition.Title = "Edition Corrected";
            _service.SyncTags(new List<Edition> { file.Edition });
            using var saved = TagLib.File.Create(file.Path);
            Assert.That(saved.Tag.Album, Is.EqualTo("Edition Corrected"));
            Assert.That(saved.Tag.Title, Is.EqualTo("Edition Corrected"));
            Assert.That(saved.Tag.Track, Is.EqualTo(track));
        }

        [Test]
        public void a_lone_file_whose_stored_total_marks_a_set_takes_its_part_number()
        {
            var file = Add(".flac");
            file.Part = 3;
            using (var audio = TagLib.File.Create(file.Path))
            {
                // Only the scanner reads this total, and the title already matches the edition.
                ((TagLib.Ogg.XiphComment)audio.GetTag(TagLib.TagTypes.Xiph)).SetField("TOTALTRACKS", "5");
                audio.Tag.Title = file.Edition.Title;
                audio.Save();
            }

            _service.WriteTags(file, false);
            using var saved = TagLib.File.Create(file.Path);
            Assert.That(saved.Tag.Track, Is.EqualTo(3u));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void first_imported_part_keeps_its_title_when_its_own_tags_identify_a_set(bool scrub)
        {
            _scrub = scrub;
            _mode = WriteAudioTagsType.NewFiles;
            var file = Add(".mp3", track: 1, count: 8);
            using (var source = TagLib.File.Create(file.Path))
            {
                source.Tag.Title = "CD 01";
                source.Save();
            }
            Assert.That(_service.GetRetagPreviewsByBook(file.Edition.BookId).Single().Changes.ContainsKey("TITLE"), Is.False);
            Assert.That(TagCommittedFiles(), Is.EqualTo(1));
            using var saved = TagLib.File.Create(file.Path);
            Assert.That(saved.Tag.Title, Is.EqualTo("CD 01"));
            Assert.That(saved.Tag.Album, Is.EqualTo(file.Edition.Title));
        }

        [TestCase(false, false)]
        [TestCase(false, true)]
        [TestCase(true, false)]
        [TestCase(true, true)]
        public void a_lone_disc_keeps_its_title_with_a_native_or_scanner_recognized_total(bool scrub, bool native)
        {
            _scrub = scrub;
            var file = Add(native ? ".mp3" : ".flac");
            using (var source = TagLib.File.Create(file.Path))
            {
                source.Tag.Title = "CD 01";
                source.Tag.Disc = 1;
                if (native) source.Tag.DiscCount = 8;
                else ((TagLib.Ogg.XiphComment)source.GetTag(TagLib.TagTypes.Xiph)).SetField("TOTALDISCS", "8");
                source.Save();
            }
            _service.SyncTags(new List<Edition> { file.Edition });
            using var saved = TagLib.File.Create(file.Path);
            Assert.That(saved.Tag.Title, Is.EqualTo("CD 01"));
            Assert.That(saved.Tag.Album, Is.EqualTo(file.Edition.Title));
        }

        [TestCase(7u, 0u, "Sharp Objects - Part 7", false)]
        [TestCase(7u, 0u, "Sharp Objects - Part 7", true)]
        [TestCase(6u, 0u, "Dark King 6-7", false)]
        [TestCase(6u, 0u, "Dark King 6-7", true)]
        [TestCase(1u, 2u, "Disc 2", false)]
        [TestCase(1u, 2u, "Disc 2", true)]
        public void lone_part_with_native_number_above_one_keeps_its_title_without_totals(uint track, uint disc, string title, bool scrub)
        {
            _scrub = scrub;
            var file = Add(".mp3", track: track);
            using (var source = TagLib.File.Create(file.Path))
            {
                source.Tag.Disc = disc;
                source.Tag.Title = title;
                source.Save();
            }

            var preview = _service.GetRetagPreviewsByBook(file.Edition.BookId).Single();
            Assert.That(TagCommittedFiles(), Is.EqualTo(1));
            using var saved = TagLib.File.Create(file.Path);
            Assert.Multiple(() =>
            {
                Assert.That(saved.Tag.Title, Is.EqualTo(title));
                Assert.That(saved.Tag.Album, Is.EqualTo(file.Edition.Title));
                Assert.That(preview.Changes.ContainsKey("TITLE"), Is.False);
                Assert.That(preview.Changes["ALBUM"].Item2, Is.EqualTo(saved.Tag.Album));
            });
        }

        [TestCase(false, false)]
        [TestCase(false, true)]
        [TestCase(true, false)]
        [TestCase(true, true)]
        public void import_and_sync_preserve_each_part_title_without_numbering(bool import, bool scrub)
        {
            _scrub = scrub;
            var titles = new[] { "CD 01", "CD 02", "CD 03" };
            foreach (var title in titles)
            {
                var file = Add();
                using var source = TagLib.File.Create(file.Path);
                source.Tag.Title = title;
                source.Save();
            }
            if (import)
            {
                _mode = WriteAudioTagsType.NewFiles;
                Assert.That(TagCommittedFiles(), Is.EqualTo(3));
            }
            else
            {
                var edition = _files[0].Edition;
                edition.BookFiles = null;
                _service.SyncTags(new List<Edition> { edition });
            }
            Assert.That(_queries, Is.EqualTo(1));
            for (var i = 0; i < titles.Length; i++)
            {
                using var saved = TagLib.File.Create(_files[i].Path);
                Assert.That(saved.Tag.Title, Is.EqualTo(titles[i]));
                Assert.That(saved.Tag.Album, Is.EqualTo(_files[i].Edition.Title));
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void multipart_titles_survive_selected_and_whole_edition_retags_including_an_absent_title(bool scrub)
        {
            _scrub = scrub;
            var labels = new[] { "CD 01", "CD 02", null, "CD 04" };
            var files = labels.Select(label =>
            {
                var file = Add();
                using var audio = TagLib.File.Create(file.Path);
                audio.Tag.Title = label;
                audio.Tag.Comment = "Source comment";
                audio.Save();
                return file;
            }).ToArray();

            var preview = _service.GetRetagPreviewsByBook(files[0].Edition.BookId);
            Assert.That(preview, Has.Count.EqualTo(4));
            Assert.That(preview.All(row => !row.Changes.ContainsKey("TITLE")), Is.True);
            var selected = RetagFiles(new RetagFilesCommand { Files = new List<int> { files[3].Id } });
            Assert.That(selected.Written, Is.EqualTo(1));
            using (var fourth = TagLib.File.Create(files[3].Path))
                Assert.That(fourth.Tag.Title, Is.EqualTo("CD 04"));

            var command = new RetagAuthorCommand { AuthorIds = new List<int> { 1 } };
            Assert.That(RetagAuthors(command).Written, Is.EqualTo(3));
            for (var i = 0; i < files.Length; i++)
            {
                using var audio = TagLib.File.Create(files[i].Path);
                Assert.That(audio.Tag.Title, Is.EqualTo(labels[i]));
                Assert.That(audio.Tag.Album, Is.EqualTo(files[i].Edition.Title));
                Assert.That(audio.Tag.Comment, scrub ? Is.Null.Or.Empty : Is.EqualTo("Source comment"));
            }
            Assert.That(RetagAuthors(command).Written, Is.Zero);
            Assert.That(_service.GetRetagPreviewsByBook(files[0].Edition.BookId), Is.Empty);
        }

        [Test]
        public void failed_membership_read_preserves_the_title_but_still_writes_the_album_through_scrub()
        {
            var file = Add();
            using (var source = TagLib.File.Create(file.Path))
            {
                source.Tag.Title = "CD 01";
                source.Save();
            }
            _scrub = true;
            _fileReadFails = true;
            var result = RetagFiles(new RetagFilesCommand { Files = new List<int> { file.Id } });
            Assert.That(result.Written, Is.EqualTo(1));
            Assert.That(_queries, Is.EqualTo(1));
            using var audio = TagLib.File.Create(file.Path);
            Assert.That(audio.Tag.Title, Is.EqualTo("CD 01"));
            Assert.That(audio.Tag.Album, Is.EqualTo(file.Edition.Title));
            Assert.That(_warnings.Logs, Has.One.Contains("Unable to load linked audio files for 1 tag targets after"));
            Assert.That(_warnings.Logs, Has.One.Contains("Skipping the duration check, keeping existing file titles, and numbering a file above part 1 only if its own tags show a set"));
        }

        [TestCase(false, false)]
        [TestCase(false, true)]
        [TestCase(true, false)]
        [TestCase(true, true)]
        public void failed_membership_read_leaves_a_lone_part_unnumbered_until_its_files_load(bool import, bool scrub)
        {
            _scrub = scrub;
            var file = Add(".m4b");
            file.Part = 3;
            using (var source = TagLib.File.Create(file.Path))
            {
                source.Tag.Title = "Source title";
                source.Save();
            }

            _fileReadFails = true;
            if (import)
            {
                _mode = WriteAudioTagsType.NewFiles;
                Assert.That(TagCommittedFiles(), Is.EqualTo(1));
            }
            else
            {
                Assert.That(RetagFiles(new RetagFilesCommand { Files = new List<int> { file.Id } }).Written, Is.EqualTo(1));
            }

            using (var failed = TagLib.File.Create(file.Path))
            {
                Assert.That(failed.Tag.Album, Is.EqualTo(file.Edition.Title));
                Assert.That(failed.Tag.Title, Is.EqualTo("Source title"));
                Assert.That(failed.Tag.Track, Is.Zero);
            }

            // In New Files mode only a Retag rewrites an imported file.
            _fileReadFails = false;
            file.Edition.Title = "Edition corrected";
            if (import)
            {
                Assert.That(RetagFiles(new RetagFilesCommand { Files = new List<int> { file.Id } }).Written, Is.EqualTo(1));
            }
            else
            {
                _service.SyncTags(new List<Edition> { file.Edition });
            }

            using var saved = TagLib.File.Create(file.Path);
            Assert.That(saved.Tag.Album, Is.EqualTo("Edition corrected"));
            Assert.That(saved.Tag.Title, Is.EqualTo("Edition corrected"));
            Assert.That(saved.Tag.Track, Is.Zero);
        }

        [TestCase(".flac", "stored total")]
        [TestCase(".flac", "stored disc total")]
        [TestCase(".mp3", "track count")]
        [TestCase(".mp3", "disc")]
        public void failed_membership_read_still_numbers_a_part_whose_own_tags_show_a_set(string extension, string evidence)
        {
            var file = Add(extension, count: evidence == "track count" ? 5u : 0u);
            file.Part = 3;
            if (evidence != "track count")
            {
                using var audio = TagLib.File.Create(file.Path);
                if (evidence == "disc")
                {
                    audio.Tag.Disc = 2;
                }
                else
                {
                    var (field, total) = evidence == "stored total" ? ("TOTALTRACKS", "5") : ("TOTALDISCS", "2");
                    ((TagLib.Ogg.XiphComment)audio.GetTag(TagLib.TagTypes.Xiph)).SetField(field, total);
                }

                audio.Save();
            }

            _fileReadFails = true;
            Assert.That(RetagFiles(new RetagFilesCommand { Files = new List<int> { file.Id } }).Written, Is.EqualTo(1));
            using var saved = TagLib.File.Create(file.Path);
            Assert.That(saved.Tag.Track, Is.EqualTo(3u));
        }

        [Test]
        public void failed_membership_read_keeps_a_native_track_number()
        {
            var file = Add(track: 5);
            file.Part = 3;

            _fileReadFails = true;
            Assert.That(RetagFiles(new RetagFilesCommand { Files = new List<int> { file.Id } }).Written, Is.EqualTo(1));
            using var saved = TagLib.File.Create(file.Path);
            Assert.That(saved.Tag.Track, Is.EqualTo(5u));
        }

        [Test]
        public void failed_membership_read_still_numbers_part_one()
        {
            var file = Add();
            file.Part = 1;

            _fileReadFails = true;
            Assert.That(RetagFiles(new RetagFilesCommand { Files = new List<int> { file.Id } }).Written, Is.EqualTo(1));
            using var saved = TagLib.File.Create(file.Path);
            Assert.That(saved.Tag.Track, Is.EqualTo(1u));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void failed_membership_read_leaves_a_set_part_unnumbered_until_the_set_loads(bool import)
        {
            Add().Part = 1;
            var file = Add();
            file.Part = 2;
            var ids = _files.Select(f => f.Id).ToList();

            _fileReadFails = true;
            if (import)
            {
                _mode = WriteAudioTagsType.NewFiles;
                Assert.That(TagCommittedFiles(), Is.EqualTo(2));
            }
            else
            {
                Assert.That(RetagFiles(new RetagFilesCommand { Files = ids }).Written, Is.EqualTo(2));
            }

            using (var failed = TagLib.File.Create(file.Path))
            {
                Assert.That(failed.Tag.Album, Is.EqualTo(file.Edition.Title));
                Assert.That(failed.Tag.Track, Is.Zero);
            }

            Assert.That(_queries, Is.EqualTo(1));
            Assert.That(_warnings.Logs, Has.One.Contains("Unable to load linked audio files for 2 tag targets after"));

            _fileReadFails = false;
            if (import)
            {
                // Retagging the part alone must find its set through the loaded file list.
                Assert.That(RetagFiles(new RetagFilesCommand { Files = new List<int> { file.Id } }).Written, Is.EqualTo(1));
            }
            else
            {
                _service.SyncTags(new List<Edition> { file.Edition });
            }

            using var saved = TagLib.File.Create(file.Path);
            Assert.That(saved.Tag.Track, Is.EqualTo(2u));
        }

        [TestCase(".mka", "CD 01")]
        [TestCase(".epub", "Fixture title")]
        public void selected_audio_file_counts_a_linked_audio_part_even_if_it_cannot_be_retagged(string siblingExtension, string expectedTitle)
        {
            var file = Add();
            var sibling = Add();
            sibling.Path = Path.ChangeExtension(sibling.Path, siblingExtension);
            using (var source = TagLib.File.Create(file.Path))
            {
                source.Tag.Title = "CD 01";
                source.Save();
            }
            _service.RetagFiles(new RetagFilesCommand(), new List<BookFile> { file }, new TagBatch());
            using var audio = TagLib.File.Create(file.Path);
            Assert.That(audio.Tag.Title, Is.EqualTo(expectedTitle));
        }

        public static IEnumerable<TestCaseData> FormatCases()
        {
            foreach (var extension in TagFormats)
            {
                yield return new TestCaseData(extension, false);
                yield return new TestCaseData(extension, true);
            }
        }

        public static IEnumerable<TestCaseData> ScrubOnlyCases()
        {
            foreach (var extension in TagFormats)
                foreach (var extra in new[] { "comment", "art", "custom" })
                    foreach (var scrub in new[] { false, true })
                        yield return new TestCaseData(extension, extra, scrub);
        }

        private static void AddScrubExtra(TagLib.File audio, string extra)
        {
            if (extra == "comment") audio.Tag.Comment = "Ripped by fixture";
            else if (extra == "art") audio.Tag.Pictures = new[] { new TagLib.Picture(new TagLib.ByteVector(new byte[] { 1, 2, 3 })) { MimeType = "image/png", Type = TagLib.PictureType.FrontCover } };
            else if (audio.GetTag(TagLib.TagTypes.Xiph) is TagLib.Ogg.XiphComment xiph) xiph.SetField("UNMODELLED_FIXTURE", "remove me");
            else if (audio.GetTag(TagLib.TagTypes.Apple) is TagLib.Mpeg4.AppleTag apple) apple.SetDashBox("fixture.namespace", "unmodelled", "remove me");
            else if (audio.GetTag(TagLib.TagTypes.Asf) is TagLib.Asf.Tag asf) asf.SetDescriptorString("remove me", "Fixture/Unmodelled");
            else if (audio.GetTag(TagLib.TagTypes.Id3v2) is TagLib.Id3v2.Tag id3) TagLib.Id3v2.UserTextInformationFrame.Get(id3, "UNMODELLED_FIXTURE", true).Text = new[] { "remove me" };
            else if (audio.GetTag(TagLib.TagTypes.Ape) is TagLib.Ape.Tag ape) ape.SetValue("UNMODELLED_FIXTURE", "remove me");
            else Assert.Fail("Fixture format must support a custom field");
        }

        private static bool HasScrubExtra(TagLib.File audio, string extra)
        {
            if (extra == "comment") return !string.IsNullOrEmpty(audio.Tag.Comment);
            if (extra == "art") return audio.Tag.Pictures.Length > 0;
            if (audio.GetTag(TagLib.TagTypes.Xiph) is TagLib.Ogg.XiphComment xiph) return xiph.GetField("UNMODELLED_FIXTURE").Length > 0;
            if (audio.GetTag(TagLib.TagTypes.Apple) is TagLib.Mpeg4.AppleTag apple) return !string.IsNullOrEmpty(apple.GetDashBox("fixture.namespace", "unmodelled"));
            if (audio.GetTag(TagLib.TagTypes.Asf) is TagLib.Asf.Tag asf) return !string.IsNullOrEmpty(asf.GetDescriptorString("Fixture/Unmodelled"));
            if (audio.GetTag(TagLib.TagTypes.Id3v2) is TagLib.Id3v2.Tag id3) return id3.GetFrames<TagLib.Id3v2.UserTextInformationFrame>().Any(frame => frame.Description == "UNMODELLED_FIXTURE");
            if (audio.GetTag(TagLib.TagTypes.Ape) is TagLib.Ape.Tag ape) return ape.GetItem("UNMODELLED_FIXTURE") != null;
            throw new AssertionException("Fixture format must support a custom field");
        }

        [TestCaseSource(nameof(ScrubOnlyCases))]
        public void scrub_only_changes_are_previewed_written_once_and_leave_clean_files_unchanged(string extension, string extra, bool scrub)
        {
            var file = Add(extension, track: 3, count: 14);
            _service.WriteTags(file, false);
            using (var audio = TagLib.File.Create(file.Path))
            {
                audio.Tag.Disc = 2;
                audio.Tag.DiscCount = 4;
                AddScrubExtra(audio, extra);
                audio.Save();
            }
            using (var audio = TagLib.File.Create(file.Path)) Assert.That(HasScrubExtra(audio, extra), Is.True);
            _events.Clear();
            _updates = _guards = 0;
            _scrub = scrub;
            var before = File.ReadAllBytes(file.Path);
            var preview = _service.GetRetagPreviewsByBook(2);
            var previewEligible = MediaFileExtensions.CanWriteAudioTags(extension);
            Assert.That(preview, Has.Count.EqualTo(scrub && previewEligible ? 1 : 0));
            if (scrub && previewEligible)
            {
                Assert.That(preview.Single().SkipReason, Is.Null);
                var resource = preview.Single().ToResource();
                Assert.That(resource.BookFileId, Is.EqualTo(file.Id));
                Assert.That(resource.SkipReason, Is.Null);
                Assert.That(resource.Changes.Select(change => change.Field), Is.EquivalentTo(extra == "art" ? new[] { "SCRUB", "COVER" } : new[] { "SCRUB" }));
                Assert.That(resource.Changes.Single(change => change.Field == "SCRUB").NewValue, Is.EqualTo(_localization.GetLocalizedString("AudioTagsScrubChanges")));
            }
            Assert.That(File.ReadAllBytes(file.Path), Is.EqualTo(before), "Preview must never save tags");

            _service.WriteTags(file, false);
            using (var audio = TagLib.File.Create(file.Path))
            {
                Assert.That(HasScrubExtra(audio, extra), Is.EqualTo(!scrub));
                Assert.That((audio.Tag.Track, audio.Tag.TrackCount, audio.Tag.Disc, audio.Tag.DiscCount), Is.EqualTo((3u, 14u, 2u, 4u)));
            }
            var after = File.ReadAllBytes(file.Path);
            Assert.That(_service.GetRetagPreviewsByBook(2), Is.Empty);
            _service.WriteTags(file, false);
            Assert.Multiple(() =>
            {
                Assert.That(File.ReadAllBytes(file.Path), Is.EqualTo(after));
                if (!scrub) Assert.That(after, Is.EqualTo(before));
                Assert.That(_events, Has.Count.EqualTo(scrub ? 1 : 0));
                Assert.That(_guards, Is.EqualTo(scrub ? 1 : 0));
                Assert.That(_updates, Is.EqualTo(scrub ? 1 : 0));
                Assert.That(_warnings.Logs, Is.Empty);
            });
        }

        [TestCase(TagLib.StringType.Latin1)]
        [TestCase(TagLib.StringType.UTF16BE)]
        public void scrub_does_not_rewrite_only_for_id3_text_encoding(TagLib.StringType encoding)
        {
            var file = Add();
            _scrub = true;
            _service.WriteTags(file, false);
            using (var audio = TagLib.File.Create(file.Path))
            {
                var id3 = (TagLib.Id3v2.Tag)audio.GetTag(TagLib.TagTypes.Id3v2);
                foreach (var text in id3.GetFrames<TagLib.Id3v2.TextInformationFrame>()) text.TextEncoding = encoding;
                audio.Save();
            }
            var before = File.ReadAllBytes(file.Path);
            Assert.That(_service.GetRetagPreviewsByBook(2), Is.Empty);
            _service.WriteTags(file, false);
            Assert.That(File.ReadAllBytes(file.Path), Is.EqualTo(before));
            Assert.That(_events, Has.Count.EqualTo(1));
            Assert.That(_guards, Is.EqualTo(1));
            Assert.That(_warnings.Logs, Is.Empty);
        }

        private BookFile AddWave()
        {
            var file = Add();
            File.Delete(file.Path);
            file.Path = Path.ChangeExtension(file.Path, ".wav");
            using (var writer = new BinaryWriter(File.Create(file.Path)))
            {
                writer.Write(System.Text.Encoding.ASCII.GetBytes("RIFF"));
                writer.Write(88236);
                writer.Write(System.Text.Encoding.ASCII.GetBytes("WAVEfmt "));
                writer.Write(16); writer.Write((short)1); writer.Write((short)1);
                writer.Write(44100); writer.Write(88200); writer.Write((short)2); writer.Write((short)16);
                writer.Write(System.Text.Encoding.ASCII.GetBytes("data"));
                writer.Write(88200); writer.Write(new byte[88200]);
            }
            file.Edition.Publisher = null;
            return file;
        }

        [Test]
        public void scrub_removes_unmodelled_riff_fields_once()
        {
            var file = AddWave();
            _scrub = true;
            _service.WriteTags(file, false);
            using (var audio = TagLib.File.Create(file.Path))
            {
                ((TagLib.Riff.InfoTag)audio.GetTag(TagLib.TagTypes.RiffInfo, true)).SetValue("XTRA", "remove me");
                audio.Save();
            }
            Assert.That(_service.GetRetagPreviewsByBook(2).Single().SkipReason, Is.Null);
            _service.WriteTags(file, false);
            using (var audio = TagLib.File.Create(file.Path))
                Assert.That(((TagLib.Riff.InfoTag)audio.GetTag(TagLib.TagTypes.RiffInfo)).GetValuesAsStrings("XTRA"), Is.Empty);
            var written = File.ReadAllBytes(file.Path);
            Assert.That(_service.GetRetagPreviewsByBook(2), Is.Empty);
            _service.WriteTags(file, false);
            Assert.That(File.ReadAllBytes(file.Path), Is.EqualTo(written));
            Assert.That(_events, Has.Count.EqualTo(2));
            Assert.That(_guards, Is.EqualTo(2));
            Assert.That(_warnings.Logs, Is.Empty);
        }

        [Test]
        public void scrub_cannot_erase_tags_without_linked_metadata()
        {
            var file = Add();
            _service.WriteTags(file, false);
            file.Edition.Book = null;
            _scrub = true;
            var before = File.ReadAllBytes(file.Path);
            _service.WriteTags(file, false);
            Assert.That(File.ReadAllBytes(file.Path), Is.EqualTo(before));
            Assert.That(_events, Has.Count.EqualTo(1));
        }

        [TestCaseSource(nameof(FormatCases))]
        public void publisher_roundtrip_and_real_change_should_preserve_download_then_become_noop(string extension, bool scrub)
        {
            _scrub = scrub;
            var file = Add(extension);
            var download = Path.Combine(_directory, "download" + extension);
            if (!_disk.TryCreateHardLink(file.Path, download)) Assert.Ignore("Filesystem does not support hardlinks");
            var original = File.ReadAllBytes(download);
            var read = new FileTagRead(1, file.Size, file.Modified.Ticks);
            file.MediaInfo = new MediaInfoModel { TagRead = read };
            _service.WriteTags(file, false);
            Assert.That(file.MediaInfo.TagRead, Is.Null);
            Assert.That(_events, Has.Count.EqualTo(1));
            Assert.That(File.ReadAllBytes(download), Is.EqualTo(original));
            Assert.That(_service.ReadAllTags(file.Path)["PUBLISHER"], Does.Contain(file.Edition.Publisher));
            File.Delete(download);
            Assert.That(_disk.TryCreateHardLink(file.Path, download), Is.True);
            var written = File.ReadAllBytes(file.Path);
            file.MediaInfo.TagRead = read;
            _service.WriteTags(file, false);
            Assert.That(file.MediaInfo.TagRead, Is.EqualTo(read));
            Assert.Multiple(() =>
            {
                Assert.That(_events, Has.Count.EqualTo(1));
                Assert.That(_guards, Is.EqualTo(1));
                Assert.That(_queries, Is.Zero, "Single-file writes use their caller's loaded evidence");
                Assert.That(_disk.GetFileLinkCount(file.Path), Is.EqualTo(2));
                Assert.That(File.ReadAllBytes(file.Path), Is.EqualTo(written));
                Assert.That(_warnings.Logs, Is.Empty);
            });
        }

        [TestCase("Worlds of Exile and Illusion; Planet of Exile")]
        [TestCase("Ποιος είναι εκεί;")]
        public void full_mp4_text_must_converge_without_hiding_a_changed_suffix(string title)
        {
            var file = Add(".m4b");
            file.Edition.Title = title;
            _service.WriteTags(file, false);
            _service.WriteTags(file, false);
            Assert.That(_events, Has.Count.EqualTo(1));
            file.Edition.Title = "Book; Part A";
            _service.WriteTags(file, false);
            file.Edition.Title = "Book; Part B";
            _service.WriteTags(file, false);
            Assert.That(_events, Has.Count.EqualTo(3));
            Assert.That(_service.ReadAllTags(file.Path)["TITLE"], Does.Contain("Book; Part B"));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void unknown_parts_keep_existing_tracks_across_preview_and_selected_retag(bool scrub)
        {
            _scrub = scrub;
            var files = new[] { Add(track: 1, count: 3), Add(track: 2, count: 3), Add(track: 3, count: 3) };
            var previews = _service.GetRetagPreviewsByBook(2);
            Assert.That(previews.All(p => !p.Changes.ContainsKey("TRACKNUMBER") && !p.Changes.ContainsKey("TRACKCOUNT")), Is.True);
            Assert.That(_queries, Is.Zero);
            RetagFiles(new RetagFilesCommand { Files = files.Select(f => f.Id).ToList() });
            for (var i = 0; i < files.Length; i++)
            {
                using var audio = TagLib.File.Create(files[i].Path);
                Assert.That(audio.Tag.Track, Is.EqualTo(i + 1));
                Assert.That(audio.Tag.TrackCount, Is.EqualTo(3));
            }
            Assert.That(_queries, Is.EqualTo(1), "Selected IDs require one complete edition lookup");
        }

        public static IEnumerable<TestCaseData> PreservedTrackCases()
        {
            foreach (var extension in TagFormats)
            {
                yield return new TestCaseData(extension, 0, 26u, 27u);
                yield return new TestCaseData(extension, 1, 23u, 45u);
                yield return new TestCaseData(extension, 0, 18u, 0u);
                yield return new TestCaseData(extension, 64, 1u, 0u);
                yield return new TestCaseData(extension, 0, 0u, 0u);
                yield return new TestCaseData(extension, 0, 0u, 7u);
                yield return new TestCaseData(extension, 1, 1u, extension == ".m4b" ? ushort.MaxValue : uint.MaxValue);
            }
        }

        [TestCaseSource(nameof(PreservedTrackCases))]
        public void existing_numbering_must_not_cause_retag_or_hardlink_separation(string extension, int part, uint track, uint total)
        {
            var file = Add(extension, track, total);
            file.Part = part;
            file.Edition.BookFiles = new List<BookFile> { file };
            using (var audio = TagLib.File.Create(file.Path))
            {
                audio.Tag.Title = file.Edition.Title;
                audio.Tag.Album = file.Edition.Title;
                audio.Tag.Performers = new[] { file.Author.Name };
                audio.Tag.Composers = new[] { "First narrator", "Second narrator" };
                audio.Tag.Year = 2024;
                if (audio.GetTag(TagLib.TagTypes.Xiph) is TagLib.Ogg.XiphComment xiph)
                    xiph.SetField("PUBLISHER", file.Edition.Publisher);
                else if (audio.GetTag(TagLib.TagTypes.Asf) is TagLib.Asf.Tag asf)
                    asf.SetDescriptorString(file.Edition.Publisher, "WM/Publisher");
                else audio.Tag.Publisher = file.Edition.Publisher;
                audio.Save();
            }

            var seed = Path.Combine(_directory, "seed" + extension);
            if (!_disk.TryCreateHardLink(file.Path, seed)) Assert.Ignore("Filesystem does not support hardlinks");
            var before = File.ReadAllBytes(file.Path);
            Assert.That(_service.GetRetagPreviewsByBook(2), Is.Empty);
            RetagFiles(new RetagFilesCommand { Files = new List<int> { file.Id } });
            Assert.Multiple(() =>
            {
                Assert.That(File.ReadAllBytes(file.Path), Is.EqualTo(before));
                Assert.That(File.ReadAllBytes(seed), Is.EqualTo(before));
                Assert.That(_disk.GetFileLinkCount(file.Path), Is.EqualTo(2));
                Assert.That(_guards, Is.Zero);
                Assert.That(_queries, Is.EqualTo(1));
                Assert.That(_events, Is.Empty);
            });
        }

        [TestCaseSource(nameof(PreservedTrackCases))]
        public void scrub_must_preserve_existing_numbering_during_a_real_tag_change(string extension, int part, uint track, uint total)
        {
            _scrub = true;
            var file = Add(extension, track, total);
            file.Part = part;
            file.Edition.BookFiles = new List<BookFile> { file };
            _service.WriteTags(file, false);
            using var audio = TagLib.File.Create(file.Path);
            Assert.Multiple(() =>
            {
                Assert.That(audio.Tag.Track, Is.EqualTo(track));
                Assert.That(audio.Tag.TrackCount, Is.EqualTo(total));
                Assert.That(audio.Tag.Album, Is.EqualTo(file.Edition.Title));
                Assert.That(audio.Tag.Title ?? string.Empty, Is.EqualTo(track > 1 || total > 1 ? string.Empty : file.Edition.Title));
                Assert.That(_events, Has.Count.EqualTo(1));
            });
        }

        [TestCase(".flac", 0u, 0u, 14u)]
        [TestCase(".ogg", 0u, 0u, 14u)]
        [TestCase(".opus", 0u, 0u, 14u)]
        [TestCase(".flac", 27u, 27u, 27u)]
        [TestCase(".ogg", 27u, 27u, 27u)]
        [TestCase(".opus", 27u, 27u, 27u)]
        [TestCase(".flac", 0u, 0u, uint.MaxValue)]
        [TestCase(".flac", 14u, 0u, 14u)]
        [TestCase(".flac", 0u, 14u, 14u)]
        public void totals_already_known_to_the_scanner_survive_scrub(string extension, uint genericTotal, uint genericDiscTotal, uint storedTotal)
        {
            _scrub = true;
            var file = Add(extension, track: 3, count: genericTotal);
            using (var audio = TagLib.File.Create(file.Path))
            {
                audio.Tag.Title = "Part title";
                audio.Tag.Disc = 2;
                audio.Tag.DiscCount = genericDiscTotal;
                var xiph = (TagLib.Ogg.XiphComment)audio.GetTag(TagLib.TagTypes.Xiph);
                xiph.SetField("TOTALTRACKS", storedTotal.ToString());
                xiph.SetField("TOTALDISCS", storedTotal.ToString());
                audio.Save();
            }

            Assert.That(_service.ReadAllTags(file.Path)["TOTALTRACKS"], Does.Contain(storedTotal.ToString()));
            Assert.That(_service.ReadAllTags(file.Path)["TOTALDISCS"], Does.Contain(storedTotal.ToString()));
            var seed = Path.Combine(_directory, "download" + extension);
            if (!_disk.TryCreateHardLink(file.Path, seed)) Assert.Ignore("Filesystem does not support hardlinks");
            var original = File.ReadAllBytes(seed);
            _service.WriteTags(file, false);
            using (var updated = TagLib.File.Create(file.Path))
            {
                var expected = genericTotal > 0 ? genericTotal : storedTotal;
                Assert.That((updated.Tag.Track, updated.Tag.TrackCount, updated.Tag.Disc, updated.Tag.DiscCount), Is.EqualTo((3u, expected, 2u, genericDiscTotal > 0 ? genericDiscTotal : storedTotal)));
                Assert.That(updated.Tag.Title, Is.EqualTo("Part title"));
                Assert.That(updated.Tag.Album, Is.EqualTo(file.Edition.Title));
            }
            Assert.That(File.ReadAllBytes(seed), Is.EqualTo(original));
            _service.WriteTags(file, false);
            Assert.That(_service.GetRetagPreviewsByBook(2), Is.Empty);
            Assert.That(_events, Has.Count.EqualTo(1));
            Assert.That(_guards, Is.EqualTo(1));
            Assert.That(_queries, Is.Zero);
            Assert.That(_warnings.Logs, Is.Empty);
        }

        [Test]
        public void changing_new_files_to_no_must_not_retag_an_existing_file()
        {
            var file = Add(".flac", track: 3);
            var before = System.IO.File.ReadAllBytes(file.Path);
            var reads = 0;
            _readMode = () => reads++ == 0 ? WriteAudioTagsType.NewFiles : WriteAudioTagsType.No;

            _service.WriteTags(file, false);

            Assert.Multiple(() =>
            {
                Assert.That(System.IO.File.ReadAllBytes(file.Path), Is.EqualTo(before));
                Assert.That(reads, Is.EqualTo(1));
                Assert.That(_guards, Is.Zero);
                Assert.That(_updates, Is.Zero);
                Assert.That(_events, Is.Empty);
            });
        }

        [TestCase(false)]
        [TestCase(true)]
        public void scrub_setting_is_consistent_when_changed_during_a_file_write(bool initial)
        {
            _scrub = initial;
            var file = Add(".flac", track: 3);
            using (var audio = TagLib.File.Create(file.Path))
            {
                var xiph = (TagLib.Ogg.XiphComment)audio.GetTag(TagLib.TagTypes.Xiph);
                xiph.SetField("TOTALTRACKS", "14");
                xiph.SetField("TEST_MARKER", "keep unless scrubbed");
                audio.Save();
            }
            _prepare = _ => { _scrub = !initial; return false; };
            _service.WriteTags(file, false);
            using var updated = TagLib.File.Create(file.Path);
            var tags = (TagLib.Ogg.XiphComment)updated.GetTag(TagLib.TagTypes.Xiph);
            Assert.Multiple(() =>
            {
                Assert.That(_service.ReadAllTags(file.Path)["TOTALTRACKS"], Does.Contain("14"));
                Assert.That(tags.GetField("TEST_MARKER"), Has.Length.EqualTo(initial ? 0 : 1));
                Assert.That(_scrubReads, Is.EqualTo(1));
                Assert.That(_events, Has.Count.EqualTo(1));
                Assert.That(_events.Single().Scrubbed, Is.EqualTo(initial));
            });
        }

        [TestCase(false)]
        [TestCase(true)]
        public void unchanged_conflicting_totals_are_a_noop(bool preview)
        {
            var file = Add(".flac", track: 3);
            _service.WriteTags(file, false);
            using (var audio = TagLib.File.Create(file.Path))
            {
                ((TagLib.Ogg.XiphComment)audio.GetTag(TagLib.TagTypes.Xiph)).SetField("TOTALTRACKS", new[] { "14", "15" });
                audio.Save();
            }
            _scrub = true;
            var original = File.ReadAllBytes(file.Path);
            if (preview) Assert.That(_service.GetRetagPreviewsByBook(2), Is.Empty);
            else
            {
                var batch = RetagFiles(new RetagFilesCommand { Files = new List<int> { file.Id } });
                Assert.That((batch.Skipped, batch.Failed, batch.Written), Is.EqualTo((1, 0, 0)));
            }
            Assert.That(_warnings.Logs, Is.Empty);
            Assert.That(File.ReadAllBytes(file.Path), Is.EqualTo(original));
            Assert.That(_events, Has.Count.EqualTo(1));
        }

        [Test]
        public void changed_conflicting_totals_remain_visible_in_preview()
        {
            _scrub = true;
            var file = Add(".flac", track: 3);
            using (var audio = TagLib.File.Create(file.Path))
            {
                ((TagLib.Ogg.XiphComment)audio.GetTag(TagLib.TagTypes.Xiph)).SetField("TOTALTRACKS", new[] { "14", "15" });
                audio.Save();
            }
            Assert.That(_service.GetRetagPreviewsByBook(2).Single().SkipReason, Is.EqualTo(RetagSkipReason.PreviewFailed));
            Assert.That(_allLogs.Logs, Has.Some.StartsWith("Info: Unable to preview audio scrub"));
            Assert.That(_warnings.Logs, Is.Empty);
            Assert.That(_events, Is.Empty);
        }

        [TestCase("014")]
        [TestCase("14")]
        public void zero_generic_total_does_not_hide_a_stored_total(string stored)
        {
            _scrub = true;
            var file = Add(".flac", track: 3);
            using (var audio = TagLib.File.Create(file.Path))
            {
                var xiph = (TagLib.Ogg.XiphComment)audio.GetTag(TagLib.TagTypes.Xiph);
                xiph.SetField("TRACKTOTAL", "0");
                xiph.SetField("TOTALTRACKS", new[] { stored, "14" });
                audio.Save();
            }
            var command = new RetagFilesCommand { Files = new List<int> { file.Id } };
            var logger = _logs.GetLogger("audio");
            var localizer = new LocalizationService(Proxy<IConfigService>((_, _) => 1),
                Proxy<NzbDrone.Common.EnvironmentInfo.IAppFolderInfo>((_, _) => TestContext.CurrentContext.TestDirectory), new NzbDrone.Common.Cache.CacheManager(), logger);
            TagServiceTestFactory.Metadata(_service, Proxy<IEBookTagService>((_, _) => new TagBatch()), logger, localizer, media: _media).Execute(command);
            using var updated = TagLib.File.Create(file.Path);
            Assert.That(updated.Tag.TrackCount, Is.EqualTo(14));
            Assert.That(command.CompletionMessage, Does.Contain("stored totals preserved: 1"));
            Assert.That(_warnings.Logs, Is.Empty);
        }

        [TestCase("TOTALTRACKS", true)]
        [TestCase("TOTALDISCS", true)]
        [TestCase("TOTALTRACKS", false)]
        [TestCase("TOTALDISCS", false)]
        public void conflicting_stored_totals_must_not_be_erased_or_guessed(string field, bool scrub)
        {
            _scrub = scrub;
            var file = Add(".flac", track: 3);
            using (var audio = TagLib.File.Create(file.Path))
            {
                ((TagLib.Ogg.XiphComment)audio.GetTag(TagLib.TagTypes.Xiph)).SetField(field, new[] { "14", "15" });
                audio.Save();
            }
            var original = File.ReadAllBytes(file.Path);
            _service.WriteTags(file, false);
            if (scrub)
            {
                Assert.That(File.ReadAllBytes(file.Path), Is.EqualTo(original));
                Assert.That(_events, Is.Empty);
                Assert.That(_guards, Is.Zero);
                Assert.That(_warnings.Logs.Single(line => line.Contains("scrub audio tags")), Does.StartWith("Warn:").And.Contain("scrub audio tags").And.Contain(field + " 14 vs 15"));
            }
            else
            {
                using var updated = TagLib.File.Create(file.Path);
                Assert.That(((TagLib.Ogg.XiphComment)updated.GetTag(TagLib.TagTypes.Xiph)).GetField(field), Is.EqualTo(new[] { "14", "15" }));
                Assert.That(_service.ReadAllTags(file.Path)["PUBLISHER"], Does.Contain(file.Edition.Publisher));
                Assert.That(_events, Has.Count.EqualTo(1));
                Assert.That(_warnings.Logs, Is.Empty);
            }
        }

        [TestCase(".flac")]
        [TestCase(".ogg")]
        [TestCase(".opus")]
        public void alternate_totals_do_not_force_a_write_and_remain_when_scrub_is_off(string extension)
        {
            var file = Add(extension, track: 3);
            _service.WriteTags(file, false);
            using (var audio = TagLib.File.Create(file.Path))
            {
                var xiph = (TagLib.Ogg.XiphComment)audio.GetTag(TagLib.TagTypes.Xiph);
                xiph.SetField("TOTALTRACKS", "14");
                xiph.SetField("TOTALDISCS", "7");
                audio.Save();
            }
            var original = File.ReadAllBytes(file.Path);
            Assert.That(_service.GetRetagPreviewsByBook(2), Is.Empty);
            _service.WriteTags(file, false);
            Assert.That(File.ReadAllBytes(file.Path), Is.EqualTo(original));
            file.Edition.Publisher = "Changed publisher";
            _service.WriteTags(file, false);
            var tags = _service.ReadAllTags(file.Path);
            Assert.That(tags["TOTALTRACKS"], Is.EqualTo(new[] { "14" }));
            Assert.That(tags["TOTALDISCS"], Is.EqualTo(new[] { "7" }));
            Assert.That(_events, Has.Count.EqualTo(2));
        }

        [TestCaseSource(nameof(TagFormats))]
        public void raw_extraction_is_identical_with_and_without_duration(string extension)
        {
            var file = Add(extension, track: 3, count: 14);
            var extractor = new TagLibSharpExtractor();
            var tags = extractor.ExtractTags(file.Path);
            var withDuration = extractor.ExtractTagsAndDuration(file.Path).Tags;
            Assert.That(withDuration.Keys, Is.EquivalentTo(tags.Keys));
            foreach (var key in tags.Keys) Assert.That(withDuration[key], Is.EqualTo(tags[key]), key);
        }

        [TestCase(4, 0u, false, 4u)]
        [TestCase(2, 0u, true, 0u)]
        [TestCase(1, 0u, true, 1u)]
        [TestCase(4, 10u, true, 10u)]
        [TestCase(0, 0u, true, 0u)]
        public void part_only_fills_a_missing_track_without_inventing_a_total(int part, uint existing, bool lone, uint expected)
        {
            var file = Add(track: existing);
            file.Part = part;
            // A second audio file makes this one part of a set; a lone file never gets a part number above 1.
            file.Edition.BookFiles = lone ? new List<BookFile> { file } : new List<BookFile> { file, Add() };
            _service.WriteTags(file, false);
            using var audio = TagLib.File.Create(file.Path);
            Assert.That(audio.Tag.Track, Is.EqualTo(expected));
            Assert.That(audio.Tag.TrackCount, Is.Zero);
        }

        [TestCaseSource(nameof(FormatCases))]
        public void part_fills_missing_track_and_preserves_existing_total(string extension, bool scrub)
        {
            _scrub = scrub;
            var file = Add(extension, count: 27);
            file.Part = 4;
            _service.WriteTags(file, false);
            using var audio = TagLib.File.Create(file.Path);
            Assert.That((audio.Tag.Track, audio.Tag.TrackCount), Is.EqualTo((4u, 27u)));
            Assert.That(_warnings.Logs, Is.Empty);
        }

        [TestCaseSource(nameof(FormatCases))]
        public void disc_number_and_total_survive_retag_with_disc_relative_tracks(string extension, bool scrub)
        {
            _scrub = scrub;
            foreach (var disc in new[] { 1u, 2u })
            {
                var file = Add(extension, track: 2, count: 6);
                file.Part = disc == 1 ? 7 : 8;
                using (var audio = TagLib.File.Create(file.Path))
                {
                    audio.Tag.Disc = disc;
                    audio.Tag.DiscCount = 7;
                    audio.Save();
                }

                _service.WriteTags(file, false);
                using var result = TagLib.File.Create(file.Path);
                Assert.That((result.Tag.Track, result.Tag.TrackCount, result.Tag.Disc, result.Tag.DiscCount),
                    Is.EqualTo((2u, 6u, disc, 7u)));
            }

            Assert.That(_warnings.Logs, Is.Empty);
            Assert.That(_events, Has.Count.EqualTo(2));
        }

        [Test]
        public void persisted_tag_bytes_must_not_be_reported_as_a_skipped_file_when_statistics_save_fails()
        {
            var file = Add();
            _beforeUpdate = () => throw new IOException("fixture statistics write failed");
            _service.WriteTags(file, false);
            using var audio = TagLib.File.Create(file.Path);
            Assert.That(audio.Tag.Title, Is.EqualTo(file.Edition.Title));
            Assert.That(_warnings.Logs.Single(line => line.Contains("persist file statistics")), Does.Contain("persist file statistics").And.Not.Contain("skipping file"));
            Assert.That(_events, Is.Empty);
        }

        [TestCase("Preview")]
        [TestCase("Sync")]
        [TestCase("RetagFiles")]
        [TestCase("RetagAuthor")]
        public void unreadable_file_should_not_stop_the_batch(string route)
        {
            var bad = Add();
            var good = Add();
            bad.Edition.BookFiles = null;
            File.WriteAllText(bad.Path, "invalid audio");
            if (route == "Preview")
            {
                var rows = _service.GetRetagPreviewsByBook(2);
                Assert.That(rows.Select(p => p.Path), Is.EquivalentTo(new[] { bad.Path, good.Path }));
                Assert.That(rows.Single(p => p.Path == bad.Path).SkipReason, Is.EqualTo(RetagSkipReason.PreviewFailed));
                Assert.That(rows.Single(p => p.Path == good.Path).SkipReason, Is.Null);
            }
            else if (route == "Sync") _service.SyncTags(new List<Edition> { bad.Edition });
            else if (route == "RetagFiles") RetagFiles(new RetagFilesCommand { Files = _files.Select(f => f.Id).ToList() });
            else RetagAuthors(new RetagAuthorCommand { AuthorIds = new List<int> { 1 } });
            Assert.That(_queries, Is.EqualTo(route is "Sync" or "RetagFiles" ? 1 : 0));
            Assert.That(_warnings.Logs, Has.Count.EqualTo(route == "Sync" ? 2 : 1));
            Assert.That(_warnings.Logs[0], Does.Contain(bad.Path).And.Contain(route == "Preview" ? "preview audio tags" : "read audio tags"));
            if (route == "Sync") Assert.That(_warnings.Logs[1], Does.Match(@"^Warn: Audio tags Sync: 1 read, 0 skipped, 1 failed, 0 separated, 1 written in \d+ ms, 0 stored totals preserved through scrub, 0 incomplete$"));
            Assert.That(_guards, Is.EqualTo(route == "Preview" ? 0 : 1));
            Assert.That(_events.Select(e => e.BookFile.Path), Is.EqualTo(route == "Preview" ? Array.Empty<string>() : new[] { good.Path }));
        }

        [TestCase(false, "Sync")]
        [TestCase(true, "Sync")]
        [TestCase(false, "RetagFiles")]
        [TestCase(true, "RetagAuthor")]
        public void file_symlink_must_skip_at_debug_preserve_target_and_continue_batch(bool hardlinkedTarget, string route)
        {
            var bad = Add();
            var target = bad.Path;
            var original = File.ReadAllBytes(target);
            if (hardlinkedTarget) Assert.That(_disk.TryCreateHardLink(target, Path.Combine(_directory, "download.mp3")), Is.True);
            bad.Path = Path.Combine(_directory, "linked.mp3");
            SymbolicLinkTest.CreateFile(bad.Path, target);
            var good = Add();
            bad.Edition.BookFiles = null;
            TagBatch batch = null;
            if (route == "Sync") _service.SyncTags(new List<Edition> { bad.Edition });
            else if (route == "RetagFiles") batch = RetagFiles(new RetagFilesCommand { Files = _files.Select(f => f.Id).ToList() });
            else batch = RetagAuthors(new RetagAuthorCommand { AuthorIds = new List<int> { 1 } });
            Assert.That(File.ReadAllBytes(target), Is.EqualTo(original));
            Assert.That(new FileInfo(bad.Path).LinkTarget, Is.EqualTo(target));
            Assert.That(_disk.GetFileLinkCount(target), Is.EqualTo(hardlinkedTarget ? 2 : 1));
            Assert.That(_events.Select(e => e.BookFile.Path), Is.EqualTo(new[] { good.Path }));
            Assert.That(_warnings.Logs, Is.Empty);
            Assert.That(_allLogs.Logs, Does.Contain($"Debug: Skipping tag writes through file symlink '{bad.Path}'."));
            if (route == "Sync") Assert.That(_allLogs.Logs, Has.None.Contains("Audio tags Sync:")); // absent-literal: LogBatch formats the operation into the message at runtime.
            else Assert.That((batch.SkippedSymlinks, batch.Failed, batch.Separated, batch.Written), Is.EqualTo((1, 0, 0, 1)));
            Assert.That(_allLogs.Logs, Has.None.Contains("Separated hardlinked file"));
            Assert.That(Directory.GetFiles(_directory, "*.chaptarr-tmp"), Is.Empty);
        }

        [TestCase("Sync")]
        [TestCase("RetagFiles")]
        [TestCase("RetagAuthor")]
        public void linked_audio_remains_in_preview_and_only_commands_report_the_localized_skip_count(string route)
        {
            var file = Add();
            var target = file.Path;
            file.Path = Path.Combine(_directory, "preview-link.mp3");
            SymbolicLinkTest.CreateFile(file.Path, target);
            var regular = Add();
            var logger = _logs.GetLogger("audio");
            var ebook = Proxy<IEBookTagService>((_, _) => new TagBatch());
            var localizer = Proxy<ILocalizationService>((method, args) =>
            {
                Assert.That(method.Name, Is.EqualTo("GetLocalizedString"));
                if ((string)args[0] != "RetagSkippedSymlinkWrites") return (string)args[0];
                Assert.That(((Dictionary<string, object>)args[1])["count"], Is.EqualTo(1));
                return "Localized message for one skipped write";
            });
            var service = TagServiceTestFactory.Metadata(_service, ebook, logger, localizer, media: _media, authors: Proxy<IAuthorService>((_, _) => _files.Select(f => f.Author).DistinctBy(a => a.Id).ToList()));
            var preview = new RetagBookController(service).GetBooks(null, 2, "audiobook");
            Assert.That(preview.Select(row => row.BookFileId), Is.EquivalentTo(new[] { file.Id, regular.Id }));
            Assert.That(preview.Select(row => row.BookId), Is.All.EqualTo(file.Edition.BookId), "Book identity must not be replaced with the edition ID");
            Assert.That(preview.Single(row => row.BookFileId == file.Id).IsFileSymlink, Is.True);
            Assert.That(preview.Single(row => row.BookFileId == file.Id).IsCalibreFormat, Is.False);
            Assert.That(preview.Single(row => row.BookFileId == regular.Id).IsFileSymlink, Is.False);

            _files.Remove(regular);
            file.Edition.BookFiles = null;
            if (route == "Sync")
            {
                _service.SyncTags(new List<Edition> { file.Edition });
                Assert.That(_allLogs.Logs, Has.None.Contains("Localized message")); // absent-literal: Test localizer sentinel must not leak into automatic Sync logs.
                Assert.That(_allLogs.Logs, Has.None.Contains("Audio tags Sync:")); // absent-literal: LogBatch formats the operation into the message at runtime.
            }
            else
            {
                if (route == "RetagFiles") service.Execute(new RetagFilesCommand { Files = new List<int> { file.Id } });
                else service.Execute(new RetagAuthorCommand { AuthorIds = new List<int> { 1 }, MediaType = "audiobook" });
                Assert.That(_allLogs.Logs.Last(), Does.EndWith("Localized message for one skipped write"));
                Assert.That(_allLogs.Logs.Count(line => line.Contains("Localized message")), Is.EqualTo(1));
            }

            Assert.That(_warnings.Logs, Is.Empty);
            Assert.That(_events, Is.Empty);
        }

        [Test]
        public void audio_in_a_symlinked_library_directory_must_still_be_tagged()
        {
            var file = Add();
            var originalPath = file.Path;
            var linked = Path.Combine(_directory, "linked-library");
            SymbolicLinkTest.CreateDirectory(linked, _directory);
            file.Path = Path.Combine(linked, Path.GetFileName(originalPath));
            _service.WriteTags(file, false);
            Assert.That(_events.Select(e => e.BookFile.Path), Is.EqualTo(new[] { file.Path }));
            using var audio = TagLib.File.Create(originalPath);
            Assert.That(audio.Tag.Album, Is.EqualTo("Fixture title"));
            Assert.That(_warnings.Logs, Is.Empty);
        }

        [Test]
        public void failed_separation_should_skip_one_file_and_continue()
        {
            var bad = Add();
            var good = Add();
            _prepare = path => path == bad.Path ? throw new IOException("disk full") : false;
            RetagAuthors(new RetagAuthorCommand { AuthorIds = new List<int> { 1 } });
            Assert.That(_events.Select(e => e.BookFile.Path), Is.EqualTo(new[] { good.Path }));
            Assert.That(_warnings.Logs.Single(), Does.Contain(bad.Path));
        }

        [Test]
        public void mp4_publisher_prefers_the_field_we_write_but_keeps_legacy_evidence()
        {
            var file = Add(".m4b");
            using (var audio = TagLib.File.Create(file.Path))
            {
                var apple = (TagLib.Mpeg4.AppleTag)audio.GetTag(TagLib.TagTypes.Apple);
                apple.SetText(new TagLib.ByteVector(System.Text.Encoding.Latin1.GetBytes("©pub")), "Legacy publisher");
                audio.Save();
            }
            Assert.That(_service.ReadAllTags(file.Path)["PUBLISHER"], Is.EqualTo(new[] { "Legacy publisher" }));
            _service.WriteTags(file, false);
            var tags = _service.ReadAllTags(file.Path);
            Assert.That(tags["PUBLISHER"], Is.EqualTo(new[] { file.Edition.Publisher }));
            Assert.That(tags["MP4:©pub"], Is.EqualTo(new[] { "Legacy publisher" }));
            _service.WriteTags(file, false);
            Assert.That(_events, Has.Count.EqualTo(1));
        }

        [TestCase("ORGANIZATION")]
        [TestCase("LABEL")]
        public void legacy_vorbis_publisher_is_read_but_upgraded_to_the_written_field_once(string field)
        {
            var file = Add(".flac");
            using (var audio = TagLib.File.Create(file.Path))
            {
                ((TagLib.Ogg.XiphComment)audio.GetTag(TagLib.TagTypes.Xiph)).SetField(field, "Legacy publisher");
                audio.Save();
            }
            Assert.That(_service.ReadAllTags(file.Path)["PUBLISHER"], Is.EqualTo(new[] { "Legacy publisher" }));
            _service.WriteTags(file, false);
            _service.WriteTags(file, false);
            var tags = _service.ReadAllTags(file.Path);
            Assert.That(tags["XIPH:PUBLISHER"], Is.EqualTo(new[] { file.Edition.Publisher }));
            Assert.That(tags["XIPH:" + field], Is.EqualTo(new[] { "Legacy publisher" }));
            Assert.That(tags["PUBLISHER"], Is.EqualTo(new[] { file.Edition.Publisher }));
            Assert.That(_events, Has.Count.EqualTo(1));
        }

        [Test]
        public void unknown_file_count_must_not_erase_an_existing_total()
        {
            var file = Add(track: 3, count: 10);
            file.Edition.BookFiles = new List<BookFile>();
            _scrub = true;
            _service.WriteTags(file, false);
            using var audio = TagLib.File.Create(file.Path);
            Assert.That(audio.Tag.Track, Is.EqualTo(3));
            Assert.That(audio.Tag.TrackCount, Is.EqualTo(10));
        }

        [TestCase(1)]
        [TestCase(42)]
        [TestCase(999)]
        public void wma_small_years_should_compare_the_complete_stored_year(int year)
        {
            var file = Add(".wma");
            file.Edition.ReleaseDate = new DateTime(year, 1, 1);
            _service.WriteTags(file, false);
            using (var audio = TagLib.File.Create(file.Path))
            {
                Assert.That(((TagLib.Asf.Tag)audio.GetTag(TagLib.TagTypes.Asf)).GetDescriptorString("WM/Year"), Is.EqualTo(year.ToString()));
            }
            _service.WriteTags(file, false);
            Assert.That(_events, Has.Count.EqualTo(1));
        }

        [Test]
        public void mp3_publisher_must_update_id3_even_when_an_ape_tag_is_also_present()
        {
            var file = Add();
            using (var audio = TagLib.File.Create(file.Path))
            {
                ((TagLib.Id3v2.Tag)audio.GetTag(TagLib.TagTypes.Id3v2, true)).Publisher = "Old ID3 publisher";
                ((TagLib.Ape.Tag)audio.GetTag(TagLib.TagTypes.Ape, true)).SetValue("Publisher", "Old APE publisher");
                audio.Save();
            }
            _service.WriteTags(file, false);
            Assert.That(_service.ReadAllTags(file.Path)["PUBLISHER"], Is.EqualTo(new[] { file.Edition.Publisher }));
            Assert.That(_service.ReadAllTags(file.Path)["APE:Publisher"], Is.EqualTo(new[] { "Old APE publisher" }));
            using var updated = TagLib.File.Create(file.Path);
            Assert.That(((TagLib.Id3v2.Tag)updated.GetTag(TagLib.TagTypes.Id3v2)).Publisher, Is.EqualTo(file.Edition.Publisher));
        }

        [Test]
        public void narrator_values_must_not_be_split_again_after_normalization()
        {
            var file = Add(".flac");
            file.Edition.NarratorNames = new List<string> { " First; narrator ", "", "Second narrator" };
            _service.WriteTags(file, false);
            using var audio = TagLib.File.Create(file.Path);
            Assert.That(audio.Tag.Composers, Is.EqualTo(new[] { "First; narrator", "Second narrator" }));
        }

        [Test]
        public void id3v23_tags_must_preserve_the_tag_version_and_converge()
        {
            var file = Add();
            file.Author.Name = "Author A";
            file.Edition.NarratorNames = new List<string> { "Voice A", "Voice B" };
            using (var audio = TagLib.File.Create(file.Path))
            {
                ((TagLib.Id3v2.Tag)audio.GetTag(TagLib.TagTypes.Id3v2, true)).Version = 3;
                audio.Save();
            }
            _service.WriteTags(file, false);
            using (var audio = TagLib.File.Create(file.Path))
            {
                Assert.That(((TagLib.Id3v2.Tag)audio.GetTag(TagLib.TagTypes.Id3v2)).Version, Is.EqualTo(3));
                Assert.That(audio.Tag.Performers, Is.EqualTo(new[] { "Author A" }));
                Assert.That(audio.Tag.Composers, Is.EqualTo(new[] { "Voice A", "Voice B" }));
            }
            _service.WriteTags(file, false);
            Assert.That(_events, Has.Count.EqualTo(1));
        }

        [Test]
        public void changing_publisher_must_preserve_full_date_and_untouched_frames()
        {
            var file = Add();
            file.Edition.ReleaseDate = new DateTime(2021, 1, 1);
            _service.WriteTags(file, false);
            using (var audio = TagLib.File.Create(file.Path))
            {
                var id3 = (TagLib.Id3v2.Tag)audio.GetTag(TagLib.TagTypes.Id3v2);
                TagLib.Id3v2.TextInformationFrame.Get(id3, "TDRC", true).Text = new[] { "2021-05-04" };
                audio.Save();
            }

            file.Edition.Publisher = "Changed publisher";
            _service.WriteTags(file, false);
            Assert.That(_events.Last().Diff.Keys, Is.EquivalentTo(new[] { "PUBLISHER" }));
            using var updated = TagLib.File.Create(file.Path);
            Assert.That(TagLib.Id3v2.TextInformationFrame.Get((TagLib.Id3v2.Tag)updated.GetTag(TagLib.TagTypes.Id3v2), "TDRC", false).Text, Is.EqualTo(new[] { "2021-05-04" }));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void scrub_must_attempt_one_complete_save(bool fail)
        {
            var file = Add();
            using (var audio = TagLib.File.Create(file.Path))
            {
                audio.Tag.Title = "Old title";
                audio.Tag.Comment = "Remove me";
                audio.Save();
            }

            var original = File.ReadAllBytes(file.Path);
            var saves = new List<(string Title, string Comment)>();
            _instrumentedPath = file.Path;
            _beforeSave = audio =>
            {
                saves.Add((audio.Tag.Title, audio.Tag.Comment));
                if (fail) throw new IOException("fixture save failure");
            };
            _scrub = true;
            _service.WriteTags(file, false);
            Assert.That(saves, Has.Count.EqualTo(1));
            Assert.That(saves[0].Title, Is.EqualTo(file.Edition.Title), "Never save the stripped intermediate state");
            Assert.That(saves[0].Comment, Is.Null.Or.Empty);
            Assert.That(_events.Count, Is.EqualTo(fail ? 0 : 1));
            if (fail) Assert.That(File.ReadAllBytes(file.Path), Is.EqualTo(original));
        }

        [Test]
        public void readable_but_possibly_corrupt_file_must_not_be_mutated()
        {
            var file = Add(".m4b");
            using (var stream = File.Open(file.Path, FileMode.Append))
            {
                stream.Write(new byte[] { 0, 0, 0, 4, (byte)'b', (byte)'a', (byte)'d', (byte)'!' });
            }
            using (var audio = TagLib.File.Create(file.Path)) Assert.That(audio.PossiblyCorrupt, Is.True);
            _service.WriteTags(file, false);
            Assert.That(_guards, Is.Zero);
            Assert.That(_events, Is.Empty);
            Assert.That(_warnings.Logs, Has.Some.StartsWith("Warn:").And.Some.Contains(file.Path));
            Assert.That(_allLogs.Logs.Count(l => l.Contains("Audio tags Import:")), Is.EqualTo(1));
        }

        [Test]
        public void no_work_sync_must_not_log_a_summary()
        {
            var file = Add();
            _service.SyncTags(new List<Edition> { file.Edition });
            Assert.That(_allLogs.Logs, Has.None.Contains("Audio tags Sync:")); // absent-literal: LogBatch formats the operation into the message at runtime.
            var bytes = File.ReadAllBytes(file.Path);
            _allLogs.Logs.Clear();
            _service.SyncTags(new List<Edition> { file.Edition });
            Assert.That(_allLogs.Logs, Has.None.Contains("Audio tags Sync:")); // absent-literal: LogBatch formats the operation into the message at runtime.
            Assert.That(File.ReadAllBytes(file.Path), Is.EqualTo(bytes));
            Assert.That(_events, Has.Count.EqualTo(1));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void each_audio_file_has_one_outcome_even_when_post_save_work_fails(bool database)
        {
            var bad = Add();
            Add();
            if (database) _beforeUpdate = () => throw new InvalidOperationException("fixture database failure");
            else _prepare = path => path == bad.Path ? throw new InvalidOperationException("fixture programming error") : false;
            var batch = RetagFiles(new RetagFilesCommand { Files = _files.Select(f => f.Id).ToList() });
            Assert.That(_warnings.Logs[0], Does.StartWith("Error:").And.Contain(bad.Path));
            Assert.That(_warnings.Logs[0], Does.Contain(database ? "persist file statistics" : "update audio tags"));
            Assert.That(batch.Written, Is.EqualTo(database ? 0 : 1));
            Assert.That(batch.Incomplete, Is.EqualTo(database ? 2 : 0));
            Assert.That(batch.Failed, Is.EqualTo(database ? 0 : 1));
            Assert.That(batch.Written + batch.Incomplete + batch.Failed, Is.EqualTo(2));
        }

        [Test]
        public void author_retag_must_finish_one_author_before_loading_the_next()
        {
            var first = Add();
            var second = Add();
            second.Author.Id = 2;
            second.Author.Name = "Second author";
            second.Edition.Id = 4;
            second.EditionId = 4;
            second.Edition.BookId = 5;
            _beforeAuthorRead = id => { if (id == 2) Assert.That(_events.Select(e => e.BookFile), Is.EqualTo(new[] { first })); };
            RetagAuthors(new RetagAuthorCommand { AuthorIds = new List<int> { 1, 2 } });
            Assert.That(_events, Has.Count.EqualTo(2));
            Assert.That(_allLogs.Logs.Count(l => l.Contains("Audio tags Retag authors:")), Is.Zero);
            Assert.That(_allLogs.Logs.Any(l => l.Contains("Second author")), Is.True);
        }

        [Test]
        public void audio_preview_does_not_load_any_edition_file_counts()
        {
            Add();
            var ebook = Add();
            ebook.Path = Path.ChangeExtension(ebook.Path, ".epub");
            ebook.Edition.BookId = 99;
            _service.GetRetagPreviewsByAuthor(1);
            Assert.That(_queries, Is.Zero);
        }

        [TestCase(".flac")]
        [TestCase(".ogg")]
        [TestCase(".opus")]
        public void vorbis_written_tracktotal_must_be_visible_to_the_importer(string extension)
        {
            var file = Add(extension, track: 3, count: 12);
            var tags = _service.ReadAllTags(file.Path);
            Assert.That(tags["TOTALTRACKS"], Is.EqualTo(new[] { "12" }));
            Assert.That(tags["XIPH:TRACKTOTAL"], Is.EqualTo(new[] { "12" }));
        }

        [TestCase(WriteAudioTagsType.No, 0)]
        [TestCase(WriteAudioTagsType.NewFiles, 40)]
        public void committed_batch_loads_current_membership_once_only_when_writing(WriteAudioTagsType mode, int written)
        {
            _mode = mode;
            for (var i = 0; i < 40; i++) Add(track: (uint)i + 1, count: 45);
            Assert.That(TagCommittedFiles(), Is.EqualTo(40));
            Assert.That(_queries, Is.EqualTo(written > 0 ? 1 : 0));
            Assert.That(_events, Has.Count.EqualTo(written));
            foreach (var file in _files)
            {
                using var audio = TagLib.File.Create(file.Path);
                Assert.That(audio.Tag.TrackCount, Is.EqualTo(45));
                Assert.That(file.Edition.BookFiles, Has.Count.EqualTo(written > 0 ? 40 : 1));
            }
            Assert.That(_warnings.Logs, Is.Empty);
        }

        [TestCase(false, 1u, 7u)]
        [TestCase(true, 1u, 7u)]
        [TestCase(true, 0u, 7u)]
        [TestCase(true, 0u, 0u)]
        [TestCase(true, 1u, 1u)]
        public void committed_upgrade_uses_final_layout_for_title_and_preserves_numbering(bool scrub, uint track, uint total)
        {
            _mode = WriteAudioTagsType.NewFiles;
            _scrub = scrub;
            var upgraded = Add(".m4b", track: track, count: total);
            using (var source = TagLib.File.Create(upgraded.Path))
            {
                source.Tag.Title = "Source title";
                source.Save();
            }
            upgraded.Edition.BookFiles = Enumerable.Range(1, 12)
                .Select(part => new BookFile { Part = part, EditionId = upgraded.EditionId }).ToList();
            Assert.That(TagCommittedFiles(), Is.EqualTo(1));
            using var audio = TagLib.File.Create(upgraded.Path);
            Assert.That(audio.Tag.Track, Is.EqualTo(track));
            Assert.That(audio.Tag.TrackCount, Is.EqualTo(total));
            Assert.That(audio.Tag.Title, Is.EqualTo(total > 1 ? "Source title" : upgraded.Edition.Title));
            Assert.That(audio.Tag.Album, Is.EqualTo(upgraded.Edition.Title));
            Assert.That(_queries, Is.EqualTo(1));
            Assert.That(upgraded.Edition.BookFiles.Single(), Is.SameAs(upgraded));
            Assert.That(_events, Has.Count.EqualTo(1));
            Assert.That(_warnings.Logs, Is.Empty);
        }

        [TestCase("Import")]
        [TestCase("Sync")]
        [TestCase("Retag")]
        public void duration_guard_preserves_all_parts_and_reports_one_warning_per_edition(string route)
        {
            _scrub = true;
            var files = Enumerable.Range(0, 34).Select(i => Add()).ToList();
            var before = files.Select(f => File.ReadAllBytes(f.Path)).ToList();
            foreach (var f in files)
            {
                f.DurationSeconds = 672;
                f.Edition.DurationSeconds = 112860;
                f.Edition.Title = "Matched Edition";
            }
            files[0].DurationSeconds += 12;

            var previews = _service.GetRetagPreviewsByAuthor(1).Select(x => x.ToResource()).ToList();
            Assert.That(previews, Has.Count.EqualTo(34));
            Assert.That(previews.Select(x => x.DurationMismatch).Distinct().Single(),
                Is.EqualTo(new AudioTagDurationMismatch(3, "Matched Edition", 22860, 112860)));
            Assert.That(previews.All(x => x.SkipReason == RetagSkipReason.DurationMismatch && x.Changes.Count == 0), Is.True);
            Assert.That(_warnings.Logs, Is.Empty);

            switch (route)
            {
                case "Import":
                    Assert.That(TagCommittedFiles(), Is.EqualTo(34));
                    break;
                case "Sync":
                    _service.SyncTags(new List<Edition> { files[0].Edition });
                    break;
                case "Retag":
                    var batch = RetagAuthors(new RetagAuthorCommand { AuthorIds = new List<int> { 1 } });
                    Assert.That(batch.Skipped, Is.EqualTo(34));
                    Assert.That(batch.Failed, Is.Zero);
                    break;
            }
            Assert.That(_warnings.Logs, Has.Count.EqualTo(1));
            Assert.That(_warnings.Logs.Single(), Does.Contain("Matched Edition").And.Contain("6h 21m").And.Contain("31h 21m"));
            Assert.That(_events, Is.Empty);
            Assert.That(_updates, Is.Zero);
            Assert.That(_guards, Is.Zero);
            Assert.That(_coverLookups, Is.Zero);
            for (var i = 0; i < files.Count; i++)
                Assert.That(File.ReadAllBytes(files[i].Path), Is.EqualTo(before[i]));
        }

        [TestCase(10000, 9501, true, true)]
        [TestCase(10000, 9500, true, true)]
        [TestCase(10000, 9499, true, false)]
        [TestCase(10000, 10499, true, true)]
        [TestCase(10000, 10500, true, true)]
        [TestCase(10000, 10501, true, false)]
        [TestCase(112860, 22860, false, true)]
        [TestCase(0, 22860, true, true)]
        [TestCase(10000, 0, true, true)]
        public void duration_guard_uses_the_entire_edition_even_for_one_selected_file(int listed, int total, bool enabled, bool writes)
        {
            _requireDurationMatch = enabled;
            var selected = Add();
            var sibling = Add();
            selected.DurationSeconds = 600;
            selected.Edition.DurationSeconds = sibling.Edition.DurationSeconds = listed;
            // Old rows may have a measured length only in MediaInfo.
            sibling.MediaInfo = MediaDuration.CreateMediaInfo(total == 0 ? null : total - 600);
            var result = RetagFiles(new RetagFilesCommand { Files = new List<int> { selected.Id } });
            Assert.That(result.Written, Is.EqualTo(writes ? 1 : 0));
            Assert.That(result.Skipped, Is.EqualTo(writes ? 0 : 1));
            Assert.That(result.Failed, Is.Zero);
            Assert.That(_queries, Is.EqualTo(1));
            using var saved = TagLib.File.Create(selected.Path);
            Assert.That(saved.Tag.Album, writes ? Is.EqualTo(selected.Edition.Title) : Is.Null.Or.Empty);
            using var other = TagLib.File.Create(sibling.Path);
            Assert.That(other.Tag.Album, Is.Null.Or.Empty);
        }

        private int TagCommittedFiles()
        {
            var added = 0;
            var type = typeof(NzbDrone.Core.MediaFiles.BookImport.ImportApprovedBooks);
            var commitType = type.GetNestedType("PendingFileCommit", System.Reflection.BindingFlags.NonPublic);
            var commits = Array.CreateInstance(commitType, _files.Count);
            for (var i = 0; i < _files.Count; i++)
            {
                var commit = Activator.CreateInstance(commitType, true);
                commitType.GetProperty("BookFile").SetValue(commit, _files[i]);
                commitType.GetProperty("DatabaseCommitted").SetValue(commit, true);
                commitType.GetProperty("NewDownload").SetValue(commit, true);
                commitType.GetProperty("PublishAddedEvent").SetValue(commit, true);
                commits.SetValue(commit, i);
            }

            var tags = new MetadataTagService(_service, null, _logs.GetLogger("import-fixture"), _localization,
                new NzbDrone.Core.Messaging.Commands.CommandResultReporter(null), _media, null);
            var importer = new NzbDrone.Core.MediaFiles.BookImport.ImportApprovedBooks(_media, tags,
                null, null, null, null, null, null, null, null, null,
                Proxy<IEventAggregator>((_, _) => { added++; return null; }), new NzbDrone.Core.MediaCover.DeferredCoverService(_logs.GetLogger("import-fixture"), null), null, null, null, null, null,
                _logs.GetLogger("import-fixture"), configService: _config);
            type.GetMethod("WriteTagsForCommittedFiles", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
                .Invoke(importer, new object[] { commits });
            return added;
        }

        [TestCase(false)]
        [TestCase(true)]
        public void failed_save_should_not_publish_or_update_file_statistics(bool scrub)
        {
            _scrub = scrub;
            var file = Add();
            FileStream held = null;
            try
            {
                _prepare = path => { held = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read); return false; };
                _service.WriteTags(file, false);
                Assert.That(_events, Is.Empty);
                Assert.That(_updates, Is.Zero);
                Assert.That(_warnings.Logs, Has.Count.EqualTo(2));
                Assert.That(_warnings.Logs[0], Does.Contain(file.Path));
                Assert.That(_warnings.Logs[1], Does.Contain("Audio tags Import:").And.Contain("1 failed"));
            }
            finally { held?.Dispose(); }
        }
    }
}
