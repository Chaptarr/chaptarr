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
using NzbDrone.Core.Organizer;

namespace NzbDrone.Core.MetadataSource.Hardcover
{
    public interface IHardcoverRenameSeries
    {
        void Load(List<BookFile> files);
    }

    public class HardcoverRenameSeries : IHardcoverRenameSeries
    {
        private const string Query = @"query RenameSeries($ids: [Int!]!) {
            editions(where: {id: {_in: $ids}}) {
                id book { book_series { position series { id name } } }
            }
        }";

        private readonly IHttpClient _http;
        private readonly IConfigService _config;
        private readonly INamingConfigService _naming;
        private readonly ICached<SeriesBookLink> _cache;

        public HardcoverRenameSeries(IHttpClient http, IConfigService config, INamingConfigService naming, ICacheManager cache)
        {
            _http = http;
            _config = config;
            _naming = naming;
            _cache = cache.GetCache<SeriesBookLink>(GetType());
        }

        internal static int EditionId(BookFile file)
        {
            var edition = file.Edition;
            if (edition?.Book == null || BookSeries.Select(edition.Book) != null)
            {
                return 0;
            }

            var match = Regex.Match(edition.ForeignEditionId ?? "", @"^hc:edition:(\d+)(?:-ebook|-audiobook)?$", RegexOptions.IgnoreCase);
            return int.TryParse(match.Groups[1].Value, out var id) ? id : 0;
        }

        public void Load(List<BookFile> files)
        {
            foreach (var file in files)
            {
                file.RenameSeries = null;
            }

            if (!_config.HardcoverEnabled || string.IsNullOrWhiteSpace(_config.HardcoverApiToken))
            {
                return;
            }

            var naming = _naming.GetConfig();
            var pending = files.Where(file => naming.GetForMediaType(file.MediaType).StandardBookFormat
                    ?.Contains("Series", StringComparison.OrdinalIgnoreCase) == true)
                .ToLookup(EditionId);

            foreach (var group in pending.Where(group => group.Key > 0))
            {
                var cached = _cache.Find(group.Key.ToString());
                if (cached != null)
                {
                    foreach (var file in group)
                    {
                        file.RenameSeries = cached;
                    }
                }
            }

            var missing = pending.Where(group => group.Key > 0 && group.First().RenameSeries == null);
            foreach (var ids in missing.Select(group => group.Key).Chunk(50))
            {
                var request = new HttpRequestBuilder("https://api.hardcover.app/v1/graphql")
                    .SetHeader("Content-Type", "application/json")
                    .SetHeader("User-Agent", ExternalImageRequestHeaders.GetRandomUserAgent())
                    .Build();
                request.Method = HttpMethod.Post;
                request.RequestTimeout = TimeSpan.FromSeconds(8);
                request.Headers.Add("Authorization", $"Bearer {_config.HardcoverApiToken}");
                request.SetContent(JsonSerializer.Serialize(new { query = Query, variables = new { ids } }));

                // Fail before moving any files if Hardcover cannot confirm the preview.
                using var document = JsonDocument.Parse(_http.Execute(request).Content);
                var root = document.RootElement;
                if (root.TryGetProperty("errors", out _))
                {
                    throw new InvalidOperationException("Hardcover could not resolve series for rename.");
                }

                foreach (var edition in root.GetProperty("data").GetProperty("editions").EnumerateArray())
                {
                    var id = edition.GetProperty("id").GetInt32();
                    var link = Select(edition);
                    if (link == null)
                    {
                        continue;
                    }

                    _cache.Set(id.ToString(), link, TimeSpan.FromMinutes(15));
                    foreach (var file in pending[id])
                    {
                        file.RenameSeries = link;
                    }
                }
            }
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
