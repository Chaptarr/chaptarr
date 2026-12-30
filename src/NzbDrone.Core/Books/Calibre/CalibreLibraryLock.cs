using System;
using System.Threading;

namespace NzbDrone.Core.Books.Calibre
{
    // Imports, scans and deletions read a Calibre id and use it later, and author moves check for a library
    // before moving files. A root folder must not switch library in between, or the id would name one of
    // the new library's books.
    public class CalibreLibraryLock
    {
        public static readonly CalibreLibraryLock Shared = new CalibreLibraryLock();

        private readonly object _sync = new object();
        private readonly ThreadLocal<int> _depth = new ThreadLocal<int>();
        private int _uses;
        private int _version;
        private bool _changing;
        private int _changingThread;

        // Changes with every library change, after ids read earlier have become invalid.
        public int Version => Volatile.Read(ref _version);

        // Uses run alongside each other, and wait only for a library change.
        public IDisposable BeginUse()
        {
            // One use can start another on its own thread; waiting there would block both.
            if (_depth.Value == 0)
            {
                lock (_sync)
                {
                    // The change itself may call code that uses the library, such as an event handler.
                    while (_changing && _changingThread != Environment.CurrentManagedThreadId)
                    {
                        Monitor.Wait(_sync);
                    }

                    _uses++;
                }
            }

            _depth.Value++;
            return new Release(() =>
            {
                if (--_depth.Value > 0)
                {
                    return;
                }

                lock (_sync)
                {
                    _uses--;
                    Monitor.PulseAll(_sync);
                }
            });
        }

        // Holds back new uses while the current ones finish. Returns null when they take too long.
        public IDisposable TryBeginLibraryChange(TimeSpan timeout)
        {
            var deadline = DateTime.UtcNow + timeout;
            lock (_sync)
            {
                if (_changing)
                {
                    return null;
                }

                _changing = true;
                _changingThread = Environment.CurrentManagedThreadId;
                while (_uses > 0)
                {
                    var remaining = deadline - DateTime.UtcNow;
                    if (remaining <= TimeSpan.Zero)
                    {
                        EndLibraryChange();
                        return null;
                    }

                    Monitor.Wait(_sync, remaining);
                }

                return new Release(() =>
                {
                    Interlocked.Increment(ref _version);
                    EndLibraryChange();
                });
            }
        }

        private void EndLibraryChange()
        {
            lock (_sync)
            {
                _changing = false;
                Monitor.PulseAll(_sync);
            }
        }

        private sealed class Release : IDisposable
        {
            private Action _release;

            public Release(Action release) => _release = release;

            public void Dispose() => Interlocked.Exchange(ref _release, null)?.Invoke();
        }
    }
}
