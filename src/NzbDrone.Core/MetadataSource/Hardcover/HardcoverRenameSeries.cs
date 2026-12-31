using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using NzbDrone.Common.Cache;
using NzbDrone.Common.Http;
using NzbDrone.Core.Books;
using NzbDrone.Core.Configuration;
using NzbDrone.Core.MediaFiles;

namespace NzbDrone.Core.MetadataSource.Hardcover
{
    public interface IHardcoverRenameSeries
    {
        bool Load(List<BookFile> files);
    }

    public class HardcoverRenameSeries : IHardcoverRenameSeries
    {
        private const string Query = @"query RenameSeries($ids: [Int!]!, $isbns: [String!]!) {
            editions(where: {_or: [{id: {_in: $ids}}, {isbn_13: {_in: $isbns}}]}) {
                id title isbn_13 book { book_series { position series { id name } } }
            }
        }";

        private readonly IHttpClient _http;
        private readonly IConfigService _config;
        private readonly ICached<HardcoverNamingData> _cache;

        public HardcoverRenameSeries(IHttpClient http, IConfigService config, ICacheManager cache)
        {
            _http = http;
            _config = config;
            _cache = cache.GetCache<HardcoverNamingData>(GetType());
        }

        private static string LookupKey(BookFile file)
        {
            var edition = file.Edition;
            foreach (var value in new[] { edition?.ForeignEditionId, edition?.HardcoverEditionId })
            {
                var match = Regex.Match(value ?? "", @"^(?:hc:(?:edition:)?)?(\d+)(?:-ebook|-audiobook)?$", RegexOptions.IgnoreCase);
                if (int.TryParse(match.Groups[1].Value, out var id) && id > 0 &&
                    (value == edition.HardcoverEditionId || value.StartsWith("hc:", StringComparison.OrdinalIgnoreCase)))
                {
                    return id.ToString();
                }
            }

            return Regex.IsMatch(edition?.Isbn13 ?? "", @"^[0-9]{13}$") ? edition.Isbn13 : null;
        }

        public bool Load(List<BookFile> files)
        {
            foreach (var file in files)
            {
                file.HardcoverNaming = null;
            }

            if (!_config.HardcoverOnlyNaming)
            {
                return false;
            }

            var missing = new HardcoverNamingData(null, null, "No unique Hardcover edition was found.");
            var connected = _config.HardcoverEnabled && !string.IsNullOrWhiteSpace(_config.HardcoverApiToken);
            var pending = new Dictionary<string, List<BookFile>>();
            foreach (var file in files)
            {
                var key = LookupKey(file);
                if (!connected || key == null)
                {
                    file.HardcoverNaming = connected ? missing : new HardcoverNamingData(null, null, "Connect Hardcover to organize files.");
                    continue;
                }

                if (_cache.Find(key) is HardcoverNamingData cached)
                {
                    file.HardcoverNaming = cached;
                    continue;
                }

                if (!pending.TryGetValue(key, out var group))
                {
                    group = new List<BookFile>();
                    pending.Add(key, group);
                }

                group.Add(file);
            }

            foreach (var keys in pending.Keys.Chunk(50))
            {
                var ids = keys.Where(key => key.Length != 13).Select(int.Parse).ToArray();
                var isbns = keys.Where(key => key.Length == 13).ToArray();
                var request = new HttpRequestBuilder("https://api.hardcover.app/v1/graphql")
                    .SetHeader("Content-Type", "application/json")
                    .SetHeader("User-Agent", ExternalImageRequestHeaders.GetRandomUserAgent())
                    .Build();
                request.Method = HttpMethod.Post;
                request.RequestTimeout = TimeSpan.FromSeconds(8);
                request.Headers.Add("Authorization", $"Bearer {_config.HardcoverApiToken}");
                request.SetContent(JsonSerializer.Serialize(new { query = Query, variables = new { ids, isbns } }));

                // Fail before moving any files if Hardcover cannot confirm the preview.
                using var document = JsonDocument.Parse(_http.Execute(request).Content);
                var root = document.RootElement;
                if (root.TryGetProperty("errors", out _))
                {
                    throw new InvalidOperationException("Hardcover could not resolve series for rename.");
                }

                var editions = root.GetProperty("data").GetProperty("editions").EnumerateArray().ToList();
                foreach (var key in keys)
                {
                    var field = key.Length == 13 ? "isbn_13" : "id";
                    var matches = editions.Where(e => e.GetProperty(field).ToString() == key).ToList();
                    var data = missing;
                    if (matches.Count == 1 && !string.IsNullOrWhiteSpace(matches[0].GetProperty("title").GetString()))
                    {
                        var edition = matches[0];
                        var link = Select(edition);
                        var book = edition.GetProperty("book");
                        var ambiguous = book.ValueKind != JsonValueKind.Object ||
                            (link == null && book.GetProperty("book_series").GetArrayLength() > 0);
                        data = new HardcoverNamingData(edition.GetProperty("title").GetString(), link,
                            ambiguous ? "Hardcover series membership is ambiguous." : null);
                    }

                    _cache.Set(key, data, TimeSpan.FromMinutes(15));
                    foreach (var file in pending[key])
                    {
                        file.HardcoverNaming = data;
                    }
                }
            }

            return true;
        }

        internal static SeriesBookLink Select(JsonElement edition)
        {
            if (edition.GetProperty("book").ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var links = edition.GetProperty("book").GetProperty("book_series").EnumerateArray()
                .Where(row => row.GetProperty("series").ValueKind == JsonValueKind.Object)
                .Select(row => new SeriesBookLink
                {
                    Position = row.GetProperty("position").ToString(),
                    Series = new Series
                    {
                        HardcoverSeriesId = "hc:" + row.GetProperty("series").GetProperty("id"),
                        Title = row.GetProperty("series").GetProperty("name").GetString()
                    }
                })
                .Where(link => !string.IsNullOrWhiteSpace(link.Series.Value.Title))
                .ToList();

            // A featured subseries can restart numbering. Only infer a parent when
            // every other name extends it, never by sorting positions across series.
            return links.FirstOrDefault(parent => links.All(link => ReferenceEquals(link, parent) ||
                link.Series.Value.Title.StartsWith(parent.Series.Value.Title + ", ", StringComparison.OrdinalIgnoreCase) ||
                link.Series.Value.Title.StartsWith(parent.Series.Value.Title + ": ", StringComparison.OrdinalIgnoreCase)));
        }
    }
}
