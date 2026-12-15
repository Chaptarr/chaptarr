using System;
using NzbDrone.Core.Datastore;

namespace NzbDrone.Core.Parser.Model
{
    public sealed record FileTagRead(int ReaderVersion, long Size, long ModifiedUtcTicks);

    public class MediaInfoModel : IEmbeddedDocument
    {
        public string AudioFormat { get; set; }
        public int AudioBitrate { get; set; }
        public int AudioChannels { get; set; }
        public int AudioBits { get; set; }
        public int AudioSampleRate { get; set; }
        public TimeSpan Duration { get; set; }
        public FileTagRead TagRead { get; set; }

        internal MediaInfoModel Clone() => (MediaInfoModel)MemberwiseClone();
    }
}
