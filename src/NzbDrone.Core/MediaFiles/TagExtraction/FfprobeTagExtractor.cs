using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace NzbDrone.Core.MediaFiles.TagExtraction
{
    public class FfprobeTagExtractor : ITagExtractorWithDuration
    {
        private readonly IExternalToolsService _externalTools;
        private readonly Lazy<bool> _isAvailable;

        public FfprobeTagExtractor(IExternalToolsService externalTools)
        {
            _externalTools = externalTools;
            _isAvailable = new Lazy<bool>(() =>
            {
                try
                {
                    return _externalTools.IsFFprobeAvailable();
                }
                catch
                {
                    return false;
                }
            });
        }

        public bool IsAvailable => _isAvailable.Value;

        public int Priority => 3;
        public string Name => "FFprobe";

        public Dictionary<string, List<string>> ExtractTags(string path)
        {
            return ExtractTagsAndDuration(path).Tags;
        }

        public (Dictionary<string, List<string>> Tags, int? DurationSeconds) ExtractTagsAndDuration(string path)
        {
            var tags = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            int? durationSeconds = null;

            if (string.IsNullOrWhiteSpace(path))
            {
                return (tags, durationSeconds);
            }

            var json = _externalTools.ExecuteFFprobe(
                new[]
                {
                    "-v", "quiet",
                    "-print_format", "json",
                    "-select_streams", "a",
                    "-show_entries", "format=duration:format_tags:stream_tags",
                    path
                },
                timeoutMs: 20000);

            if (string.IsNullOrWhiteSpace(json))
            {
                throw new InvalidDataException("FFprobe returned no metadata output.");
            }

            try
            {
                using var document = JsonDocument.Parse(json);

                if (!document.RootElement.TryGetProperty("format", out var formatElement))
                {
                    throw new InvalidDataException("FFprobe output did not contain a format object.");
                }

                if (formatElement.TryGetProperty("duration", out var durationElement))
                {
                    var durationText = durationElement.ValueKind switch
                    {
                        JsonValueKind.String => durationElement.GetString(),
                        JsonValueKind.Number => durationElement.ToString(),
                        _ => null
                    };

                    if (!string.IsNullOrWhiteSpace(durationText) &&
                        double.TryParse(durationText, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var seconds) &&
                        seconds > 0)
                    {
                        durationSeconds = (int)Math.Round(seconds);
                    }
                }

                ReadFields(formatElement);
                if (document.RootElement.TryGetProperty("streams", out var streams))
                {
                    foreach (var stream in streams.EnumerateArray()) ReadFields(stream);
                }

                void ReadFields(JsonElement container)
                {
                    if (!container.TryGetProperty("tags", out var fields) || fields.ValueKind != JsonValueKind.Object) return;
                    foreach (var property in fields.EnumerateObject())
                    {
                        if (property.Value.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var value in property.Value.EnumerateArray()) Add(property.Name, value);
                        }
                        else Add(property.Name, property.Value);
                    }
                }

                void Add(string key, JsonElement value)
                {
                    if (value.ValueKind is JsonValueKind.String or JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False)
                        tags.AddTag(key, value.ToString());
                }
            }
            catch (JsonException ex)
            {
                throw new InvalidDataException("FFprobe returned invalid metadata JSON.", ex);
            }

            return (tags, durationSeconds);
        }
    }
}
