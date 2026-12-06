using NUnit.Framework;
using NzbDrone.Common.Instrumentation;

namespace Chaptarr.Core.Test.Common
{
    [TestFixture]
    public class LogRedactionBoundaryFixture
    {
        [TestCase("https://books.example/rest/ping?u=one&p=two&u=three&p=four", "https://books.example/rest/ping?u=(removed)&p=(removed)&u=(removed)&p=(removed)")]
        [TestCase("https://books.example/rest/rest/ping?p=one&amp;u=two", "https://books.example/rest/rest/ping?p=(removed)&amp;u=(removed)")]
        [TestCase("https://books.example/rest/ping?u=\"one two\"&p='three four'", "https://books.example/rest/ping?u=\"(removed)\"&p='(removed)'")]
        [TestCase("https://books.example/search?u=keep&p=2", "https://books.example/search?u=keep&p=2")]
        [TestCase("https://books.example/rest/ping?u=one https://books.example/search?u=keep&p=2", "https://books.example/rest/ping?u=(removed) https://books.example/search?u=keep&p=2")]
        [TestCase("Token of Love - key moments of a life", "Token of Love - key moments of a life")]
        [TestCase("/books/Token of Love/x@y.mp3", "/books/Token of Love/x@y.mp3")]
        [TestCase("user interface: 3 books, key evidence retained", "user interface: 3 books, key evidence retained")]
        [TestCase("https://books.example/rest/ping https://books.example/rest/x", "https://books.example/rest/ping https://books.example/rest/x")]
        public void preserve_diagnostics_and_bound_short_credentials_to_their_protocol(string input, string expected)
        {
            Assert.That(CleanseLogMessage.Cleanse(input), Is.EqualTo(expected));
        }
    }
}
