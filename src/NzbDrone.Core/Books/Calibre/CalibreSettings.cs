using NzbDrone.Core.Datastore;

namespace NzbDrone.Core.Books.Calibre
{
    public class CalibreSettings : IEmbeddedDocument
    {
        public CalibreSettings()
        {
            Port = 8080;
        }

        public string Host { get; set; }
        public int Port { get; set; }
        public string UrlBase { get; set; }
        public string Username { get; set; }
        public string Password { get; set; }
        public string Library { get; set; }
        public string OutputFormat { get; set; }
        public int OutputProfile { get; set; }
        public bool UseSsl { get; set; }

        // Only write Chaptarr's genres to Calibre's Tags field when the Calibre book is first
        // created. Later metadata writes leave Calibre's tags alone so tags managed in Calibre
        // (for example Calibre-Web per-user restrictions) are never overwritten.
        public bool SetTagsOnAddOnly { get; set; }
    }
}
