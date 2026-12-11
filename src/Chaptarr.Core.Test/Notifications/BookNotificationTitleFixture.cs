using NUnit.Framework;
using NzbDrone.Core.Books;
using NzbDrone.Core.MediaFiles;
using NzbDrone.Core.Notifications;
using NzbDrone.Core.Notifications.Discord;
using NzbDrone.Core.Notifications.Discord.Payloads;
using NzbDrone.Core.Notifications.Slack;
using NzbDrone.Core.Notifications.Slack.Payloads;
using static Chaptarr.Core.Test.Common.InterfaceProxy;

namespace Chaptarr.Core.Test.Notifications
{
    [TestFixture]
    public class BookNotificationTitleFixture
    {
        [TestCase("discord", "added", "Example Author - Example Book")]
        [TestCase("discord", "deleted", "Example Author - Example Book")]
        [TestCase("discord", "file deleted", "Example Author - Example Book - file deleted")]
        [TestCase("slack", "added", "Example Author - Example Book")]
        [TestCase("slack", "deleted", "Example Author - Example Book")]
        [TestCase("slack", "file deleted", "Example Author - Example Book - file deleted")]
        public void book_titles_show_author_and_book_names_only(string provider, string bookEvent, string expected)
        {
            var book = new Book { Title = "Example Book", Author = new Author { Name = "Example Author" } };
            string title = null;
            INotification notification = provider == "discord"
                ? new Discord(Proxy<IDiscordProxy>((_, args) => title = ((DiscordPayload)args[0]).Embeds[0].Title))
                    { Definition = new NotificationDefinition { Settings = new DiscordSettings() } }
                : new Slack(Proxy<ISlackProxy>((_, args) => title = ((SlackPayload)args[0]).Attachments[0].Title))
                    { Definition = new NotificationDefinition { Settings = new SlackSettings() } };

            switch (bookEvent)
            {
                case "added":
                    notification.OnBookAdded(book);
                    break;
                case "deleted":
                    notification.OnBookDelete(new BookDeleteMessage(book, false));
                    break;
                default:
                    notification.OnBookFileDelete(new BookFileDeleteMessage { Book = book, BookFile = new BookFile { Path = "/books/Example Book.m4b" } });
                    break;
            }

            Assert.That(title, Is.EqualTo(expected));
        }
    }
}
