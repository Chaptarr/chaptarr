using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NLog;
using NUnit.Framework;
using NzbDrone.Common.Disk;
using NzbDrone.Common.Messaging;
using NzbDrone.Core.Books;
using NzbDrone.Core.Configuration;
using NzbDrone.Core.DecisionEngine;
using NzbDrone.Core.Download;
using NzbDrone.Core.Download.TrackedDownloads;
using NzbDrone.Core.History;
using NzbDrone.Core.Indexers;
using NzbDrone.Core.MediaFiles;
using NzbDrone.Core.MediaFiles.BookImport;
using NzbDrone.Core.MediaFiles.ContentLanguage;
using NzbDrone.Core.MediaFiles.Events;
using NzbDrone.Core.Messaging.Events;
using NzbDrone.Core.Parser.Model;
using static Chaptarr.Core.Test.Common.InterfaceProxy;

namespace Chaptarr.Core.Test.Download
{
    [TestFixture]
    public class CompletedDownloadServiceContentMismatchFixture
    {
        private const string LanguageMessage = "Content language mismatch: detected English, metadata profile 'Ebook' allows German (book.epub)";
        private const string FormatMessage = "Grabbed Book as an audiobook, but it only contains ebook files (EPUB: book.epub).";

        private string _outputPath;

        [SetUp]
        public void SetUp()
        {
            _outputPath = Path.Combine(Path.GetTempPath(), "chaptarr-content-mismatch-" + Guid.NewGuid());
            Directory.CreateDirectory(_outputPath);
        }

        [TearDown]
        public void TearDown()
        {
            Directory.Delete(_outputPath, true);
        }

        [TestCase(ContentLanguageVerifier.RejectionCategory, LanguageMessage)]
        [TestCase(GrabbedFormatMismatch.RejectionCategory, FormatMessage)]
        public void fails_the_download_when_enabled(string category, string message)
        {
            var failures = new List<string>();
            var events = new List<IEvent>();
            var tracked = Tracked();

            Subject(category, message, failOnMismatch: true, failImportSucceeds: true, failures, events).Import(tracked);

            Assert.That(failures, Is.EqualTo(new[] { message }));
            Assert.That(tracked.State, Is.Not.EqualTo(TrackedDownloadState.ImportBlocked));
            Assert.That(events, Has.None.InstanceOf<BookImportIncompleteEvent>());
            Assert.That(events.Last(), Is.InstanceOf<TrackedDownloadUpdatedEvent>(), "the queue must see the failed state");
        }

        [TestCase(ContentLanguageVerifier.RejectionCategory, LanguageMessage)]
        [TestCase(GrabbedFormatMismatch.RejectionCategory, FormatMessage)]
        public void blocks_the_import_when_disabled(string category, string message)
        {
            var failures = new List<string>();
            var events = new List<IEvent>();
            var tracked = Tracked();

            Subject(category, message, failOnMismatch: false, failImportSucceeds: true, failures, events).Import(tracked);

            Assert.That(failures, Is.Empty);
            Assert.That(tracked.State, Is.EqualTo(TrackedDownloadState.ImportBlocked));
            Assert.That(tracked.StatusMessages.SelectMany(m => m.Messages), Has.Some.Contains(message));
            Assert.That(events, Has.Some.InstanceOf<BookImportIncompleteEvent>());
        }

        [Test]
        public void blocks_the_import_when_the_download_cannot_be_failed()
        {
            var failures = new List<string>();
            var tracked = Tracked();

            Subject(ContentLanguageVerifier.RejectionCategory, LanguageMessage, failOnMismatch: true, failImportSucceeds: false, failures, new List<IEvent>())
                .Import(tracked);

            Assert.That(failures, Has.Count.EqualTo(1));
            Assert.That(tracked.State, Is.EqualTo(TrackedDownloadState.ImportBlocked));
        }

        private TrackedDownload Tracked() => new TrackedDownload
        {
            DownloadClient = 1,
            State = TrackedDownloadState.ImportPending,
            DownloadItem = new DownloadClientItem
            {
                DownloadId = "download-1",
                Title = "Book",
                Status = DownloadItemStatus.Completed,
                OutputPath = new OsPath(_outputPath),
                DownloadClientInfo = new DownloadClientItemClientInfo { Id = 1, Name = "SABnzbd", Protocol = DownloadProtocol.Usenet }
            }
        };

        private CompletedDownloadService Subject(string category, string message, bool failOnMismatch, bool failImportSucceeds,
            List<string> failures, List<IEvent> events)
        {
            var rejection = new Rejection(message) { Category = category };
            var result = new ImportResult(new ImportDecision<LocalBook>(new LocalBook { Path = _outputPath }, rejection), message);

            var importService = Proxy<IDownloadedBooksImportService>((method, _) => method.Name switch
            {
                nameof(IDownloadedBooksImportService.ProcessPath) => new List<ImportResult> { result },
                nameof(IDownloadedBooksImportService.ProcessIncludedMedia) => new List<ImportResult>(),
                _ => throw new NotSupportedException(method.Name)
            });

            var failed = new RecordingFailedDownloadService(failures, failImportSucceeds);

            var config = Proxy<IConfigService>((method, _) => method.Name == "get_" + nameof(IConfigService.FailDownloadOnContentMismatch)
                ? failOnMismatch
                : throw new NotSupportedException(method.Name));

            return new CompletedDownloadService(
                Proxy<IEventAggregator>((_, args) => { events.Add((IEvent)args[0]); return null; }),
                Proxy<IHistoryService>((method, _) => method.Name == nameof(IHistoryService.FindByDownloadId)
                    ? new List<EntityHistory>()
                    : throw new NotSupportedException(method.Name)),
                Proxy<IProvideImportItemService>((_, args) => args[0]),
                importService,
                Proxy<IDownloadImportModeResolver>((method, args) => method.Name == nameof(IDownloadImportModeResolver.Resolve)
                    ? args[0]
                    : throw new NotSupportedException(method.Name)),
                Proxy<ITrackedDownloadAlreadyImported>((_, _) => false),
                LogManager.GetLogger(nameof(CompletedDownloadServiceContentMismatchFixture)),
                NoopDownloadClientFileSnapshotService.Instance,
                failed,
                config);
        }

        private sealed class RecordingFailedDownloadService : IFailedDownloadService
        {
            private readonly List<string> _failures;
            private readonly bool _succeeds;

            public RecordingFailedDownloadService(List<string> failures, bool succeeds)
            {
                _failures = failures;
                _succeeds = succeeds;
            }

            public bool FailImport(TrackedDownload trackedDownload, string message)
            {
                _failures.Add(message);
                if (_succeeds)
                {
                    trackedDownload.State = TrackedDownloadState.DownloadFailed;
                }

                return _succeeds;
            }

            public void MarkAsFailed(int historyId, bool skipRedownload = false) => throw new NotSupportedException();
            public void MarkAsFailed(string downloadId, bool skipRedownload = false) => throw new NotSupportedException();
            public void Check(TrackedDownload trackedDownload) => throw new NotSupportedException();
            public void ProcessFailed(TrackedDownload trackedDownload) => throw new NotSupportedException();
        }
    }
}
