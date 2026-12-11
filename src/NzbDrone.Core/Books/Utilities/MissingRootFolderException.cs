using System;

namespace NzbDrone.Core.Books
{
    /// <summary>
    /// The author has no root folder for the media type a file needs, so there is nowhere to put it.
    /// Derives from <see cref="ArgumentException"/> so existing callers that catch that still work.
    /// </summary>
    public class MissingRootFolderException : ArgumentException
    {
        public MissingRootFolderException(Author author, BookMediaType mediaType)
            : this(BuildReason(author, mediaType), mediaType)
        {
        }

        private MissingRootFolderException(string reason, BookMediaType mediaType)
            : base(reason, "author")
        {
            Reason = reason;
            MediaType = mediaType;
        }

        public BookMediaType MediaType { get; }

        /// <summary>
        /// The user-facing reason, without ArgumentException's parameter-name suffix.
        /// </summary>
        public string Reason { get; }

        private static string BuildReason(Author author, BookMediaType mediaType)
        {
            var type = mediaType == BookMediaType.Ebook ? "ebook" : "audiobook";
            var who = string.IsNullOrWhiteSpace(author?.Name) ? "The author" : $"Author '{author.Name}'";

            return $"{who} has no {type} root folder. Set an {type} root folder for the author (or a default {type} root folder) and import again.";
        }
    }
}
