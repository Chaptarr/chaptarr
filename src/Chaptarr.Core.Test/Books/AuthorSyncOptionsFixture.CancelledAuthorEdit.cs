using System.Collections.Generic;
using System.Threading.Tasks;
using Chaptarr.Api.V1.PendingImport;
using Chaptarr.Core.Test.Common;
using Microsoft.AspNetCore.Mvc;
using NUnit.Framework;
using NzbDrone.Core.Books;
using static Chaptarr.Core.Test.Common.InterfaceProxy;

namespace Chaptarr.Core.Test.Books
{
    public partial class AuthorSyncOptionsFixture
    {
        [Test]
        public void an_author_edit_cannot_store_cancelled_setup_from_its_earlier_read([Values] bool postgres, [Values] bool bulk)
        {
            DualDatabaseFixture.Run(postgres, database =>
            {
                var h = new Harness(database) { Available = false };
                var request = h.Request("audiobook", false);
                request.SearchForMissingBooks = true;
                h.Import(request);
                var pending = h.Pending.GetByProviderId("hc:123456");
                var queueRows = new PendingAuthorImportRepository(database, h.Events);
                var cancel = new PendingAuthorImportController(null, h.Pending, h.Authors, null, null, h.Roots, null, h.Logger);
                var intercepted = false;
                int authorId = 0;

                Set(h.Pending, "_repository", Proxy<IPendingAuthorImportRepository>((method, args) =>
                {
                    if (method.Name == nameof(IPendingAuthorImportRepository.TryDelete) && !intercepted)
                    {
                        var edited = h.AuthorRows.FindByHardcoverId(pending.ProviderId);
                        authorId = edited.Id;
                        Assert.That(edited.AddOptions?.SearchForMissingBooks, Is.True);
                        Assert.That(edited.AddOptions.AudiobookSetupPendingImportId, Is.EqualTo(pending.Id));
                        edited.Overview = "Reviewed description";
                        Set(h.Authors, "_authorRepository", Proxy<IAuthorRepository>((write, arguments) =>
                        {
                            if (!intercepted && write.Name == (bulk ? nameof(IAuthorRepository.UpdateMany) : nameof(IAuthorRepository.Update)))
                            {
                                intercepted = true;
                                var result = Task.Run(() => cancel.Cancel(pending.Id)).GetAwaiter().GetResult();
                                Assert.That(result.Result, Is.TypeOf<OkObjectResult>());
                                Assert.That(h.AuthorRows.Get(authorId).AddOptions, Is.Null);
                            }
                            return write.Invoke(h.AuthorRows, arguments);
                        }));
                        if (bulk) h.Authors.UpdateAuthors(new List<Author> { edited }, true);
                        else h.Authors.UpdateAuthor(edited);
                    }
                    return method.Invoke(queueRows, args);
                }));

                h.Available = true;
                h.ProcessPending();

                Assert.That(intercepted, Is.True, "The cancel must commit between the edit's read and write.");
                var saved = h.AuthorRows.Get(authorId);
                Assert.That(saved.Overview, Is.EqualTo("Reviewed description"));
                Assert.That(saved.AddOptions, Is.Null);
                saved.AddOptions = new AddAuthorOptions { SearchForMissingBooks = true };
                h.Authors.SetAddOptions(saved);
                Assert.That(h.AuthorRows.Get(authorId).AddOptions?.SearchForMissingBooks, Is.True, "Explicit setup saves still work.");
            });
        }
    }
}
