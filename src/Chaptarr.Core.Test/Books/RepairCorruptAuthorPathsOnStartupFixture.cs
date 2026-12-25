using System;
using System.Collections.Generic;
using System.IO;
using NLog;
using NUnit.Framework;
using NzbDrone.Core.Books;
using NzbDrone.Core.Books.Services;
using NzbDrone.Core.Lifecycle;
using NzbDrone.Core.Organizer;
using NzbDrone.Core.RootFolders;
using static Chaptarr.Core.Test.Common.InterfaceProxy;

namespace Chaptarr.Core.Test.Books
{
    [TestFixture]
    public class RepairCorruptAuthorPathsOnStartupFixture
    {
        private static readonly string Base = Path.Combine(Path.GetTempPath(), "removed-root");
        private static readonly string OldRoot = Path.Combine(Base, "old");
        private static readonly string NewRoot = Path.Combine(Base, "new");

        private static List<Author> Repair(Author author, params RootFolder[] roots)
        {
            return Repair(author, author, roots);
        }

        private static List<Author> Repair(Author author, Author current, params RootFolder[] roots)
        {
            var saved = new List<Author>();
            var authors = Proxy<IAuthorService>((method, args) => method.Name switch
            {
                nameof(IAuthorService.GetAllAuthors) => new List<Author> { author },
                nameof(IAuthorService.GetExistingAuthors) => current == null ? new List<Author>() : new List<Author> { current },
                nameof(IAuthorService.UpdateAuthor) => Save((Author)args[0]),
                _ => throw new NotImplementedException(method.Name)
            });
            var folders = new RootFolderService(null, null, null, null, LogManager.GetCurrentClassLogger());
            var rootFolders = Proxy<IRootFolderService>((method, args) => method.Name switch
            {
                nameof(IRootFolderService.All) => new List<RootFolder>(roots),
                nameof(IRootFolderService.GetBestRootFolder) => folders.GetBestRootFolder((string)args[0], (List<RootFolder>)args[1]),
                _ => throw new NotImplementedException(method.Name)
            });
            var names = Proxy<IBuildFileNames>((method, _) => author.Name);

            new RepairCorruptAuthorPathsOnStartup(authors, rootFolders, names, LogManager.GetCurrentClassLogger())
                .Handle(new ApplicationStartedEvent());
            return saved;

            Author Save(Author value)
            {
                saved.Add(value);
                return value;
            }
        }

        private static Author EbookAuthor(string root)
        {
            var path = Path.Combine(root, "Brian Freeman");
            return new Author { Id = 375, Name = "Brian Freeman", Path = path, EbookPath = path, EbookRootFolderPath = OldRoot };
        }

        [TestCase(FolderType.Ebook)]
        [TestCase(FolderType.Mixed)]
        public void should_follow_a_moved_author_when_its_old_root_was_removed(FolderType folderType)
        {
            var author = EbookAuthor(NewRoot);

            var saved = Repair(author, new RootFolder { Path = NewRoot, FolderType = folderType });

            Assert.That(saved, Has.Count.EqualTo(1));
            Assert.That(author.EbookRootFolderPath, Is.EqualTo(NewRoot));
            Assert.That(author.EbookPath, Is.EqualTo(Path.Combine(NewRoot, "Brian Freeman")));
            Assert.That(author.AudiobookRootFolderPath, Is.Null);
        }

        [Test]
        public void should_follow_a_nested_root_when_its_parent_root_was_removed()
        {
            var nestedRoot = Path.Combine(OldRoot, "nested");
            var author = EbookAuthor(nestedRoot);

            var saved = Repair(author, new RootFolder { Path = nestedRoot, FolderType = FolderType.Ebook });

            Assert.That(saved, Has.Count.EqualTo(1));
            Assert.That(author.EbookRootFolderPath, Is.EqualTo(nestedRoot));
            Assert.That(author.EbookPath, Is.EqualTo(Path.Combine(nestedRoot, "Brian Freeman")));
        }

        [Test]
        public void should_keep_a_root_that_is_still_configured()
        {
            var author = EbookAuthor(NewRoot);

            Repair(author, new RootFolder { Path = OldRoot, FolderType = FolderType.Ebook }, new RootFolder { Path = NewRoot, FolderType = FolderType.Ebook });

            Assert.That(author.EbookRootFolderPath, Is.EqualTo(OldRoot));
        }

        [Test]
        public void should_keep_a_root_chosen_after_the_authors_were_read()
        {
            var chosenRoot = Path.Combine(Base, "chosen");
            var current = EbookAuthor(chosenRoot);
            current.EbookRootFolderPath = chosenRoot;

            var saved = Repair(EbookAuthor(NewRoot),
                current,
                new RootFolder { Path = NewRoot, FolderType = FolderType.Ebook },
                new RootFolder { Path = chosenRoot, FolderType = FolderType.Ebook });

            Assert.That(saved, Is.Empty);
            Assert.That(current.EbookRootFolderPath, Is.EqualTo(chosenRoot));
        }

        [Test]
        public void should_skip_an_author_deleted_after_the_authors_were_read()
        {
            var saved = Repair(EbookAuthor(NewRoot), (Author)null, new RootFolder { Path = NewRoot, FolderType = FolderType.Ebook });

            Assert.That(saved, Is.Empty);
        }

        [TestCase(true, FolderType.Audiobook)]
        [TestCase(false, FolderType.Ebook)]
        public void should_not_guess_when_the_folder_is_not_in_a_compatible_root(bool moved, FolderType folderType)
        {
            var author = EbookAuthor(moved ? NewRoot : OldRoot);

            Repair(author, new RootFolder { Path = NewRoot, FolderType = folderType });

            Assert.That(author.EbookRootFolderPath, Is.EqualTo(OldRoot));
        }
    }
}
