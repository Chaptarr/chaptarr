using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Reflection;
using Dapper;
using NzbDrone.Core.Datastore;
using NzbDrone.Core.MetadataSource;
using NzbDrone.Core.MediaFiles;
using NzbDrone.Core.Messaging.Events;
using NzbDrone.Core.Qualities;

namespace NzbDrone.Core.Books
{
    public sealed class BookSearchTarget
    {
        public int BookId { get; set; }
        public int AuthorId { get; set; }
    }

    public sealed class AuthorBookCount
    {
        public int AuthorId { get; set; }
        public int BookCount { get; set; }
    }

		    public interface IBookRepository : IBasicRepository<Book>
		    {
		        List<Book> GetBooks(int authorId);
        List<Book> GetImportListBookIdentities();
                List<int> GetLibraryBookIds(IEnumerable<int> bookIds = null) => throw new NotImplementedException();
                // Tolerant lookup for drifting snapshots; unlike Get, missing rows are expected.
                IEnumerable<Book> FindExisting(IEnumerable<int> ids) => throw new NotImplementedException();
		        List<Book> GetLastBooks(IEnumerable<int> authorIds);
		        List<Book> GetNextBooks(IEnumerable<int> authorIds);
		        List<Book> GetBooksByAuthorId(int authorId);
        List<Book> GetBooksByMediaType(BookMediaType mediaType) => throw new NotImplementedException();
        IReadOnlySet<BookMediaType> GetMediaTypesByAuthor(int authorId) => throw new NotImplementedException();
        List<Book> GetBooksByAuthorIds(IEnumerable<int> authorIds, BookMediaType mediaType) => throw new NotImplementedException();
        List<AuthorBookCount> GetBookCountsByAuthor(BookMediaType mediaType) => throw new NotImplementedException();
		        List<Book> GetBooksForRefresh(int authorId, IEnumerable<string> providerIds);
		        List<Book> GetBooksByFileIds(IEnumerable<int> fileIds);

		        Book FindByIsbn(string isbn);
		        Book FindByAsin(string asin);
		        Book FindByProviderIds(string hardcoverBookId = null, string goodreadsBookId = null, string openLibraryWorkId = null);
		        Book FindByProviderIdAndMediaType(string provider, string providerId, BookMediaType mediaType);
		        List<Book> FindAllByProviderIdAndMediaType(string provider, string providerId, BookMediaType mediaType);
        Dictionary<string, List<int>> FindIdsByProviderIds(string provider, IEnumerable<string> ids) => throw new NotImplementedException();
		        List<Book> FindBySlug(string titleSlug);
        List<Book> FindTitleSlugConflicts(IEnumerable<string> slugs, IDbConnection connection = null, IDbTransaction transaction = null);
		        List<BookSearchTarget> GetMissingBookSearchTargets(BookMediaType? mediaType, int? authorId) => throw new NotImplementedException();
		        List<BookSearchTarget> GetCutoffUnmetSearchTargets(List<QualitiesBelowCutoff> qualitiesBelowCutoff, BookMediaType? mediaType, int? authorId) => throw new NotImplementedException();
		        PagingSpec<Book> BooksWithoutFiles(PagingSpec<Book> pagingSpec);
		        PagingSpec<Book> BooksWhereCutoffUnmet(PagingSpec<Book> pagingSpec, List<QualitiesBelowCutoff> qualitiesBelowCutoff);
	        List<Book> BooksBetweenDates(DateTime startDate, DateTime endDate, bool includeUnmonitored);
	        List<Book> AuthorBooksBetweenDates(Author author, DateTime startDate, DateTime endDate, bool includeUnmonitored);
        void SetMonitored(IEnumerable<int> ids, bool monitored);
        void SetMonitoring(IList<Book> books) => throw new NotImplementedException();
        void UpdateManyAtomic(IList<Book> books, Action<IDbConnection, IDbTransaction> writeRelated);
        void DeleteManyAtomic(IEnumerable<int> ids, IEnumerable<int> deletedFileIds = null);
        List<Book> GetAuthorBooksWithFiles(Author author);
        List<Book> GetBooksBySeries(int seriesId);
	        void UpdateMonitoringByAuthorAndMediaType(int authorId, BookMediaType mediaType, bool monitored, IEnumerable<int> exceptBookIds = null);
            void SetAuthorId(Book book) => throw new NotImplementedException();
            void SetAuthorId(IList<Book> books) => throw new NotImplementedException();
	        BookBucketResource GetBookBuckets(string sortKey, string sortDirection, bool includeUnmonitored = false, string mediaType = null, bool? downloaded = null);
	        BookBucketResource GetBookBuckets(string sortKey, string sortDirection, bool includeUnmonitored, string mediaType, bool? downloaded, bool? monitored, bool? missing = null, bool? wanted = null, bool? library = null) => GetBookBuckets(sortKey, sortDirection, includeUnmonitored, mediaType, downloaded);
	        PagedBookResource GetBooksPaged(int offset, int pageSize, string sortKey, string sortDirection, bool includeUnmonitored = false, string mediaType = null, bool? downloaded = null);
	        PagedBookResource GetBooksPaged(int offset, int pageSize, string sortKey, string sortDirection, bool includeUnmonitored, string mediaType, bool? downloaded, bool? monitored, bool? missing = null, bool? wanted = null, bool? library = null) => GetBooksPaged(offset, pageSize, sortKey, sortDirection, includeUnmonitored, mediaType, downloaded);
	        List<int> GetBookIds(bool includeUnmonitored = false, string mediaType = null, bool? downloaded = null, bool? monitored = null, bool? missing = null, bool? wanted = null, bool? library = null, bool searchEligibleOnly = false, bool ordered = false, string sortKey = null, string sortDirection = null) => throw new NotImplementedException();
	    }

    public class BookRepository : BasicRepository<Book>, IBookRepository
    {
        private List<PropertyInfo> _updatePropertiesWithoutAuthorId;

        public BookRepository(IMainDatabase database, IEventAggregator eventAggregator)
            : base(database, eventAggregator)
        {
        }

        protected override List<PropertyInfo> GetUpdateProperties()
        {
            return _updatePropertiesWithoutAuthorId ??= base.GetUpdateProperties()
                .Where(property => property.Name != nameof(Book.AuthorId))
                .ToList();
        }

        public void UpdateManyAtomic(IList<Book> books, Action<IDbConnection, IDbTransaction> writeRelated)
        {
            using var connection = _database.OpenConnection();
            using var transaction = connection.BeginTransaction(IsolationLevel.ReadCommitted);
            var updated = base.UpdateMany(books, connection, transaction);
            if (updated != books.Count)
            {
                throw new ModelConflictException(typeof(Book), 0, "Books changed before their update could be saved.");
            }

            writeRelated(connection, transaction);
            transaction.Commit();
        }

        public void DeleteManyAtomic(IEnumerable<int> ids, IEnumerable<int> deletedFileIds = null)
        {
            var bookIds = ids.Distinct().ToArray();
            if (bookIds.Length == 0) return;

            using var connection = _database.OpenConnection();
            using var transaction = connection.BeginTransaction(IsolationLevel.ReadCommitted);
            foreach (var deletedFiles in (deletedFileIds ?? Enumerable.Empty<int>()).Distinct().Chunk(SqliteVariableLimit.MaxParameters))
            {
                var filePredicate = _database.DatabaseType == DatabaseType.PostgreSQL ? "= ANY(@ids)" : "IN @ids";
                connection.Execute($"DELETE FROM \"BookFiles\" WHERE \"Id\" {filePredicate}", new { ids = deletedFiles }, transaction);
            }
            foreach (var chunk in bookIds.Chunk(_database.DatabaseType == DatabaseType.SQLite ? SqliteVariableLimit.MaxParameters : bookIds.Length))
            {
                var predicate = _database.DatabaseType == DatabaseType.PostgreSQL ? "= ANY(@ids)" : "IN @ids";
                var editions = $"SELECT \"Id\" FROM \"Editions\" WHERE \"BookId\" {predicate}";
                var parameters = new { ids = chunk };
                // Only files confirmed by the deletion executor can lose their records.
                // Anything left must remain visible even when its book is removed.
                connection.Execute($"UPDATE \"BookFiles\" SET \"EditionId\" = 0 WHERE \"EditionId\" IN ({editions})", parameters, transaction);
                connection.Execute($"DELETE FROM \"Editions\" WHERE \"BookId\" {predicate}", parameters, transaction);
                base.DeleteMany(chunk, connection, transaction);
            }

            transaction.Commit();
        }

