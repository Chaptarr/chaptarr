using System.Linq;
using Dapper;
using NzbDrone.Core.Datastore;
using NzbDrone.Core.Messaging.Events;

namespace NzbDrone.Core.Http
{
    public interface ICachedHttpResponseRepository : IBasicRepository<CachedHttpResponse>
    {
        CachedHttpResponse FindByUrl(string url);
        void UpsertByUrl(CachedHttpResponse response);
    }

    public class CachedHttpResponseRepository : BasicRepository<CachedHttpResponse>, ICachedHttpResponseRepository
    {
        public CachedHttpResponseRepository(ICacheDatabase database,
                                            IEventAggregator eventAggregator)
            : base(database, eventAggregator)
        {
        }

        public CachedHttpResponse FindByUrl(string url)
        {
            return Query(x => x.Url == url).SingleOrDefault();
        }

        public void UpsertByUrl(CachedHttpResponse response)
        {
            using var connection = _database.OpenConnection();
            connection.Execute("""
                INSERT INTO "HttpResponse" ("Url", "LastRefresh", "Expiry", "Value", "StatusCode")
                VALUES (@Url, @LastRefresh, @Expiry, @Value, @StatusCode)
                ON CONFLICT ("Url") DO UPDATE SET
                    "LastRefresh" = excluded."LastRefresh",
                    "Expiry" = excluded."Expiry",
                    "Value" = excluded."Value",
                    "StatusCode" = excluded."StatusCode"
                """, new { response.Url, response.LastRefresh, response.Expiry, response.Value, response.StatusCode });
        }
    }
}
