using System;
using System.Collections.Generic;
using System.Linq;
using NLog;
using NzbDrone.Core.MetadataSource;
using NzbDrone.Core.Validation;

namespace NzbDrone.Core.Books
{
    public static class BookEditionIdentity
    {
        public static List<string> GetNarratorNames(Edition edition)
        {
            var names = edition?.NarratorNames?.Where(name => !string.IsNullOrWhiteSpace(name)).ToList();
            if (names?.Count > 0)
            {
                return names.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            }

            names = edition?.NarratorCredits?.Select(credit => credit.Name)
                .Where(name => !string.IsNullOrWhiteSpace(name)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            return names?.Count > 0 ? names : string.IsNullOrWhiteSpace(edition?.Narrator)
                ? new List<string>() : new List<string> { edition.Narrator };
        }

        public static bool HasNarration(Edition edition) => GetNarratorNames(edition).Count > 0;

        public static bool IsNarratedAudiobookEdition(Edition edition) => EditionReadingFormat.IsAudiobook(edition?.ReadingFormatId) && HasNarration(edition);

        public static string AudiobookSourceEditionId(string value)
        {
            value = value?.Trim();
            if (string.IsNullOrEmpty(value)) return null;
            if (value.EndsWith("-audiobook", StringComparison.OrdinalIgnoreCase)) value = value[..^10];
            if (value.EndsWith("-ebook", StringComparison.OrdinalIgnoreCase) || value.EndsWith("-default", StringComparison.OrdinalIgnoreCase)) return null;
            var separator = value.IndexOf(':');
            if (separator <= 0) return null;
            var source = value[..separator].ToLowerInvariant();
            var id = value[(separator + 1)..];
            if (source == "hc" && id.StartsWith("edition:", StringComparison.OrdinalIgnoreCase))
            {
                source = "hc-ed";
                id = id[8..];
            }
            if (!ProviderIdValidator.IsValidId(id) || id != id.Trim()) return null;
            return source switch
            {
                "hc-ed" when id.All(char.IsAsciiDigit) => $"hc:edition:{id}",
                "gr" or "gr-ed" when id.All(char.IsAsciiDigit) => $"gr:{id}",
                "az" => $"az:{id.ToUpperInvariant()}",
                "ol" when id.EndsWith("M", StringComparison.OrdinalIgnoreCase) => $"ol:{id.ToUpperInvariant()}",
                "gb" => $"gb:{id}",
                _ => null
            };
        }

        public static bool HasExactAudiobookPin(Book book, string work, string source)
        {
            if (book?.MediaType != BookMediaType.Audiobook || book.AnyEditionOk || source == null ||
                !BookIdentity.GetStableWorkProviderIdentityTokens(book).Contains(work)) return false;
            var selected = book.Editions?.Where(edition => edition.Monitored).ToList();
            return selected?.Count == 1 && selected[0].ManualAdd && EditionReadingFormat.IsAudiobook(selected[0].ReadingFormatId) &&
                AudiobookSourceEditionId(selected[0].ForeignEditionId) == source;
        }

        public static bool HasSameNarration(Edition left, Edition right)
        {
            return HasSameNarrators(GetNarratorNames(left), GetNarratorNames(right));
        }

        public static bool MatchesRequestedNarration(Edition edition, string editionProviderId, List<string> narratorNames)
        {
            return EditionMatchesProviderId(edition, editionProviderId) ||
                (IsNarratedAudiobookEdition(edition) && narratorNames?.Count > 0 &&
                    HasSameNarrators(GetNarratorNames(edition), narratorNames));
        }

        public static IOrderedEnumerable<Edition> OrderRequestedNarrationEditions(IEnumerable<Edition> editions) =>
            editions.OrderByDescending(edition => edition.Monitored && EditionPinPolicy.IsManuallyPinned(edition))
                .ThenByDescending(edition => edition.Monitored).ThenBy(edition => edition.Id);

        private static bool HasSameNarrators(List<string> a, List<string> b)
        {
            // A shared cast member does not make two recordings the same narration.
            return a.Count > 0 && a.Count == b.Count &&
                a.All(name => b.Count(other => CustomFormats.NarratorNameMatcher.IsSamePersonWithinBook(name, other)) == 1) &&
                b.All(name => a.Count(other => CustomFormats.NarratorNameMatcher.IsSamePersonWithinBook(name, other)) == 1);
        }

        public static void ClearBookLevelEditionIdentity(Book book)
        {
            if (book == null)
            {
                return;
            }

            book.GoodreadsBookId = null;
            book.ISBN10 = null;
            book.ISBN13 = null;
            book.OpenLibraryEditionId = null;
            book.GoogleBooksId = null;
            book.ASIN = null;
            book.AudibleASIN = null;
        }

        public static Edition GetMonitoredEdition(Book book)
        {
            if (book?.Editions == null)
            {
                return null;
            }

            return book.Editions
                .Where(e => e != null && e.Monitored)
                .OrderBy(e => e.Id <= 0 ? int.MaxValue : e.Id)
                .ThenBy(e => e.ForeignEditionId ?? string.Empty, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault();
        }

        public static List<string> GetCanonicalWorkProviderIds(Book book)
        {
            var ids = new List<string>();
            if (book == null)
            {
                return ids;
            }

            Add(ids, NormalizeProviderIdOrNull(book.HardcoverBookId, "hc"));
            Add(ids, NormalizeProviderIdOrNull(book.GoodreadsWorkId, "gr"));
            Add(ids, NormalizeProviderIdOrNull(book.OpenLibraryWorkId, "ol"));

            return ids
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        public static bool HasCanonicalWorkProviderId(Book book, string providerId)
        {
            if (string.IsNullOrWhiteSpace(providerId))
            {
                return false;
            }

            var normalized = providerId.Trim().Contains(":")
                ? ImportLists.ImportListProviderIdHelper.Normalize(providerId.Trim(), null)
                : providerId.Trim();

            return GetCanonicalWorkProviderIds(book)
                .Any(id => string.Equals(id, normalized, StringComparison.OrdinalIgnoreCase) ||
                           string.Equals(ProviderIdHelper.StripPrefix(id), normalized, StringComparison.OrdinalIgnoreCase));
        }

        public static List<string> GetCanonicalEditionProviderIds(Book book, Logger logger = null, string context = null)
        {
            var ids = new List<string>();

            foreach (var edition in GetOrderedEditions(book))
            {
                Add(ids, NormalizeHardcoverEditionId(edition?.HardcoverEditionId));
                Add(ids, NormalizeGoodreadsEditionId(edition?.GoodreadsEditionId));
                Add(ids, NormalizeProviderId(edition?.OpenLibraryEditionId, "ol"));
                Add(ids, NormalizeProviderId(edition?.GoogleBooksEditionId, "gb"));
                Add(ids, NormalizeAmazonProviderId(edition?.Asin));
                Add(ids, NormalizeAmazonProviderId(edition?.AudibleASIN));
            }

            if (ids.Count > 0)
            {
                return ids.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            }

            Add(ids, Fallback(book?.GoodreadsBookId, "GoodreadsBookId", logger, context, v => NormalizeProviderId(v, "gr")));
            Add(ids, Fallback(book?.OpenLibraryEditionId, "OpenLibraryEditionId", logger, context, v => NormalizeProviderId(v, "ol")));
            Add(ids, Fallback(book?.GoogleBooksId, "GoogleBooksId", logger, context, v => NormalizeProviderId(v, "gb")));
            Add(ids, Fallback(book?.ASIN, "ASIN", logger, context, NormalizeAmazonProviderId));
            Add(ids, Fallback(book?.AudibleASIN, "AudibleASIN", logger, context, NormalizeAmazonProviderId));

            return ids.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }

        public static List<string> GetEditionLookupIds(Book book, Logger logger = null, string context = null)
        {
            var ids = new List<string>();
            ids.AddRange(GetCanonicalEditionProviderIds(book, logger, context));
            ids.AddRange(ids.Select(ProviderIdHelper.StripPrefix));

            foreach (var edition in GetOrderedEditions(book))
            {
                Add(ids, edition?.Isbn10?.Trim());
                Add(ids, edition?.Isbn13?.Trim());
            }

            if (ids.Count == 0)
            {
                Add(ids, Fallback(book?.ISBN10, "ISBN10", logger, context, v => v?.Trim()));
                Add(ids, Fallback(book?.ISBN13, "ISBN13", logger, context, v => v?.Trim()));
            }

            return ids
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        public static string GetGoodreadsEditionProviderId(Book book, Logger logger = null, string context = null)
        {
            foreach (var edition in GetOrderedEditions(book))
            {
                var id = NormalizeGoodreadsEditionId(edition?.GoodreadsEditionId);
                if (!string.IsNullOrWhiteSpace(id))
                {
                    return id;
                }
            }

            return Fallback(book?.GoodreadsBookId, "GoodreadsBookId", logger, context, v => NormalizeProviderId(v, "gr"));
        }

        public static string GetOpenLibraryEditionId(Book book, Logger logger = null, string context = null)
        {
            foreach (var edition in GetOrderedEditions(book))
            {
                var id = NormalizeProviderId(edition?.OpenLibraryEditionId, "ol");
                if (!string.IsNullOrWhiteSpace(id))
                {
                    return id;
                }
            }

            return Fallback(book?.OpenLibraryEditionId, "OpenLibraryEditionId", logger, context, v => NormalizeProviderId(v, "ol"));
        }

        public static string GetGoogleBooksEditionId(Book book, Logger logger = null, string context = null)
        {
            foreach (var edition in GetOrderedEditions(book))
            {
                var id = NormalizeProviderId(edition?.GoogleBooksEditionId, "gb");
                if (!string.IsNullOrWhiteSpace(id))
                {
                    return id;
                }
            }

            return Fallback(book?.GoogleBooksId, "GoogleBooksId", logger, context, v => NormalizeProviderId(v, "gb"));
        }

        public static string GetAsin(Book book, Logger logger = null, string context = null)
        {
            foreach (var edition in GetOrderedEditions(book))
            {
                var id = NormalizeAmazonExternalId(edition?.Asin);
                if (!string.IsNullOrWhiteSpace(id))
                {
                    return id;
                }
            }

            return Fallback(book?.ASIN, "ASIN", logger, context, NormalizeAmazonExternalId);
        }

        public static string GetAudibleAsin(Book book, Logger logger = null, string context = null)
        {
            foreach (var edition in GetOrderedEditions(book))
            {
                var id = NormalizeAmazonExternalId(edition?.AudibleASIN);
                if (!string.IsNullOrWhiteSpace(id))
                {
                    return id;
                }
            }

            return Fallback(book?.AudibleASIN, "AudibleASIN", logger, context, NormalizeAmazonExternalId);
        }

        public static string GetIsbn10(Book book, Logger logger = null, string context = null)
        {
            foreach (var edition in GetOrderedEditions(book))
            {
                if (!string.IsNullOrWhiteSpace(edition?.Isbn10))
                {
                    return edition.Isbn10.Trim();
                }
            }

            return Fallback(book?.ISBN10, "ISBN10", logger, context, v => v?.Trim());
        }

        public static string GetIsbn13(Book book, Logger logger = null, string context = null)
        {
            foreach (var edition in GetOrderedEditions(book))
            {
                if (!string.IsNullOrWhiteSpace(edition?.Isbn13))
                {
                    return edition.Isbn13.Trim();
                }
            }

            return Fallback(book?.ISBN13, "ISBN13", logger, context, v => v?.Trim());
        }

        public static bool HasCanonicalEditionProviderId(Book book, string providerId, Logger logger = null, string context = null)
        {
            if (string.IsNullOrWhiteSpace(providerId))
            {
                return false;
            }

            var trimmed = providerId.Trim();
            var normalized = trimmed.Contains(":")
                ? ImportLists.ImportListProviderIdHelper.Normalize(trimmed, null)
                : trimmed;

            return GetCanonicalEditionProviderIds(book, logger, context)
                .Any(id => string.Equals(id, normalized, StringComparison.OrdinalIgnoreCase) ||
                           string.Equals(ProviderIdHelper.StripPrefix(id), normalized, StringComparison.OrdinalIgnoreCase));
        }

        public static List<string> GetEditionProviderIds(Edition edition)
        {
            var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (edition == null)
            {
                return ids.ToList();
            }

            foreach (var providerId in edition.RemoteProviderIds ?? Enumerable.Empty<string>())
            {
                AddEditionProviderIdVariants(ids, providerId);
            }

            AddEditionProviderIdVariants(ids, edition.ForeignEditionId);
            AddHardcoverEditionProviderIdVariants(ids, edition.HardcoverEditionId);
            AddEditionProviderIdVariants(ids, NormalizeGoodreadsEditionId(edition.GoodreadsEditionId));
            AddEditionProviderIdVariants(ids, NormalizeProviderIdOrNull(edition.OpenLibraryEditionId, "ol"));
            AddEditionProviderIdVariants(ids, NormalizeProviderIdOrNull(edition.GoogleBooksEditionId, "gb"));
            AddAmazonProviderIdVariants(ids, edition.AudibleASIN);
            AddAmazonProviderIdVariants(ids, edition.Asin);

            foreach (var asin in edition.Asins ?? Enumerable.Empty<string>())
            {
                AddAmazonProviderIdVariants(ids, asin);
            }

            AddProviderId(ids, edition.Isbn13);
            AddProviderId(ids, edition.Isbn10);

            return ids.ToList();
        }

        public static List<string> GetEditionRehomeTokens(Edition edition)
        {
            if (edition == null)
            {
                return new List<string>();
            }

            var stable = GetStableEditionRehomeTokens(edition);
            if (stable.Any())
            {
                return stable;
            }

            return GetAmazonEditionRehomeTokens(edition);
        }

        public static List<string> GetRemoteEditionRehomeTokens(Edition edition)
        {
            if (edition == null)
            {
                return new List<string>();
            }

            return GetStableEditionRehomeTokens(edition)
                .Concat(GetAmazonEditionRehomeTokens(edition))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(token => token, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        public static List<string> GetStableEditionRehomeTokens(Edition edition)
        {
            var stable = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (edition == null)
            {
                return stable.ToList();
            }

            AddHardcoverEditionRehomeToken(stable, edition.HardcoverEditionId);
            if (edition.GoodreadsEditionId.HasValue && edition.GoodreadsEditionId.Value > 0)
            {
                stable.Add($"gr:{edition.GoodreadsEditionId.Value}");
            }

            AddCanonicalRehomeToken(stable, edition.OpenLibraryEditionId, "ol");
            AddCanonicalRehomeToken(stable, edition.GoogleBooksEditionId, "gb");
            AddStableRehomeTokenFromForeignEditionId(stable, edition.ForeignEditionId);

            return stable.OrderBy(token => token, StringComparer.OrdinalIgnoreCase).ToList();
        }

        public static List<string> GetAmazonEditionRehomeTokens(Edition edition)
        {
            var amazon = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (edition == null)
            {
                return amazon.ToList();
            }

            AddAmazonRehomeToken(amazon, edition.Asin);
            AddAmazonRehomeToken(amazon, edition.AudibleASIN);
            foreach (var asin in edition.Asins ?? Enumerable.Empty<string>())
            {
                AddAmazonRehomeToken(amazon, asin);
            }

            return amazon.OrderBy(token => token, StringComparer.OrdinalIgnoreCase).ToList();
        }

        public static List<string> GetWantedEditionCopyTokens(Edition edition)
        {
            var stable = GetStableEditionRehomeTokens(edition);
            if (stable.Count > 0)
            {
                return stable;
            }

            // A primary Amazon identity can identify an Amazon-only copy; secondary ASINs cannot.
            var primary = GetPrimaryAmazonCopyToken(edition?.ForeignEditionId);
            return primary == null ? stable : new List<string> { primary };
        }

        private static string GetPrimaryAmazonCopyToken(string value)
        {
            if (value?.Trim().StartsWith("az:", StringComparison.OrdinalIgnoreCase) != true) return null;
            var tokens = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            AddAmazonRehomeToken(tokens, value);
            return tokens.FirstOrDefault();
        }

        public static List<Book> GetWantedEditionCopyCandidates(Book source, IEnumerable<Book> candidates)
        {
            var result = new List<Book>();
            if (source.MediaType != BookMediaType.Audiobook)
            {
                return result;
            }

            var sourceWorkIds = BookIdentity.GetStableWorkProviderIdentityTokens(source);
            var sourceAmazonId = GetPrimaryAmazonCopyToken(source.BaseBookId);
            foreach (var book in candidates.Where(book => book.AuthorId == source.AuthorId &&
                         book.MediaType == BookMediaType.Audiobook)
                         .OrderByDescending(book => book.Id == source.Id).ThenBy(book => book.Id))
            {
                var workIds = BookIdentity.GetStableWorkProviderIdentityTokens(book);
                var sameWork = book.Id == source.Id || sourceWorkIds.Overlaps(workIds);
                if (!sameWork && sourceWorkIds.Count == 0 && workIds.Count == 0 && sourceAmazonId != null)
                {
                    sameWork = string.Equals(sourceAmazonId, GetPrimaryAmazonCopyToken(book.BaseBookId), StringComparison.OrdinalIgnoreCase);
                }

                if (sameWork) result.Add(book);
            }

            return result;
        }

        public static Dictionary<int, Book> FindWantedEditionCopies(Book source, IEnumerable<Edition> requestedEditions, IEnumerable<Book> candidates, IReadOnlySet<int> filedEditionIds)
        {
            var result = new Dictionary<int, Book>();
            var byEditionId = new Dictionary<int, Book>();
            var byProviderId = new Dictionary<string, Book>(StringComparer.OrdinalIgnoreCase);
            var order = new Dictionary<int, int>();
            foreach (var book in GetWantedEditionCopyCandidates(source, candidates))
            {

                order.TryAdd(book.Id, order.Count);
                foreach (var edition in book.Editions.Where(edition =>
                             (edition.Monitored || filedEditionIds.Contains(edition.Id)) &&
                             EditionReadingFormat.IsAudiobook(edition.ReadingFormatId)))
                {
                    if (edition.Id > 0) byEditionId.TryAdd(edition.Id, book);
                    foreach (var token in GetWantedEditionCopyTokens(edition))
                    {
                        byProviderId.TryAdd(token, book);
                    }
                }
            }

            foreach (var edition in requestedEditions.Where(edition => edition.BookId == source.Id &&
                         EditionReadingFormat.IsAudiobook(edition.ReadingFormatId)))
            {
                byEditionId.TryGetValue(edition.Id, out var existing);
                foreach (var token in GetWantedEditionCopyTokens(edition))
                {
                    if (byProviderId.TryGetValue(token, out var candidate) &&
                        (existing == null || order[candidate.Id] < order[existing.Id]))
                    {
                        existing = candidate;
                    }
                }

                if (existing != null) result[edition.Id] = existing;
            }

            return result;
        }

        public static string GetTrustedForeignEditionId(Edition edition)
        {
            if (edition == null)
            {
                return null;
            }

            var hardcover = NormalizeHardcoverEditionIdValue(edition.HardcoverEditionId);
            if (!string.IsNullOrWhiteSpace(hardcover))
            {
                return $"hc:edition:{hardcover}";
            }

            var goodreads = NormalizeGoodreadsEditionId(edition.GoodreadsEditionId);
            if (!string.IsNullOrWhiteSpace(goodreads))
            {
                return goodreads;
            }

            var audibleAsin = NormalizeAmazonProviderId(edition.AudibleASIN);
            if (!string.IsNullOrWhiteSpace(audibleAsin))
            {
                return audibleAsin;
            }

            var asin = NormalizeAmazonProviderId(edition.Asin);
            if (!string.IsNullOrWhiteSpace(asin))
            {
                return asin;
            }

            foreach (var value in edition.Asins ?? Enumerable.Empty<string>())
            {
                var normalized = NormalizeAmazonProviderId(value);
                if (!string.IsNullOrWhiteSpace(normalized))
                {
                    return normalized;
                }
            }

            var existing = NormalizeTrustedForeignEditionId(edition.ForeignEditionId);
            if (!string.IsNullOrWhiteSpace(existing))
            {
                return existing;
            }

            return null;
        }

        public static string GetReadarrFacadeHardcoverEditionId(Edition edition)
        {
            if (edition == null)
            {
                return null;
            }

            var hardcoverEditionId = NormalizeHardcoverEditionIdValue(edition.HardcoverEditionId);
            if (!string.IsNullOrWhiteSpace(hardcoverEditionId))
            {
                return hardcoverEditionId;
            }

            return NormalizeHardcoverEditionIdValue(edition.ForeignEditionId);
        }

        public static string GetReadarrFacadeGoodreadsEditionId(Edition edition)
        {
            if (edition == null)
            {
                return null;
            }

            var goodreadsEditionId = NormalizeGoodreadsEditionId(edition.GoodreadsEditionId);
            if (!string.IsNullOrWhiteSpace(goodreadsEditionId))
            {
                return ProviderIdHelper.StripPrefix(goodreadsEditionId);
            }

            var foreignEditionId = StripKnownEditionMediaSuffix(edition.ForeignEditionId);
            var canonicalForeignId = foreignEditionId?.StartsWith("gr:", StringComparison.OrdinalIgnoreCase) == true
                ? NormalizeProviderIdOrNull(foreignEditionId, "gr") : null;
            if (!string.IsNullOrWhiteSpace(canonicalForeignId))
            {
                return ProviderIdHelper.StripPrefix(canonicalForeignId);
            }

            // A facade transport alias must not invent or replace the edition's stored primary identity.
            return GetEditionProviderIds(edition)
                .Where(id => id.StartsWith("gr:", StringComparison.OrdinalIgnoreCase))
                .Select(id => NormalizeProviderIdOrNull(StripKnownEditionMediaSuffix(id), "gr"))
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .OrderBy(id => id, StringComparer.Ordinal)
                .Select(ProviderIdHelper.StripPrefix)
                .FirstOrDefault();
        }

        public static bool IsExplicitEditionProviderId(string providerId) =>
            providerId?.StartsWith("hc-ed:", StringComparison.OrdinalIgnoreCase) == true ||
            providerId?.StartsWith("gr-ed:", StringComparison.OrdinalIgnoreCase) == true ||
            providerId?.StartsWith("hc:edition:", StringComparison.OrdinalIgnoreCase) == true;

        public static string NormalizeRequestedEditionProviderId(string providerId)
        {
            var value = providerId?.Trim();
            foreach (var prefix in new[] { "hc", "gr" })
            {
                if (value?.StartsWith(prefix + "-ed:", StringComparison.OrdinalIgnoreCase) == true)
                {
                    return prefix + ":" + value.Substring(prefix.Length + 4);
                }
            }

            return value;
        }

        public static string NormalizeEditionLookupId(string providerId)
        {
            var normalized = NormalizeRequestedEditionProviderId(providerId);
            return normalized?.StartsWith("hc:edition:", StringComparison.OrdinalIgnoreCase) == true
                ? "hc:" + NormalizeHardcoverEditionIdValue(normalized) : normalized;
        }

        public static bool EditionMatchesProviderId(Edition edition, string providerId)
        {
            if (edition == null || string.IsNullOrWhiteSpace(providerId))
            {
                return false;
            }

            var editionIds = new HashSet<string>(GetEditionProviderIds(edition), StringComparer.OrdinalIgnoreCase);
            if (editionIds.Count == 0)
            {
                return false;
            }

            providerId = NormalizeRequestedEditionProviderId(providerId);
            var requestedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            AddEditionProviderIdVariants(requestedIds, providerId);
            AddHardcoverEditionProviderIdVariants(requestedIds, providerId);

            return requestedIds.Any(editionIds.Contains);
        }

        public static bool EditionsMatch(Edition left, Edition right)
        {
            if (left == null || right == null)
            {
                return false;
            }

            var leftIds = new HashSet<string>(GetEditionProviderIds(left), StringComparer.OrdinalIgnoreCase);
            return leftIds.Count > 0 && GetEditionProviderIds(right).Any(leftIds.Contains);
        }

        private static List<Edition> GetOrderedEditions(Book book)
        {
            if (book?.Editions == null)
            {
                return new List<Edition>();
            }

            var editions = book.Editions
                .Where(e => e != null)
                .ToList();

            return editions
                .OrderByDescending(e => e.Monitored ? 1 : 0)
                .ThenByDescending(e => e.ManualAdd ? 1 : 0)
                .ThenBy(e => e.Id <= 0 ? int.MaxValue : e.Id)
                .ThenBy(e => e.ForeignEditionId ?? string.Empty, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        private static string NormalizeProviderId(string value, string expectedPrefix)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return null;
            }

            if (ProviderIdHelper.ContainsProviderIdArtifact(value))
            {
                return null;
            }

            if (string.IsNullOrWhiteSpace(expectedPrefix) &&
                !value.Contains(":", StringComparison.Ordinal))
            {
                return null;
            }

            return ProviderIdHelper.Canonicalize(value.Trim(), expectedPrefix);
        }

        private static string NormalizeProviderIdOrNull(string value, string expectedPrefix)
        {
            try
            {
                return NormalizeProviderId(value, expectedPrefix);
            }
            catch (InvalidOperationException)
            {
                return null;
            }
        }

        private static string NormalizeGoodreadsEditionId(long? id)
        {
            return id.HasValue && id.Value > 0
                ? $"gr:{id.Value}"
                : null;
        }

        private static string NormalizeHardcoverEditionId(string value)
        {
            if (string.IsNullOrWhiteSpace(value) ||
                ProviderIdHelper.ContainsProviderIdArtifact(value))
            {
                return null;
            }

            return value.Trim();
        }

        private static string NormalizeAmazonExternalId(string value)
        {
            if (string.IsNullOrWhiteSpace(value) ||
                ProviderIdHelper.ContainsProviderIdArtifact(value))
            {
                return null;
            }

            return ProviderIdHelper.StripPrefix(value).Trim().ToUpperInvariant();
        }

        private static string NormalizeAmazonProviderId(string value)
        {
            var asin = NormalizeAmazonExternalId(value);
            return string.IsNullOrWhiteSpace(asin)
                ? null
                : $"az:{asin}";
        }

        private static string NormalizeTrustedForeignEditionId(string value)
        {
            if (string.IsNullOrWhiteSpace(value) ||
                ProviderIdHelper.ContainsProviderIdArtifact(value))
            {
                return null;
            }

            var trimmed = value.Trim();

            if (trimmed.StartsWith("hc:edition:", StringComparison.OrdinalIgnoreCase))
            {
                var raw = NormalizeHardcoverEditionIdValue(trimmed);
                return string.IsNullOrWhiteSpace(raw) ? null : $"hc:edition:{raw}";
            }

            if (trimmed.StartsWith("az:", StringComparison.OrdinalIgnoreCase))
            {
                return NormalizeAmazonProviderId(trimmed);
            }

            return null;
        }

        private static void AddStableRehomeTokenFromForeignEditionId(HashSet<string> tokens, string foreignEditionId)
        {
            var value = StripKnownEditionMediaSuffix(foreignEditionId);
            if (string.IsNullOrWhiteSpace(value))
            {
                return;
            }

            if (value.StartsWith("hc:edition:", StringComparison.OrdinalIgnoreCase))
            {
                AddHardcoverEditionRehomeToken(tokens, value);
                return;
            }

            if (value.StartsWith("gr:", StringComparison.OrdinalIgnoreCase))
            {
                AddCanonicalRehomeToken(tokens, value, "gr");
                return;
            }

            if (value.StartsWith("ol:", StringComparison.OrdinalIgnoreCase))
            {
                AddCanonicalRehomeToken(tokens, value, "ol");
                return;
            }

            if (value.StartsWith("gb:", StringComparison.OrdinalIgnoreCase))
            {
                AddCanonicalRehomeToken(tokens, value, "gb");
            }
        }

        private static void AddHardcoverEditionRehomeToken(HashSet<string> tokens, string value)
        {
            value = StripKnownEditionMediaSuffix(value);
            if (string.IsNullOrWhiteSpace(value) || ProviderIdHelper.ContainsProviderIdArtifact(value))
            {
                return;
            }

            var raw = value.Trim();
            if (raw.StartsWith("hc:edition:", StringComparison.OrdinalIgnoreCase))
            {
                raw = raw.Substring("hc:edition:".Length);
            }

            raw = ProviderIdHelper.StripPrefix(raw)?.Trim();
            if (string.IsNullOrWhiteSpace(raw) || raw.Contains(":"))
            {
                return;
            }

            tokens.Add($"hc:edition:{raw}");
        }

        private static void AddCanonicalRehomeToken(HashSet<string> tokens, string value, string expectedPrefix)
        {
            value = StripKnownEditionMediaSuffix(value);
            if (string.IsNullOrWhiteSpace(value))
            {
                return;
            }

            try
            {
                var normalized = ProviderIdHelper.Canonicalize(value, expectedPrefix);
                if (!string.IsNullOrWhiteSpace(normalized))
                {
                    tokens.Add(normalized);
                }
            }
            catch (InvalidOperationException)
            {
            }
        }

        private static void AddAmazonRehomeToken(HashSet<string> tokens, string value)
        {
            value = StripKnownEditionMediaSuffix(value);
            if (string.IsNullOrWhiteSpace(value) || ProviderIdHelper.ContainsProviderIdArtifact(value))
            {
                return;
            }

            var raw = ProviderIdHelper.StripPrefix(value)?.Trim();
            if (string.IsNullOrWhiteSpace(raw) || raw.Contains(":"))
            {
                return;
            }

            try
            {
                var normalized = ProviderIdHelper.WithPrefix("az", raw);
                if (!string.IsNullOrWhiteSpace(normalized))
                {
                    tokens.Add(normalized);
                }
            }
            catch (InvalidOperationException)
            {
            }
        }

        private static void AddEditionProviderIdVariants(HashSet<string> ids, string value)
        {
            AddProviderIdVariants(ids, value);

            var trimmed = value?.Trim();
            var withoutMediaSuffix = StripKnownEditionMediaSuffix(trimmed);
            if (!string.Equals(trimmed, withoutMediaSuffix, StringComparison.OrdinalIgnoreCase))
            {
                AddProviderIdVariants(ids, withoutMediaSuffix);
            }
        }

        private static void AddHardcoverEditionProviderIdVariants(HashSet<string> ids, string value)
        {
            var raw = NormalizeHardcoverEditionIdValue(value);
            if (string.IsNullOrWhiteSpace(raw))
            {
                return;
            }

            AddProviderId(ids, raw);
            AddProviderId(ids, $"hc:{raw}");
            AddProviderId(ids, $"hc:edition:{raw}");
        }

        private static void AddAmazonProviderIdVariants(HashSet<string> ids, string value)
        {
            var asin = NormalizeAmazonExternalId(value);
            if (string.IsNullOrWhiteSpace(asin))
            {
                return;
            }

            AddProviderId(ids, asin);
            AddProviderId(ids, $"az:{asin}");
        }

        private static void AddProviderIdVariants(HashSet<string> ids, string value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return;
            }

            var trimmed = value.Trim();
            var withoutMediaSuffix = StripKnownEditionMediaSuffix(trimmed);
            if (string.IsNullOrWhiteSpace(withoutMediaSuffix))
            {
                return;
            }

            AddProviderId(ids, trimmed);
            AddProviderId(ids, withoutMediaSuffix);

            if (withoutMediaSuffix.StartsWith("hc:edition:", StringComparison.OrdinalIgnoreCase) ||
                withoutMediaSuffix.StartsWith("hc:", StringComparison.OrdinalIgnoreCase))
            {
                AddHardcoverEditionProviderIdVariants(ids, withoutMediaSuffix);
                return;
            }

            // Do not add stripped raw IDs for provider-prefixed values. gr:123 and hc:123
            // are different provider identities, even though their local numeric parts match.
        }

        private static void AddProviderId(HashSet<string> ids, string value)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                ids.Add(value.Trim());
            }
        }

        private static readonly string[] EditionMediaSuffixes = { "-audiobook", "-ebook" };

        public static List<string> GetStoredEditionProviderIdVariants(string providerId)
        {
            var normalized = NormalizeRequestedEditionProviderId(providerId);
            var ids = GetEditionProviderIds(new Edition { ForeignEditionId = normalized });
            return ids.SelectMany(id => new[] { id }.Concat(EditionMediaSuffixes.Select(suffix => id + suffix)))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }

        private static string StripKnownEditionMediaSuffix(string value)
        {
            if (string.IsNullOrWhiteSpace(value) ||
                ProviderIdHelper.ContainsProviderIdArtifact(value))
            {
                return null;
            }

            var trimmed = value.Trim();
            var suffix = EditionMediaSuffixes.FirstOrDefault(value => trimmed.EndsWith(value, StringComparison.OrdinalIgnoreCase));
            return suffix == null ? trimmed : trimmed.Substring(0, trimmed.Length - suffix.Length);
        }

        private static string NormalizeHardcoverEditionIdValue(string value)
        {
            var trimmed = StripKnownEditionMediaSuffix(value);
            if (string.IsNullOrWhiteSpace(trimmed))
            {
                return null;
            }

            if (trimmed.Contains(":", StringComparison.Ordinal) &&
                !trimmed.StartsWith("hc:", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            if (trimmed.StartsWith("hc:edition:", StringComparison.OrdinalIgnoreCase))
            {
                trimmed = trimmed.Substring("hc:edition:".Length);
            }
            else if (trimmed.StartsWith("hc:", StringComparison.OrdinalIgnoreCase))
            {
                trimmed = trimmed.Substring("hc:".Length);
            }

            return string.IsNullOrWhiteSpace(trimmed) ? null : trimmed;
        }

        private static string Fallback(string legacyValue, string field, Logger logger, string context, Func<string, string> normalize)
        {
            if (string.IsNullOrWhiteSpace(legacyValue))
            {
                return null;
            }

            var normalized = normalize?.Invoke(legacyValue);
            if (string.IsNullOrWhiteSpace(normalized))
            {
                return null;
            }

            logger?.Debug("[BOOK-EDITION-FALLBACK] context={0} field={1} value={2}", context ?? "unknown", field, normalized);
            return normalized;
        }

        private static void Add(List<string> values, string value)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                values.Add(value);
            }
        }
    }
}
