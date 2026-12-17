using System.Collections.Generic;

namespace NzbDrone.Core.MediaFiles.TagExtraction
{
    // Readers only decode their native fields. A new field is retained by default.
    internal static class TagValues
    {
        internal static void AddTag(this Dictionary<string, List<string>> tags, string key, string value)
        {
            if (string.IsNullOrWhiteSpace(value) || TagExclusionPolicy.IsExtractionNoiseKey(key)) return;
            if (!tags.TryGetValue(key, out var values)) tags[key] = values = new List<string>();
            values.Add(value);
        }

        // Generated aliases and a second reader are views of the same tags.
        internal static void MergeTags(this Dictionary<string, List<string>> tags, string key, IEnumerable<string> values)
        {
            foreach (var value in values)
            {
                if (!tags.TryGetValue(key, out var existing) || !existing.Contains(value)) tags.AddTag(key, value);
            }
        }

        internal static void AddTags(this Dictionary<string, List<string>> tags, string key, IEnumerable<string> values)
        {
            if (values == null) return;
            foreach (var value in values) tags.AddTag(key, value);
        }
    }
}
