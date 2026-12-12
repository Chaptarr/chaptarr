using NUnit.Framework;
using NzbDrone.Core.MediaFiles;
using NzbDrone.Core.Parser.Model;

namespace Chaptarr.Core.Test.MediaFiles
{
    [TestFixture]
    public class MediaInfoFormatterFixture
    {
        [Test]
        public void should_return_empty_bitrate_when_bitrate_is_zero()
        {
            Assert.That(MediaInfoFormatter.FormatAudioBitrate(new MediaInfoModel { AudioBitrate = 0 }), Is.Empty);
        }

        [Test]
        public void should_format_known_bitrate()
        {
            Assert.That(MediaInfoFormatter.FormatAudioBitrate(new MediaInfoModel { AudioBitrate = 128 }), Is.EqualTo("128 kbps"));
        }

        [Test]
        public void should_return_empty_sample_rate_when_sample_rate_is_zero()
        {
            Assert.That(MediaInfoFormatter.FormatAudioSampleRate(new MediaInfoModel { AudioSampleRate = 0 }), Is.Empty);
        }

        [Test]
        public void should_format_known_sample_rate()
        {
            Assert.That(MediaInfoFormatter.FormatAudioSampleRate(new MediaInfoModel { AudioSampleRate = 48000 }), Is.EqualTo("48kHz"));
        }
    }
}
