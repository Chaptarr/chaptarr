using System;

namespace NzbDrone.Core.Exceptions
{
    public sealed class ExactAudiobookEditionException : Exception
    {
        public bool Conflict { get; }

        public ExactAudiobookEditionException(string work, string edition, string reason, bool conflict = true)
            : base($"Audiobook {work}, edition {edition}: {reason}")
        {
            Conflict = conflict;
        }
    }
}
