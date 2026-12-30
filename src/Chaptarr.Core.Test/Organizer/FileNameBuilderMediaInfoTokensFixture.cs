using System;
using System.Collections.Generic;
using System.IO;
using NLog;
using NUnit.Framework;
using NzbDrone.Common.Cache;
using NzbDrone.Core.Blocklisting;
using NzbDrone.Core.Books;
using NzbDrone.Core.CustomFormats;
using NzbDrone.Core.History;
using NzbDrone.Core.MediaFiles;
using NzbDrone.Core.Organizer;
using NzbDrone.Core.Parser.Model;
using NzbDrone.Core.Qualities;

namespace Chaptarr.Core.Test.Organizer
{
    [TestFixture]
    public class FileNameBuilderMediaInfoTokensFixture
    {
        private class StubNamingConfigService : INamingConfigService
        {
            public NamingConfig GetConfig() => NamingConfig.Default;
            public void Save(NamingConfig namingConfig) { }
        }

        private class StubQualityDefinitionService : IQualityDefinitionService
        {
            public void Update(QualityDefinition qualityDefinition) => throw new NotImplementedException();
            public void UpdateMany(List<QualityDefinition> qualityDefinitions) => throw new NotImplementedException();
            public List<QualityDefinition> All() => throw new NotImplementedException();
            public QualityDefinition GetById(int id) => throw new NotImplementedException();
            public QualityDefinition Get(Quality quality) => new QualityDefinition(quality);
        }

        private class StubCustomFormatCalculationService : ICustomFormatCalculationService
        {
            public List<CustomFormat> ParseCustomFormat(RemoteBook remoteBook, long size) => new();
            public List<CustomFormat> ParseCustomFormat(BookFile bookFile, Author artist) => new();
            public List<CustomFormat> ParseCustomFormat(BookFile bookFile) => new();
            public List<CustomFormat> ParseCustomFormat(Blocklist blocklist, Author artist) => new();
            public List<CustomFormat> ParseCustomFormat(EntityHistory history, Author artist) => new();
            public List<CustomFormat> ParseCustomFormat(LocalBook localBook) => new();
        }

        private static string BuildFileName(string format, MediaInfoModel mediaInfo)
        {
            var builder = new FileNameBuilder(
                new StubNamingConfigService(),
                new StubQualityDefinitionService(),
                new CacheManager(),
                new StubCustomFormatCalculationService(),
                LogManager.GetCurrentClassLogger());

            var author = new Author { Name = "Brandon Sanderson" };
            var book = new Book { Author = author };
            var edition = new Edition { Title = "Mistborn", Book = book };

            var namingConfig = NamingConfig.Default;
            namingConfig.RenameBooks = true;
            namingConfig.StandardBookFormat = format;

            var bookFile = new BookFile
            {
                Path = "/downloads/mistborn.m4b",
                Quality = new QualityModel(Quality.M4B),
                MediaInfo = mediaInfo
            };

            return builder.BuildBookFileName(author, edition, bookFile, namingConfig, customFormats: new List<CustomFormat>());
        }

        [Test]
        public void should_omit_optional_bitrate_wrapper_when_bitrate_is_unknown()
        {
            var result = BuildFileName("{Book Title}/{Book Title}{ (MediaInfo AudioBitRate) }", new MediaInfoModel { AudioBitrate = 0 });

            Assert.That(result, Is.EqualTo(Path.Combine("Mistborn", "Mistborn")));
        }

        [Test]
        public void should_include_bitrate_when_known()
        {
            var result = BuildFileName("{Book Title}/{Book Title}{ (MediaInfo AudioBitRate) }", new MediaInfoModel { AudioBitrate = 64 });

            Assert.That(result, Is.EqualTo(Path.Combine("Mistborn", "Mistborn (64 kbps)")));
        }

        [Test]
        public void should_omit_optional_sample_rate_and_codec_wrappers_when_unknown()
        {
            var result = BuildFileName(
                "{Book Title}/{Book Title}{ [MediaInfo AudioCodec]}{ [MediaInfo AudioSampleRate]}",
                new MediaInfoModel());

            Assert.That(result, Is.EqualTo(Path.Combine("Mistborn", "Mistborn")));
        }
    }
}
