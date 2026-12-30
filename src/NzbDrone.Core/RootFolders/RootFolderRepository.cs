using System.Data;
using System.Linq;
using Dapper;
using NzbDrone.Common.Extensions;
using NzbDrone.Core.Datastore;
using NzbDrone.Core.MediaFiles;
using NzbDrone.Core.Messaging.Events;

namespace NzbDrone.Core.RootFolders
{
    public interface IRootFolderRepository : IBasicRepository<RootFolder>
    {
        void UpdateAndClearCalibreIds(RootFolder rootFolder);
        void ClearCalibreIds(string rootFolderPath);
    }

    public class RootFolderRepository : BasicRepository<RootFolder>, IRootFolderRepository
    {
        public RootFolderRepository(IMainDatabase database, IEventAggregator eventAggregator)
            : base(database, eventAggregator)
        {
        }

        protected override bool PublishModelEvents => true;

        // Calibre ids only mean something in their own library. Saving the change and dropping the old
        // ids in one transaction leaves no moment in which they could name another library's books.
        public void UpdateAndClearCalibreIds(RootFolder rootFolder)
        {
            using (var connection = _database.OpenConnection())
            using (var transaction = connection.BeginTransaction(IsolationLevel.ReadCommitted))
            {
                UpdateMany(new[] { rootFolder }, connection, transaction);
                ClearCalibreIds(rootFolder.Path, connection, transaction);
                transaction.Commit();
            }

            ModelUpdated(rootFolder);
        }

        public void ClearCalibreIds(string rootFolderPath)
        {
            using var connection = _database.OpenConnection();
            using var transaction = connection.BeginTransaction(IsolationLevel.ReadCommitted);
            ClearCalibreIds(rootFolderPath, connection, transaction);
            transaction.Commit();
        }

        private static void ClearCalibreIds(string rootFolderPath, IDbConnection connection, IDbTransaction transaction)
        {
            // Compare paths here, as SQL cannot reproduce every platform's path rules.
            var files = connection.Query<BookFile>(@"SELECT ""Id"", ""Path"" FROM ""BookFiles"" WHERE ""CalibreId"" > 0", transaction: transaction)
                .Where(file => file.Path.IsNotNullOrWhiteSpace() && rootFolderPath.IsParentPath(file.Path))
                .Select(file => new { file.Id })
                .ToList();
            connection.Execute(@"UPDATE ""BookFiles"" SET ""CalibreId"" = 0 WHERE ""Id"" = @Id", files, transaction);
        }

        public new void Delete(int id)
        {
            var model = Get(id);
            base.Delete(id);
            ModelDeleted(model);
        }
    }
}
