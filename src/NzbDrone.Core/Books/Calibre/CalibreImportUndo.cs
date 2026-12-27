using System.Collections.Generic;

namespace NzbDrone.Core.Books.Calibre
{
    // What one import changed in a Calibre library. It is undone when the import fails, and
    // completed once the database holds the new file.
    public class CalibreImportUndo
    {
        public CalibreSettings Settings { get; set; }
        public int CalibreId { get; set; }

        // The import created this Calibre book; undoing deletes the whole book.
        public bool CreatedBook { get; set; }

        // Formats an existing book did not have before the import, conversions included.
        public List<string> AddedFormats { get; set; } = new List<string>();

        // Copy of a format the import replaced in place, put back when the import is undone.
        public string ReplacedFormatBackup { get; set; }

        // The download stays until the database holds the new file, so no failure can lose it.
        public string SourcePath { get; set; }
        public bool DeleteSource { get; set; }
    }
}