        public void SetAuthorId(Book book)
        {
            if (book == null)
            {
                return;
            }

            SetAuthorId(new List<Book> { book });
        }

        public void SetAuthorId(IList<Book> books)
        {
            var safeBooks = books?.Where(book => book != null).ToList();
            if (safeBooks?.Any() != true)
            {
                return;
            }

            using var connection = _database.OpenConnection();
            using var transaction = connection.BeginTransaction(IsolationLevel.ReadCommitted);
            var writer = new LibraryIdentityWriter(connection, transaction, _database.DatabaseType, null);
            foreach (var group in safeBooks.GroupBy(book => book.AuthorId))
                writer.ReassignBooks(group.Select(book => book.Id).ToArray(), group.Key);
            transaction.Commit();
        }

        public IEnumerable<Book> FindExisting(IEnumerable<int> ids)
        {
            return FindMany(ids);
        }

        public List<Book> GetImportListBookIdentities()
        {
            // This snapshot resolves ownership only. Import-list writes reload their selected rows.
            return _database.Query<Book>(@"SELECT ""Id"", ""AuthorId"", ""MediaType"", ""Title"",
                ""HardcoverBookId"", ""GoodreadsWorkId"", ""OpenLibraryWorkId"", ""ProviderIds"",
                ""GoodreadsBookId"", ""OpenLibraryEditionId"", ""GoogleBooksId"", ""ASIN"", ""AudibleASIN"", ""ISBN10"", ""ISBN13""
                FROM ""Books""").ToList();
        }

        public List<Book> GetBooks(int authorId)
        {
            return Query(s => s.AuthorId == authorId);
        }

        public List<int> GetLibraryBookIds(IEnumerable<int> bookIds = null)
        {
            var requestedBookIds = bookIds?.Distinct().ToArray();
            if (requestedBookIds != null && requestedBookIds.Length == 0)
            {
                return new List<int>();
            }

            var databaseType = _database.DatabaseType;
            var bookIdPredicate = requestedBookIds == null ? null : databaseType == DatabaseType.PostgreSQL ? "= ANY(@BookIds)" : "IN @BookIds";
            var sql = $@"SELECT b.""Id"" FROM ""Books"" b WHERE {BuildLibraryBookClause("b", bookIdPredicate)}";

            if (requestedBookIds == null)
            {
                return _database.Query<int>(sql).ToList();
            }

            if (databaseType == DatabaseType.PostgreSQL)
            {
                return _database.Query<int>(sql, new { BookIds = requestedBookIds }).ToList();
            }

            var matchingBookIds = new List<int>();
            foreach (var batch in requestedBookIds.Chunk(SqliteVariableLimit.MaxParameters))
            {
                matchingBookIds.AddRange(_database.Query<int>(sql, new { BookIds = batch }).ToList());
            }

            return matchingBookIds;
        }

	        public List<Book> GetLastBooks(IEnumerable<int> authorIds)
	        {
	            if (authorIds == null)
	            {
	                return new List<Book>();
	            }

	            var authorIdList = authorIds.Distinct().ToList();
	            if (!authorIdList.Any())
	            {
	                return new List<Book>();
	            }

	            var now = DateTime.UtcNow;
	            if (_database.DatabaseType == DatabaseType.SQLite && authorIdList.Count > SqliteVariableLimit.MaxParameters)
	            {
	                var books = new List<Book>();
	                foreach (var chunkIds in authorIdList.Chunk(SqliteVariableLimit.MaxParameters))
	                {
	                    books.AddRange(GetLastBooks(chunkIds, now));
	                }

	                return books.DistinctBy(b => b.Id).ToList();
	            }

	            return GetLastBooks(authorIdList, now);

	            List<Book> GetLastBooks(IEnumerable<int> ids, DateTime asOfUtc)
	            {
	                var idsArray = ids as int[] ?? ids.ToArray();

	                var ranked = Builder()
	                    .Select("\"Books\".\"Id\" as id")
	                    .Select("ROW_NUMBER() OVER (PARTITION BY \"Books\".\"AuthorId\" ORDER BY \"Books\".\"ReleaseDate\" DESC, \"Books\".\"Id\" ASC) as row_number")
	                    .Where<Book>(x => Enumerable.Contains(idsArray, x.AuthorId) && x.ReleaseDate < asOfUtc)
	                    .AddSelectTemplate(typeof(Book));

	                var outer = Builder()
	                    .Join($"({ranked.RawSql}) ranked on ranked.id = \"Books\".\"Id\" and ranked.row_number = 1")
	                    .AddParameters(ranked.Parameters);

	                return Query(outer);
	            }
	        }

	        public List<Book> GetNextBooks(IEnumerable<int> authorIds)
	        {
	            if (authorIds == null)
	            {
	                return new List<Book>();
	            }

	            var authorIdList = authorIds.Distinct().ToList();
	            if (!authorIdList.Any())
	            {
	                return new List<Book>();
	            }

	            var now = DateTime.UtcNow;
	            if (_database.DatabaseType == DatabaseType.SQLite && authorIdList.Count > SqliteVariableLimit.MaxParameters)
	            {
	                var books = new List<Book>();
	                foreach (var chunkIds in authorIdList.Chunk(SqliteVariableLimit.MaxParameters))
	                {
	                    books.AddRange(GetNextBooks(chunkIds, now));
	                }

	                return books.DistinctBy(b => b.Id).ToList();
	            }

	            return GetNextBooks(authorIdList, now);

	            List<Book> GetNextBooks(IEnumerable<int> ids, DateTime asOfUtc)
	            {
	                var idsArray = ids as int[] ?? ids.ToArray();

	                var ranked = Builder()
	                    .Select("\"Books\".\"Id\" as id")
	                    .Select("ROW_NUMBER() OVER (PARTITION BY \"Books\".\"AuthorId\" ORDER BY \"Books\".\"ReleaseDate\" ASC, \"Books\".\"Id\" ASC) as row_number")
	                    .Where<Book>(x => Enumerable.Contains(idsArray, x.AuthorId) && x.ReleaseDate > asOfUtc)
	                    .AddSelectTemplate(typeof(Book));

	                var outer = Builder()
	                    .Join($"({ranked.RawSql}) ranked on ranked.id = \"Books\".\"Id\" and ranked.row_number = 1")
	                    .AddParameters(ranked.Parameters);

	                return Query(outer);
	            }
	        }

        public Dictionary<string, List<int>> FindIdsByProviderIds(string provider, IEnumerable<string> ids)
        {
            var columns = provider switch
            {
                "hc" => new[] { "HardcoverBookId" },
                "gr" => new[] { "GoodreadsWorkId" },
                "ol" => new[] { "OpenLibraryEditionId", "OpenLibraryWorkId" },
                "gb" => new[] { "GoogleBooksId" },
                "az" => new[] { "ASIN", "AudibleASIN" },
                _ => Array.Empty<string>()
            };
            var values = ids.Distinct().ToArray();
            var result = values.ToDictionary(id => id, _ => new List<int>());
            if (columns.Length == 0 || values.Length == 0)
            {
                return result;
            }

            using var connection = _database.OpenConnection();
            foreach (var chunk in values.Chunk(_database.DatabaseType == DatabaseType.SQLite ? SqliteVariableLimit.MaxParameters : values.Length))
            {
                var inClause = _database.DatabaseType == DatabaseType.PostgreSQL ? "= ANY(@ids)" : "IN @ids";
                // Separate indexed branches avoid a media-type scan; both formats are needed by the lookup response.
                var sql = string.Join(" UNION ", columns.Select(column =>
                    $"SELECT \"Id\", \"{column}\" AS \"ProviderId\" FROM \"Books\" WHERE \"{column}\" {inClause}"));
                foreach (var match in connection.Query<(int Id, string ProviderId)>(sql, new { ids = chunk }))
                {
                    result[match.ProviderId].Add(match.Id);
                }
            }

            return result;
        }

        public IReadOnlySet<BookMediaType> GetMediaTypesByAuthor(int authorId)
        {
            using var connection = _database.OpenConnection();
            return connection.Query<BookMediaType>(
                "SELECT DISTINCT \"MediaType\" FROM \"Books\" WHERE \"AuthorId\" = @authorId", new { authorId }).ToHashSet();
        }

        public List<Book> GetBooksByAuthorId(int authorId)
        {
            return Query(s => s.AuthorId == authorId);
        }

        public List<Book> GetBooksByMediaType(BookMediaType mediaType)
        {
            return Query(s => s.MediaType == mediaType);
        }

        public List<Book> GetBooksByAuthorIds(IEnumerable<int> authorIds, BookMediaType mediaType)
        {
            var idsArray = authorIds?.Distinct().ToArray() ?? Array.Empty<int>();
            if (idsArray.Length == 0)
            {
                return new List<Book>();
            }

            return Query(Builder().Where<Book>(x => Enumerable.Contains(idsArray, x.AuthorId) && x.MediaType == mediaType));
        }

        public List<AuthorBookCount> GetBookCountsByAuthor(BookMediaType mediaType)
        {
            var sql = $"SELECT \"AuthorId\", COUNT(*) AS \"BookCount\" FROM \"{_table}\" WHERE \"MediaType\" = @mediaType GROUP BY \"AuthorId\"";
            using (var conn = _database.OpenConnection())
            {
                return conn.Query<AuthorBookCount>(sql, new { mediaType = (int)mediaType }).ToList();
            }
        }

			        public List<Book> GetBooksForRefresh(int authorId, IEnumerable<string> providerIds)
			        {
			            // Refresh must be author-scoped. Provider-ID lookups are handled downstream by the
			            // remote->local matching logic; including global provider matches here can cause
			            // co-authored books to "ping-pong" between authors during refresh.
			            return Query(a => a.AuthorId == authorId);
			        }

	        public List<Book> GetBooksByFileIds(IEnumerable<int> fileIds)
	        {
	            if (fileIds == null)
	            {
	                return new List<Book>();
	            }

	            var fileIdList = fileIds.Distinct().ToList();
	            if (!fileIdList.Any())
	            {
	                return new List<Book>();
	            }

	            if (_database.DatabaseType == DatabaseType.SQLite && fileIdList.Count > SqliteVariableLimit.MaxParameters)
	            {
	                var books = new List<Book>();
	                foreach (var chunkIds in fileIdList.Chunk(SqliteVariableLimit.MaxParameters))
	                {
	                    var idsArray = chunkIds as int[] ?? chunkIds.ToArray();

		                    books.AddRange(Query(new SqlBuilder(_database.DatabaseType)
		                            .Join<Book, Edition>((b, e) => b.Id == e.BookId)
		                            .Join<Edition, BookFile>((l, r) => l.Id == r.EditionId)
		                            .Where<BookFile>(f => Enumerable.Contains(idsArray, f.Id)))
		                        .DistinctBy(x => x.Id));
		                }

	                return books.DistinctBy(x => x.Id).ToList();
	            }

	            return Query(new SqlBuilder(_database.DatabaseType)
	                         .Join<Book, Edition>((b, e) => b.Id == e.BookId)
	                         .Join<Edition, BookFile>((l, r) => l.Id == r.EditionId)
	                         .Where<BookFile>(f => fileIdList.Contains(f.Id)))
	                .DistinctBy(x => x.Id)
	                .ToList();
	        }

	        public Book FindByProviderIds(string hardcoverBookId = null, string goodreadsBookId = null, string openLibraryWorkId = null)
	        {
	            var query = All().AsQueryable();

            if (!string.IsNullOrEmpty(hardcoverBookId))
            {
                query = query.Where(s => s.HardcoverBookId == hardcoverBookId);
            }

            if (!string.IsNullOrEmpty(goodreadsBookId))
            {
                query = query.Where(s => s.GoodreadsBookId == goodreadsBookId);
            }

            if (!string.IsNullOrEmpty(openLibraryWorkId))
            {
                query = query.Where(s => s.OpenLibraryWorkId == openLibraryWorkId);
            }

	            return query.FirstOrDefault();
	        }

			        public Book FindByProviderIdAndMediaType(string provider, string providerId, BookMediaType mediaType)
			        {
			            var matches = FindAllByProviderIdAndMediaType(provider, providerId, mediaType);
			            if (matches.Count == 0)
			            {
			                return null;
			            }

			            // Deterministic selection: prefer non-narrator variants, then lowest Id.
			            return matches.FirstOrDefault();
			        }

		        public List<Book> FindAllByProviderIdAndMediaType(string provider, string providerId, BookMediaType mediaType)
		        {
		            if (string.IsNullOrWhiteSpace(provider) || string.IsNullOrWhiteSpace(providerId))
		            {
		                return new List<Book>();
		            }

		            provider = provider.Trim().ToLowerInvariant();
		            providerId = providerId.Trim();

		            List<Book> matches;
		            switch (provider)
		            {
		                case "hc":
		                    matches = Query(b => b.HardcoverBookId == providerId && b.MediaType == mediaType);
		                    break;
		                case "gr":
		                    matches = Query(b => (b.GoodreadsBookId == providerId || b.GoodreadsWorkId == providerId) && b.MediaType == mediaType);
		                    break;
		                case "ol":
		                    matches = Query(b => (b.OpenLibraryEditionId == providerId || b.OpenLibraryWorkId == providerId) && b.MediaType == mediaType);
		                    break;
		                case "gb":
		                    matches = Query(b => b.GoogleBooksId == providerId && b.MediaType == mediaType);
		                    break;
		                case "az":
                    {
                        var normalizedAz = providerId.Contains(":")
                            ? ProviderIdHelper.Normalize(providerId, "az")
                            : ProviderIdHelper.WithPrefix("az", providerId);

                        var asin = ProviderIdHelper.StripPrefix(normalizedAz);
                        matches = Query(b =>
                            (b.ASIN == asin ||
                             b.AudibleASIN == asin) &&
                            b.MediaType == mediaType);
                    }
                    break;
                case "isbn":
                    {
                        var isbn = ProviderIdHelper.StripPrefix(providerId)?.Replace("-", string.Empty).Replace(" ", string.Empty);
                        matches = Query(b =>
                            (b.ISBN13 == isbn ||
                             b.ISBN10 == isbn) &&
                            b.MediaType == mediaType);
                    }
                    break;
                default:
                    return new List<Book>();
		            }

		            if (matches == null || matches.Count == 0)
		            {
		                return new List<Book>();
		            }

			            return matches
			                .Where(b => b != null)
			                .OrderBy(b => b.Id)
			                .ToList();
			        }

	        public Book FindByIsbn(string isbn)
	        {
	            if (string.IsNullOrWhiteSpace(isbn))
	            {
	                return null;
	            }

	            var matches = Query(b => b.ISBN13 == isbn || b.ISBN10 == isbn);
	            if (matches == null || matches.Count == 0)
	            {
	                return null;
	            }

                return matches
                    .Where(b => b != null)
                    .OrderBy(b => b.Id)
                    .FirstOrDefault();
		        }

	        public Book FindByAsin(string asin)
	        {
	            if (string.IsNullOrWhiteSpace(asin))
	            {
	                return null;
	            }

	            var matches = Query(b => b.ASIN == asin || b.AudibleASIN == asin);
	            if (matches == null || matches.Count == 0)
	            {
	                return null;
	            }

                return matches
                    .Where(b => b != null)
                    .OrderBy(b => b.Id)
                    .FirstOrDefault();
		        }

        private string SlugKey => _database.DatabaseType == DatabaseType.PostgreSQL
            ? "lower(\"Books\".\"TitleSlug\") COLLATE \"C\"" : "lower(\"Books\".\"TitleSlug\")";

        public List<Book> FindBySlug(string titleSlug)
        {
            // The leading index column is the media side; an unscoped link can return both.
            return Query(Builder().Where($"\"Books\".\"MediaType\" IN ({(int)BookMediaType.Audiobook}, {(int)BookMediaType.Ebook}) AND {SlugKey} = @slug",
                new { slug = titleSlug?.ToLowerInvariant() }));
        }

        public List<Book> FindTitleSlugConflicts(IEnumerable<string> slugs, IDbConnection connection = null, IDbTransaction transaction = null)
        {
            var matches = new Dictionary<int, Book>();
            // Exact slug plus its numeric-suffix range; no whole-catalog materialization.
            foreach (var chunk in slugs.Distinct(StringComparer.Ordinal).Chunk(SqliteVariableLimit.MaxParameters / 3))
            {
                var predicates = new List<string>();
                var parameters = new DynamicParameters();
                for (var i = 0; i < chunk.Length; i++)
                {
                    parameters.Add($"slug{i}", chunk[i]);
                    parameters.Add($"start{i}", chunk[i] + "_0");
                    parameters.Add($"end{i}", chunk[i] + "_:");
                    // SQL LENGTH counts characters on both engines, unlike UTF-16 string.Length.
                    var suffix = $"substr({SlugKey}, LENGTH(@slug{i}) + 2)";
                    var numericSuffix = _database.DatabaseType == DatabaseType.PostgreSQL
                        ? $"{suffix} ~ '^[0-9]+$'"
                        : $"{suffix} <> '' AND {suffix} NOT GLOB '*[^0-9]*'";
                    predicates.Add($"(\"MediaType\" IN ({(int)BookMediaType.Audiobook}, {(int)BookMediaType.Ebook}) AND {SlugKey} = @slug{i}) OR (\"MediaType\" IN ({(int)BookMediaType.Audiobook}, {(int)BookMediaType.Ebook}) AND {SlugKey} >= @start{i} AND {SlugKey} < @end{i} AND {numericSuffix})");
                }
                var sql = $"SELECT \"Id\", \"AuthorId\", \"MediaType\", \"TitleSlug\" FROM \"Books\" WHERE {string.Join(" OR ", predicates)}";
                var rows = connection == null ? _database.Query<Book>(sql, parameters) : connection.Query<Book>(sql, parameters, transaction);
                foreach (var book in rows) matches[book.Id] = book;
            }
            return matches.Values.ToList();
        }

        // The resource displays the monitored edition's date, falling back to the book's date.
        private static string DisplayReleaseDate(string editionDate) =>
            $@"COALESCE({editionDate}, ""Books"".""ReleaseDate"")";

        // Check the selected edition in either mode. Only an automatic book can use another edition.
        // For the monitored edition, EditionPinPolicy.IsProtected treats ManualAdd or !AnyEditionOk as a pin.
        private static string ReleasedForWanted() => $@"(
            EXISTS (
                SELECT 1 FROM ""Editions"" selected
                WHERE selected.""BookId"" = ""Books"".""Id"" AND selected.""Monitored"" = TRUE
                  AND {DisplayReleaseDate(@"selected.""ReleaseDate""")} <= @releaseCutoff)
            OR (""Books"".""AnyEditionOk"" = TRUE
                AND NOT EXISTS (
                    SELECT 1 FROM ""Editions"" pin
                    WHERE pin.""BookId"" = ""Books"".""Id""
                      AND pin.""Monitored"" = TRUE AND pin.""ManualAdd"" = TRUE)
                AND EXISTS (
                    SELECT 1 FROM ""Editions"" candidate
                    WHERE candidate.""BookId"" = ""Books"".""Id""
                      AND candidate.""ReadingFormatId"" = CASE ""Books"".""MediaType""
                          WHEN {(int)BookMediaType.Audiobook} THEN {EditionReadingFormat.NativeFor(BookMediaType.Audiobook)}
                          WHEN {(int)BookMediaType.Ebook} THEN {EditionReadingFormat.NativeFor(BookMediaType.Ebook)}
                      END
                      AND {DisplayReleaseDate(@"candidate.""ReleaseDate""")} <= @releaseCutoff)))";

        private string BookPageSortExpression(string sortKey, string editionTitle, string editionDate)
        {
            var key = TableMapping.Mapper.GetSortKey(sortKey);
            if (!TableMapping.Mapper.IsValidSortKey(sortKey) || key.Table is not (null or "Books")) return null;
            return key.Column switch
            {
                nameof(Book.Title) => EffectiveFilingKey(editionTitle),
                nameof(Book.ReleaseDate) => DisplayReleaseDate(editionDate),
                _ => null
            };
        }

        // Keep the selected edition for sorting. The file anti-join avoids estimating almost no rows for the page.
        private SqlBuilder BooksWithoutFilesBuilder(DateTime currentTime) => Builder()
            .Join<Book, Author>((l, r) => l.AuthorId == r.Id)
            .Join<Book, Edition>((b, e) => b.Id == e.BookId)
            .Where<Edition>(e => e.Monitored == true)
            .Where(@"NOT EXISTS (SELECT 1 FROM ""BookFiles"" f WHERE f.""EditionId"" = ""Editions"".""Id"")")
            .Where(ReleasedForWanted(), new { releaseCutoff = currentTime });

        // A semi-join answers "does this book have a monitored edition without files" without
        // materialising and sorting one row per edition just to count distinct books.
        private SqlBuilder BooksWithoutFilesCountBuilder(DateTime currentTime) => Builder()
            .Join<Book, Author>((l, r) => l.AuthorId == r.Id)
            .Where("EXISTS (SELECT 1 FROM \"Editions\" \"CountEditions\" WHERE \"CountEditions\".\"BookId\" = \"Books\".\"Id\" AND \"CountEditions\".\"Monitored\" = true AND NOT EXISTS (SELECT 1 FROM \"BookFiles\" \"CountFiles\" WHERE \"CountFiles\".\"EditionId\" = \"CountEditions\".\"Id\"))")
            .Where(ReleasedForWanted(), new { releaseCutoff = currentTime });

        public PagingSpec<Book> BooksWithoutFiles(PagingSpec<Book> pagingSpec)
        {
            var currentTime = DateTime.UtcNow;

            var sort = BookPageSortExpression(pagingSpec.SortKey, @"""Editions"".""SortTitle""", @"""Editions"".""ReleaseDate""");
            pagingSpec.Records = GetPagedRecords(BooksWithoutFilesBuilder(currentTime), pagingSpec, QueryBooksWithAuthor, sort, tieBreakById: true);
            pagingSpec.TotalRecords = GetPagedRecordCount(BooksWithoutFilesCountBuilder(currentTime).SelectCount(), pagingSpec);

            return pagingSpec;
        }

        public List<BookSearchTarget> GetMissingBookSearchTargets(BookMediaType? mediaType, int? authorId)
        {
            var builder = BooksWithoutFilesCountBuilder(DateTime.UtcNow)
                .Where<Book>(AuthorExtensions.GetBookMonitoringFilter(mediaType, monitored: true));

            if (authorId.HasValue)
            {
                builder.Where<Book>(book => book.AuthorId == authorId.Value);
            }

            return GetSearchTargets(builder);
        }

        private List<BookSearchTarget> GetSearchTargets(SqlBuilder builder)
        {
            var template = builder.AddTemplate(@"
                SELECT DISTINCT
                    ""Books"".""Id"" AS ""BookId"",
                    ""Books"".""AuthorId"" AS ""AuthorId""
                FROM ""Books""
                /**join**/
                /**leftjoin**/
                /**where**/");

            using (var connection = _database.OpenConnection())
            {
                return connection.Query<BookSearchTarget>(template.RawSql, template.Parameters)
                    .OrderBy(target => target.AuthorId)
                    .ThenBy(target => target.BookId)
                    .ToList();
            }
        }

        private IEnumerable<Book> QueryBooksWithAuthor(SqlBuilder builder)
        {
            var books = _database.QueryJoined<Book, Author>(
                builder,
                (book, author) =>
                {
                    if (author != null)
                    {
                        book.Author = author;
                    }

                    return book;
                }).ToList();

            return books;
        }

        private SqlBuilder BooksWhereCutoffUnmetBuilder(List<QualitiesBelowCutoff> qualitiesBelowCutoff) => Builder()
            .Join<Book, Author>((l, r) => l.AuthorId == r.Id)
            .Join<Book, Edition>((b, e) => b.Id == e.BookId)
            .LeftJoin<Edition, BookFile>((t, f) => t.Id == f.EditionId)
            .Where<Edition>(e => e.Monitored == true)
            .Where(BuildQualityCutoffWhereClause(qualitiesBelowCutoff));

        public List<BookSearchTarget> GetCutoffUnmetSearchTargets(List<QualitiesBelowCutoff> qualitiesBelowCutoff, BookMediaType? mediaType, int? authorId)
        {
            if (qualitiesBelowCutoff == null || qualitiesBelowCutoff.Count == 0)
            {
                return new List<BookSearchTarget>();
            }

            var builder = BooksWhereCutoffUnmetBuilder(qualitiesBelowCutoff)
                .Where<Book>(AuthorExtensions.GetBookMonitoringFilter(mediaType, monitored: true));

            if (authorId.HasValue)
            {
                builder.Where<Book>(book => book.AuthorId == authorId.Value);
            }

            return GetSearchTargets(builder);
        }

        private string BuildQualityCutoffWhereClause(List<QualitiesBelowCutoff> qualitiesBelowCutoff)
        {
            var clauses = new List<string>();

            foreach (var profile in qualitiesBelowCutoff)
            {
                var profileColumn = profile.ProfileType == NzbDrone.Core.Profiles.Qualities.ProfileType.Ebook
                    ? "\"Authors\".\"EbookQualityProfileId\""
                    : "\"Authors\".\"AudiobookQualityProfileId\"";
                var bookMediaType = profile.ProfileType == NzbDrone.Core.Profiles.Qualities.ProfileType.Ebook ? 1 : 0;

                foreach (var belowCutoff in profile.QualityIds)
                {
                    clauses.Add(string.Format("({0} = {1} AND \"Books\".\"MediaType\" = {2} AND \"BookFiles\".\"Quality\" LIKE '%_quality_: {3},%')", profileColumn, profile.ProfileId, bookMediaType, belowCutoff));
                }
            }

            return string.Format("({0})", string.Join(" OR ", clauses));
        }

        public PagingSpec<Book> BooksWhereCutoffUnmet(PagingSpec<Book> pagingSpec, List<QualitiesBelowCutoff> qualitiesBelowCutoff)
        {
            // Each result is one book. Child-table columns are not single-valued
            // after grouping, so use the normal default for those sort requests.
            var sortTable = TableMapping.Mapper.GetSortKey(pagingSpec.SortKey).Table;
            if (sortTable != null && sortTable != "Books" && sortTable != "Authors")
                pagingSpec.SortKey = null;

            pagingSpec.Records = GetPagedRecords(BooksWhereCutoffUnmetBuilder(qualitiesBelowCutoff)
                .GroupBy<Book>(book => book.Id).GroupBy<Author>(author => author.Id), pagingSpec, PagedQuery,
                    BookPageSortExpression(pagingSpec.SortKey, @"MAX(""Editions"".""SortTitle"")", @"MAX(""Editions"".""ReleaseDate"")"), tieBreakById: true);
            pagingSpec.TotalRecords = GetPagedRecordCount(BooksWhereCutoffUnmetBuilder(qualitiesBelowCutoff)
                .SelectCountDistinct<Book>(book => book.Id), pagingSpec);

            return pagingSpec;
        }

        public List<Book> BooksBetweenDates(DateTime startDate, DateTime endDate, bool includeUnmonitored)
        {
            var builder = Builder().Where<Book>(rg => rg.ReleaseDate >= startDate && rg.ReleaseDate <= endDate);

            if (!includeUnmonitored)
            {
                builder = builder.Join<Book, Author>((l, r) => l.AuthorId == r.Id)
                    .Where<Book>(AuthorExtensions.GetBookMonitoringFilter(null, monitored: true));
            }

            return Query(builder);
        }

        public List<Book> AuthorBooksBetweenDates(Author author, DateTime startDate, DateTime endDate, bool includeUnmonitored)
        {
            var builder = Builder().Where<Book>(rg => rg.ReleaseDate >= startDate &&
                                                 rg.ReleaseDate <= endDate &&
                                                 rg.AuthorId == author.Id);

            if (!includeUnmonitored)
            {
                builder = builder.Join<Book, Author>((l, r) => l.AuthorId == r.Id)
                    .Where<Book>(AuthorExtensions.GetBookMonitoringFilter(null, monitored: true));
            }

            return Query(builder);
        }

        public void SetMonitored(IEnumerable<int> ids, bool monitored)
        {
            var books = Get(ids).Where(book => book.MediaType is BookMediaType.Audiobook or BookMediaType.Ebook).ToList();
            books.ForEach(book => book.SetMonitored(monitored));
            SetMonitoring(books);
        }

        public void SetMonitoring(IList<Book> books)
        {
            if (books.Count == 0) return;
            if (books.Any(book => book.Id == 0)) throw new InvalidOperationException("Can't update model with ID 0");

            var sql = "UPDATE \"Books\" SET \"AudiobookMonitored\" = @AudiobookMonitored, \"EbookMonitored\" = @EbookMonitored WHERE \"Id\" "
                + (_database.DatabaseType == DatabaseType.PostgreSQL ? "= ANY(@Ids)" : "IN @Ids");
            using var connection = _database.OpenConnection();
            using var transaction = connection.BeginTransaction(IsolationLevel.ReadCommitted);
            foreach (var group in books.GroupBy(book => (book.AudiobookMonitored, book.EbookMonitored)))
            {
                var ids = group.Select(book => book.Id).Distinct().ToArray();
                var batchSize = _database.DatabaseType == DatabaseType.SQLite ? SqliteVariableLimit.MaxParameters - 2 : ids.Length;
                foreach (var batch in ids.Chunk(batchSize))
                {
                    connection.Execute(sql, new { group.Key.AudiobookMonitored, group.Key.EbookMonitored, Ids = batch }, transaction);
                }
            }

            transaction.Commit();
        }

        public List<Book> GetAuthorBooksWithFiles(Author author)
        {
            return Query(Builder()
                         .Join<Book, Edition>((b, e) => b.Id == e.BookId)
                         .Join<Edition, BookFile>((t, f) => t.Id == f.EditionId)
                         .Where<Book>(x => x.AuthorId == author.Id)
                         .Where<Edition>(e => e.Monitored == true));
        }

        public List<Book> GetBooksBySeries(int seriesId)
        {
            return Query(Builder()
                         .Join<Book, SeriesBookLink>((b, sbl) => b.Id == sbl.BookId)
                         .Where<SeriesBookLink>(sbl => sbl.SeriesId == seriesId))
                         .OrderBy(b => BookSeries.PositionOrder(b.SeriesLinks?.FirstOrDefault(link => link.SeriesId == seriesId)?.Position)).ToList();
        }

        public void UpdateMonitoringByAuthorAndMediaType(int authorId, BookMediaType mediaType, bool monitored, IEnumerable<int> exceptBookIds = null)
        {
            // Build the SQL query with proper MediaType filtering and exception handling
            string columnName = mediaType == BookMediaType.Audiobook ? "AudiobookMonitored" : "EbookMonitored";

            var sql = $"UPDATE \"Books\" SET \"{columnName}\" = @monitored WHERE \"AuthorId\" = @authorId AND \"MediaType\" = @mediaType";

            using (var conn = _database.OpenConnection())
            {
                var exceptIds = exceptBookIds?.Distinct().ToList();

                // No exceptions: single UPDATE, no IN/NOT IN lists needed.
                if (exceptIds == null || exceptIds.Count == 0)
                {
                    conn.Execute(sql, new { monitored = monitored, authorId = authorId, mediaType = (int)mediaType });
                    return;
                }

                // PostgreSQL: keep efficient NOT ANY(...) path.
                if (_database.DatabaseType == DatabaseType.PostgreSQL)
                {
                    var pgSql = sql + " AND NOT (\"Id\" = ANY(@ExceptIds))";
                    conn.Execute(pgSql, new { monitored = monitored, authorId = authorId, mediaType = (int)mediaType, ExceptIds = exceptIds.ToArray() });
                    return;
                }

                // SQLite: avoid NOT IN @ExceptIds with large lists (bind-variable limit) by inverting to IN on the complement.
                if (_database.DatabaseType == DatabaseType.SQLite && exceptIds.Count > SqliteVariableLimit.MaxParameters)
                {
                    using (var tran = conn.BeginTransaction())
                    {
                        var allIds = conn.Query<int>(
                            "SELECT \"Id\" FROM \"Books\" WHERE \"AuthorId\" = @authorId AND \"MediaType\" = @mediaType",
                            new { authorId = authorId, mediaType = (int)mediaType },
                            tran).ToList();

                        if (allIds.Count == 0)
                        {
                            tran.Commit();
                            return;
                        }

                        var exceptSet = exceptIds.ToHashSet();
                        var idsToUpdate = allIds.Where(id => !exceptSet.Contains(id)).Distinct().ToList();

                        if (idsToUpdate.Count == 0)
                        {
                            tran.Commit();
                            return;
                        }

                        var updateByIdSql = $"UPDATE \"Books\" SET \"{columnName}\" = @monitored WHERE \"Id\" IN @Ids";
                        foreach (var batch in idsToUpdate.Chunk(SqliteVariableLimit.MaxParameters))
                        {
                            conn.Execute(updateByIdSql, new { monitored = monitored, Ids = batch.ToArray() }, tran);
                        }

                        tran.Commit();
                    }

                    return;
                }

                // SQLite: small exception list is safe to run directly.
                var sqliteSql = sql + " AND \"Id\" NOT IN @ExceptIds";
                conn.Execute(sqliteSql, new { monitored = monitored, authorId = authorId, mediaType = (int)mediaType, ExceptIds = exceptIds.ToArray() });
            }
        }

        public BookBucketResource GetBookBuckets(string sortKey, string sortDirection, bool includeUnmonitored, string mediaType, bool? downloaded, bool? monitored, bool? missing = null, bool? wanted = null, bool? library = null)
        {
            var byAuthor = string.Equals(sortKey?.Trim(), "authortitle", StringComparison.OrdinalIgnoreCase);
            var builder = CreatePagedBooksBuilder(includeUnmonitored, mediaType, downloaded, monitored, missing, wanted, library);
            if (byAuthor)
            {
                builder.LeftJoin(@"""Authors"" ON ""Authors"".""Id"" = ""Books"".""AuthorId""");
            }
            else
            {
                JoinSelectedEdition(builder);
            }

            var key = byAuthor ? AuthorFilingKey : EffectiveFilingKey(@"""SelectedEdition"".""SortTitle""");
            var direction = SortDirectionSql(sortDirection);
            var template = builder.AddTemplate($@"SELECT {FilingCollation($"substr({key}, 1, 2)")} AS ""Prefix"", COUNT(*) AS ""Count""
                FROM ""Books"" /**join**/ /**leftjoin**/ /**where**/ GROUP BY 1 ORDER BY 1 {direction}");
            using (var conn = _database.OpenConnection())
            {
                var buckets = new Dictionary<string, int>(StringComparer.Ordinal);
                var indexes = new Dictionary<string, int>(StringComparer.Ordinal);
                var total = 0;
                // SQL aggregates by key prefix; only distinct prefixes cross the connection.
                foreach (var row in conn.Query<FilingBucketCount>(template.RawSql, template.Parameters))
                {
                    var bucket = BookTitleDisplay.GetFilingBucket(row.Prefix);
                    if (!buckets.TryGetValue(bucket, out var count)) indexes.Add(bucket, total);
                    buckets[bucket] = count + row.Count;
                    total += row.Count;
                }

                return new BookBucketResource
                {
                    Buckets = buckets,
                    CumulativeIndexes = indexes,
                    TotalCount = total,
                    FooterStatistics = GetBookFooterStatistics(conn, includeUnmonitored, mediaType, downloaded, monitored, missing, wanted, library)
                };
            }
        }

        public BookBucketResource GetBookBuckets(string sortKey, string sortDirection, bool includeUnmonitored = false, string mediaType = null, bool? downloaded = null)
        {
            return GetBookBuckets(sortKey, sortDirection, includeUnmonitored, mediaType, downloaded, null, null, null);
        }

        private sealed class FilingBucketCount
        {
            public string Prefix { get; set; }
            public int Count { get; set; }
        }

        private static string SortDirectionSql(string direction) =>
            string.Equals(direction?.Trim(), "DESC", StringComparison.OrdinalIgnoreCase) ? "DESC" : "ASC";

        private string FilingCollation(string expression) =>
            $"{expression} COLLATE {(_database.DatabaseType == DatabaseType.PostgreSQL ? "\"C\"" : "BINARY")}";

        private string EffectiveFilingKey(string editionKey) =>
            FilingCollation($@"COALESCE({editionKey}, ""Books"".""SortTitle"")");

        private string AuthorFilingKey => FilingCollation(@"COALESCE(""Authors"".""FilingSortName"", '0#')");

        private void JoinSelectedEdition(SqlBuilder builder) =>
            builder.LeftJoin(@"""Editions"" AS ""SelectedEdition"" ON ""SelectedEdition"".""BookId"" = ""Books"".""Id"" AND ""SelectedEdition"".""Monitored"" = TRUE");

        // Unknown/legacy title-sort aliases continue to use the edition-title order.
        private static bool IsTitleSort(string sortKey) =>
            sortKey?.Trim().ToLowerInvariant() is not ("id" or "authortitle" or "authorname" or "releasedate" or "added" or "sizeondisk" or "bookfilecount" or "status" or "qualityprofileid" or "path" or "duration" or "rating" or "ratings" or "narrator");

        private SqlBuilder.Template OrderedTitleQuery(SqlBuilder builder, string sortDirection, int? pageSize = null, int offset = 0)
        {
            // Disjoint selected/fallback arms allow both engines to use the row-local key indexes.
            // A null selected title (unlike an empty one) falls back to the book's own title.
            var limit = pageSize.HasValue ? "LIMIT @pageSize OFFSET @offset" : string.Empty;
            var postgres = _database.DatabaseType == DatabaseType.PostgreSQL;
            var direction = SortDirectionSql(sortDirection);
            return builder.AddTemplate($@"
                SELECT e.""BookId"" AS ""Id"", {FilingCollation(@"e.""SortTitle""")} AS ""FilingKey""
                FROM ""Editions"" e {(postgres ? "JOIN" : "CROSS JOIN")} ""Books"" ON ""Books"".""Id"" = e.""BookId"" AND e.""Monitored"" = TRUE AND e.""SortTitle"" IS NOT NULL
                /**join**/ /**innerjoin**/ /**leftjoin**/ /**where**/
                UNION ALL
                SELECT fallback.""Id"", fallback.""FilingKey"" FROM (
                    SELECT ""Books"".""Id"", {FilingCollation(@"""Books"".""SortTitle""")} AS ""FilingKey""
                    FROM ""Books"" /**join**/ /**innerjoin**/ /**leftjoin**/ /**where**/
                ) fallback WHERE NOT EXISTS (SELECT 1 FROM ""Editions"" e WHERE e.""BookId"" = fallback.""Id"" AND e.""Monitored"" = TRUE AND e.""SortTitle"" IS NOT NULL)
                ORDER BY ""FilingKey"" {direction}, ""Id"" ASC {limit}",
                new { pageSize, offset });
        }

        private BookFooterStatistics GetBookFooterStatistics(IDbConnection conn, bool includeUnmonitored, string mediaType = null, bool? downloaded = null, bool? monitored = null, bool? missing = null, bool? wanted = null, bool? library = null)
        {
            var builder = CreatePagedBooksBuilder(includeUnmonitored, mediaType, downloaded, monitored, missing, wanted, library);
            var template = builder.AddTemplate(@"
                WITH filtered_books AS (
                    SELECT
                        ""Id"",
                        ""AuthorId"",
                        CASE
                            WHEN ""MediaType"" = @audiobook THEN CASE WHEN ""AudiobookMonitored"" = @true THEN 1 ELSE 0 END
                            WHEN ""MediaType"" = @ebook THEN CASE WHEN ""EbookMonitored"" = @true THEN 1 ELSE 0 END
                            ELSE 0
                        END AS ""IsMonitored""
                    FROM ""Books""
                    /**where**/
                ),
                file_stats AS (
                    SELECT
                        CAST(COUNT(bf.""Id"") AS INTEGER) AS ""FileCount"",
                        COALESCE(SUM(bf.""Size""), 0) AS ""TotalFileSize""
                    FROM filtered_books fb
                    LEFT JOIN ""Editions"" e ON e.""BookId"" = fb.""Id""
                    LEFT JOIN ""BookFiles"" bf ON bf.""EditionId"" = e.""Id""
                )
                SELECT
                    CAST(COUNT(*) AS INTEGER) AS ""TotalBooks"",
                    CAST(COUNT(DISTINCT fb.""AuthorId"") AS INTEGER) AS ""AuthorCount"",
                    CAST(COALESCE(SUM(fb.""IsMonitored""), 0) AS INTEGER) AS ""MonitoredBooks"",
                    CAST(COALESCE(MAX(fs.""FileCount""), 0) AS INTEGER) AS ""FileCount"",
                    COALESCE(MAX(fs.""TotalFileSize""), 0) AS ""TotalFileSize""
                FROM filtered_books fb
                CROSS JOIN file_stats fs;");

            var parameters = new DynamicParameters(template.Parameters);
            parameters.Add("audiobook", (int)BookMediaType.Audiobook);
            parameters.Add("ebook", (int)BookMediaType.Ebook);
            parameters.Add("true", _database.DatabaseType == DatabaseType.PostgreSQL ? (object)true : 1);

            return conn.QuerySingleOrDefault<BookFooterStatistics>(template.RawSql, parameters) ?? new BookFooterStatistics();
        }

        private SqlBuilder CreatePagedBooksBuilder(bool includeUnmonitored, string mediaType = null, bool? downloaded = null, bool? monitored = null, bool? missing = null, bool? wanted = null, bool? library = null)
        {
            var builder = Builder();
            string normalizedMediaTypeForFiles = null;
            var normalizedMediaType = mediaType?.Trim().ToLowerInvariant();
            var tableName = TableMapping.Mapper.TableNameMapping(typeof(Book));
            var missingOrWanted = missing == true || wanted == true;
            var effectiveMonitored = missingOrWanted ? true : monitored;

            if (!effectiveMonitored.HasValue && !includeUnmonitored && library != true)
            {
                var trueIndicator = _database.DatabaseType == DatabaseType.PostgreSQL ? "true" : "1";
                builder.Where($"(\"{tableName}\".\"AudiobookMonitored\" = {trueIndicator} OR \"{tableName}\".\"EbookMonitored\" = {trueIndicator})");
            }

            if (!string.IsNullOrWhiteSpace(normalizedMediaType))
            {
                if (normalizedMediaType == "audiobook" || normalizedMediaType == "ebook")
                {
                    normalizedMediaTypeForFiles = normalizedMediaType;
                    var mediaTypeValue = normalizedMediaType == "audiobook" ? 0 : 1;
                    builder.Where($"\"{tableName}\".\"MediaType\" = @mediaType", new { mediaType = mediaTypeValue });
                }
            }

            if (effectiveMonitored.HasValue)
            {
                var monitoredValue = _database.DatabaseType == DatabaseType.PostgreSQL ? (object)effectiveMonitored.Value : (effectiveMonitored.Value ? 1 : 0);

                if (normalizedMediaTypeForFiles == "audiobook")
                {
                    builder.Where($"\"{tableName}\".\"AudiobookMonitored\" = @monitored", new { monitored = monitoredValue });
                }
                else if (normalizedMediaTypeForFiles == "ebook")
                {
                    builder.Where($"\"{tableName}\".\"EbookMonitored\" = @monitored", new { monitored = monitoredValue });
                }
                else
                {
                    builder.Where($"((\"{tableName}\".\"MediaType\" = @audiobookMediaType AND \"{tableName}\".\"AudiobookMonitored\" = @monitored) OR (\"{tableName}\".\"MediaType\" = @ebookMediaType AND \"{tableName}\".\"EbookMonitored\" = @monitored))",
                        new
                        {
                            audiobookMediaType = (int)BookMediaType.Audiobook,
                            ebookMediaType = (int)BookMediaType.Ebook,
                            monitored = monitoredValue
                        });
                }
            }

            if (missingOrWanted)
            {
                builder.Where(BuildAuthorMonitoredExistsClause($@"""{tableName}""", normalizedMediaTypeForFiles));
            }

            if (missingOrWanted || downloaded.HasValue)
            {
                var hasFiles = !(missingOrWanted || downloaded == false);
                var existsClause = $@"EXISTS (SELECT 1 FROM ""Editions"" e INNER JOIN ""BookFiles"" bf ON bf.""EditionId"" = e.""Id"" WHERE e.""BookId"" = ""{tableName}"".""Id"")";
                builder.Where(hasFiles ? existsClause : $"NOT {existsClause}");
            }

            if (wanted == true)
            {
                builder.Where(ReleasedForWanted(), new { releaseCutoff = DateTime.UtcNow });
            }

            if (library == true)
            {
                builder.Where(BuildLibraryBookClause($@"""{tableName}"""));
            }

            return builder;
        }

        private string BuildLibraryBookClause(string bookReference, string bookIdPredicate = null)
        {
            var trueIndicator = _database.DatabaseType == DatabaseType.PostgreSQL ? "true" : "1";
            var monitoredScope = bookIdPredicate == null ? string.Empty : $@" AND library_book.""Id"" {bookIdPredicate}";
            var ownedScope = bookIdPredicate == null ? string.Empty : $@" WHERE e.""BookId"" {bookIdPredicate}";
            // Keeping the monitoring union inside membership permits a spillable join; scoped eligibility reads only candidate-owned evidence.
            return $@"{bookReference}.""Id"" IN (
                SELECT library_book.""Id"" FROM ""Books"" library_book
                WHERE ((library_book.""MediaType"" = {(int)BookMediaType.Audiobook} AND library_book.""AudiobookMonitored"" = {trueIndicator})
                    OR (library_book.""MediaType"" = {(int)BookMediaType.Ebook} AND library_book.""EbookMonitored"" = {trueIndicator})){monitoredScope}
                UNION
                SELECT e.""BookId"" FROM ""Editions"" e
                INNER JOIN ""BookFiles"" bf ON bf.""EditionId"" = e.""Id""{ownedScope})";
        }

        private string BuildAuthorMonitoredExistsClause(string bookReference, string normalizedMediaType)
        {
            var trueIndicator = _database.DatabaseType == DatabaseType.PostgreSQL ? "true" : "1";
            var authorGate = normalizedMediaType switch
            {
                "audiobook" => $@"monitoring_author.""AudiobookMonitored"" = {trueIndicator}",
                "ebook" => $@"monitoring_author.""EbookMonitored"" = {trueIndicator}",
                _ => $@"(({bookReference}.""MediaType"" = {(int)BookMediaType.Audiobook} AND monitoring_author.""AudiobookMonitored"" = {trueIndicator}) OR ({bookReference}.""MediaType"" = {(int)BookMediaType.Ebook} AND monitoring_author.""EbookMonitored"" = {trueIndicator}))"
            };

            return $@"EXISTS (SELECT 1 FROM ""Authors"" monitoring_author WHERE monitoring_author.""Id"" = {bookReference}.""AuthorId"" AND ({authorGate}))";
        }

        private string BuildBookIndexOrder(SqlBuilder builder, string sortKey, string sortDirection, bool authorJoined = false)
        {
            var key = sortKey?.Trim().ToLowerInvariant();
            var direction = sortDirection?.Trim().ToUpperInvariant() == "DESC" ? "DESC" : "ASC";
            var postgres = _database.DatabaseType == DatabaseType.PostgreSQL;
            var trueValue = postgres ? "true" : "1";
            var falseValue = postgres ? "false" : "0";
            const string id = @"""Books"".""Id""";
            var title = EffectiveFilingKey(@"""SelectedEdition"".""SortTitle""");
            if (key == "id")
            {
                return $"{id} {direction}";
            }

            // Every non-ID sort uses the same persisted filing key.
            JoinSelectedEdition(builder);

            if (key is "authortitle" or "authorname" or "qualityprofileid" or "path")
            {
                if (!authorJoined)
                {
                    builder.LeftJoin(@"""Authors"" ON ""Authors"".""Id"" = ""Books"".""AuthorId""");
                }
            }

            const string fileCount = @"COALESCE(""FileStatistics"".""BookFileCount"", 0)";
            if (key is "sizeondisk" or "bookfilecount" or "status" or "narrator" or "duration")
            {
                builder.LeftJoin($@"({BookFileStatisticsSql.GroupedByBook}) AS ""FileStatistics"" ON ""FileStatistics"".""BookId"" = {id}");
            }

            var releaseDate = DisplayReleaseDate(@"""SelectedEdition"".""ReleaseDate""");
            var audioMetadataGate = $@"""Books"".""MediaType"" = {(int)BookMediaType.Audiobook} AND (""Books"".""AnyEditionOk"" = {falseValue} OR {fileCount} > 0)";
            string primary;
            var blanksLast = false;
            switch (key)
            {
                case "authortitle":
                    return $"{AuthorFilingKey} {direction}, {title} ASC, {id} ASC";
                case "authorname":
                    primary = @"LOWER(COALESCE(""Authors"".""SortName"", ''))";
                    break;
                case "releasedate":
                    primary = releaseDate;
                    blanksLast = true;
                    break;
                case "added":
                    primary = @"""Books"".""Added""";
                    break;
                case "sizeondisk":
                    primary = @"COALESCE(""FileStatistics"".""SizeOnDisk"", 0)";
                    break;
                case "bookfilecount":
                    primary = fileCount;
                    break;
                case "status":
                    builder.AddParameters(new { sortNow = DateTime.UtcNow });
                    primary = $@"(CASE WHEN {releaseDate} < @sortNow THEN 1 ELSE 0 END +
                        CASE WHEN (""Books"".""MediaType"" = 0 AND ""Books"".""AudiobookMonitored"" = {trueValue}) OR (""Books"".""MediaType"" = 1 AND ""Books"".""EbookMonitored"" = {trueValue}) THEN 2 ELSE 0 END +
                        CASE WHEN {fileCount} > 0 THEN 4 ELSE 0 END)";
                    break;
                case "qualityprofileid":
                    builder.LeftJoin(@"""QualityProfiles"" ON ""QualityProfiles"".""Id"" = CASE WHEN ""Books"".""MediaType"" = 1 THEN ""Authors"".""EbookQualityProfileId"" ELSE ""Authors"".""AudiobookQualityProfileId"" END");
                    primary = @"LOWER(COALESCE(""QualityProfiles"".""Name"", ''))";
                    break;
                case "path":
                    primary = @"NULLIF(LOWER(CASE WHEN ""Books"".""MediaType"" = 1 THEN ""Authors"".""EbookPath"" ELSE ""Authors"".""AudiobookPath"" END), '')";
                    blanksLast = true;
                    break;
                case "duration":
                    primary = $@"CASE WHEN {audioMetadataGate} AND ""Books"".""DurationMinutes"" > 0 THEN ""Books"".""DurationMinutes"" ELSE NULL END";
                    blanksLast = true;
                    break;
                case "rating":
                case "ratings":
                    // A selected edition with no rating means zero, not the work's rating.
                    const string ratings = @"(CASE WHEN ""SelectedEdition"".""Id"" IS NULL THEN ""Books"".""Ratings"" ELSE ""SelectedEdition"".""Ratings"" END)";
                    primary = postgres
                        ? $"COALESCE((NULLIF({ratings}, '')::jsonb ->> 'value')::numeric, 0)"
                        : $"CASE WHEN json_valid({ratings}) THEN COALESCE(CAST(json_extract({ratings}, '$.value') AS REAL), 0) ELSE 0 END";
                    break;
                case "narrator":
                    primary = $@"CASE WHEN ""Books"".""MediaType"" <> {(int)BookMediaType.Audiobook} OR ({audioMetadataGate}) THEN NULLIF(LOWER({BuildNarratorSortValue(postgres)}), '') ELSE NULL END";
                    blanksLast = true;
                    break;
                default:
                    throw new ArgumentException("Unsupported non-title book sort.", nameof(sortKey));
            }

            var missingOrder = blanksLast ? $"CASE WHEN {primary} IS NULL THEN 1 ELSE 0 END, " : string.Empty;
            return $"{missingOrder}{primary} {direction}, {title} ASC, {id} ASC";
        }

        private static string BuildNarratorSortValue(bool postgres)
        {
            // Persisted names already own edition narrator order; only normalize empty/duplicate
            // values as the resource does. Scalar legacy narrator text remains the fallback.
            const string names = @"""SelectedEdition"".""NarratorNames""";
            const string scalar = @"NULLIF(TRIM(""SelectedEdition"".""Narrator""), '')";
            if (postgres)
            {
                var array = $"CASE WHEN jsonb_typeof(NULLIF({names}, '')::jsonb) = 'array' THEN NULLIF({names}, '')::jsonb ELSE '[]'::jsonb END";
                return $@"COALESCE((SELECT string_agg(name, ', ' ORDER BY position) FROM (
                    SELECT DISTINCT ON (LOWER(TRIM(value))) TRIM(value) AS name, position
                    FROM jsonb_array_elements_text({array}) WITH ORDINALITY AS n(value, position)
                    WHERE TRIM(value) <> '' ORDER BY LOWER(TRIM(value)), position) ordered_names), {scalar})";
            }

            return $@"COALESCE((SELECT group_concat(name, ', ') FROM (
                SELECT TRIM(value) AS name, MIN(CAST(key AS INTEGER)) AS position
                FROM json_each(CASE WHEN json_valid({names}) THEN CASE WHEN json_type({names}) = 'array' THEN {names} ELSE '[]' END ELSE '[]' END)
                WHERE type = 'text' AND TRIM(value) <> '' GROUP BY LOWER(TRIM(value)) ORDER BY position) ordered_names), {scalar})";
        }

        public List<int> GetBookIds(bool includeUnmonitored = false, string mediaType = null, bool? downloaded = null, bool? monitored = null, bool? missing = null, bool? wanted = null, bool? library = null, bool searchEligibleOnly = false, bool ordered = false, string sortKey = null, string sortDirection = null)
        {
            var builder = CreatePagedBooksBuilder(includeUnmonitored, mediaType, downloaded, monitored, missing, wanted, library);
            if (searchEligibleOnly)
            {
                builder.Join<Book, Author>((book, author) => book.AuthorId == author.Id)
                    .Where<Book>(AuthorExtensions.GetBookMonitoringFilter(null, monitored: true))
                    .Where<Book>(book => (book.MediaType == BookMediaType.Ebook && book.Author.EbookQualityProfileId > 0) ||
                                         (book.MediaType == BookMediaType.Audiobook && book.Author.AudiobookQualityProfileId > 0));
            }

            if (ordered && IsTitleSort(sortKey))
            {
                using var conn = _database.OpenConnection();
                var orderedTitle = OrderedTitleQuery(builder, sortDirection);
                return conn.Query<int>(orderedTitle.RawSql, orderedTitle.Parameters).ToList();
            }

            if (ordered)
            {
                builder.OrderBy(BuildBookIndexOrder(builder, sortKey, sortDirection, authorJoined: searchEligibleOnly));
            }

            var template = builder.AddTemplate(@"SELECT ""Books"".""Id"" FROM ""Books"" /**join**/ /**innerjoin**/ /**leftjoin**/ /**where**/ /**orderby**/");
            using (var conn = _database.OpenConnection())
            {
                return conn.Query<int>(template.RawSql, template.Parameters).ToList();
            }
        }

        public PagedBookResource GetBooksPaged(int offset, int pageSize, string sortKey, string sortDirection, bool includeUnmonitored, string mediaType, bool? downloaded, bool? monitored, bool? missing = null, bool? wanted = null, bool? library = null)
        {
            offset = Math.Max(0, offset);
            pageSize = Math.Clamp(pageSize, 1, PagedBookResource.MaxPageSize);

            var countBuilder = CreatePagedBooksBuilder(includeUnmonitored, mediaType, downloaded, monitored, missing, wanted, library);
            var countTemplate = countBuilder.AddTemplate(@"SELECT COUNT(*) FROM ""Books"" /**where**/");
            var builder = CreatePagedBooksBuilder(includeUnmonitored, mediaType, downloaded, monitored, missing, wanted, library);
            using (var conn = _database.OpenConnection())
            {
                var totalCount = conn.QuerySingle<int>(countTemplate.RawSql, countTemplate.Parameters);
                SqlBuilder.Template pageTemplate;
                if (IsTitleSort(sortKey))
                {
                    pageTemplate = OrderedTitleQuery(builder, sortDirection, pageSize, offset);
                }
                else
                {
                    builder.OrderBy(BuildBookIndexOrder(builder, sortKey, sortDirection));
                    pageTemplate = builder.AddTemplate(@"SELECT ""Books"".""Id"" FROM ""Books"" /**join**/ /**innerjoin**/ /**leftjoin**/ /**where**/ /**orderby**/ LIMIT @pageSize OFFSET @offset", new { pageSize, offset });
                }

                var ids = conn.Query<int>(pageTemplate.RawSql, pageTemplate.Parameters).ToArray();
                var books = new List<Book>(ids.Length);
                if (ids.Length > 0)
                {
                    // Sort narrow IDs, not book JSON/documents. Hydrate at most one page and
                    // restore its order; a row deleted between the reads is simply absent.
                    var predicate = _database.DatabaseType == DatabaseType.PostgreSQL ? "= ANY(@ids)" : "IN @ids";
                    var byId = conn.Query<Book>($@"SELECT ""Books"".* FROM ""Books"" WHERE ""Books"".""Id"" {predicate}", new { ids }).ToDictionary(book => book.Id);
                    foreach (var id in ids)
                    {
                        if (byId.TryGetValue(id, out var book))
                        {
                            books.Add(book);
                        }
                    }
                }

                return new PagedBookResource { Records = books, TotalCount = totalCount, Offset = offset, PageSize = pageSize };
            }
        }

        public PagedBookResource GetBooksPaged(int offset, int pageSize, string sortKey, string sortDirection, bool includeUnmonitored = false, string mediaType = null, bool? downloaded = null)
        {
            return GetBooksPaged(offset, pageSize, sortKey, sortDirection, includeUnmonitored, mediaType, downloaded, null, null, null);
        }
    }
}
