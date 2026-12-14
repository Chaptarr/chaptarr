using System;
using System.Collections.Generic;
using System.Linq;

namespace NzbDrone.Core.Parser
{
    /// <summary>
    /// Candidate-relative account of the exact token positions consumed from one observed value.
    /// OccurrenceKey intentionally omits the tag label: raw/canonical aliases carrying the same
    /// normalized value are one conservative occurrence, not independent votes.
    /// </summary>
    internal sealed class TitleOccurrenceExplanation
    {
        public string OccurrenceKey { get; set; }
        public string FieldName { get; set; }
        public bool IsNearExact { get; set; }
        public bool IsSeriesContext { get; set; }
        public HashSet<int> MeaningfulConsumedIndexes { get; set; } = new HashSet<int>();
        public IReadOnlyList<string> NearbyUnexplainedTokens { get; set; } = Array.Empty<string>();

        // File matching can spend a different author credit in each owner view. Same-view
        // comparisons retain their residual identities. Cross-view comparisons use only
        // proven original value/position identity. Release matching leaves these unset.
        public string OriginalOccurrenceKey { get; set; }
        public HashSet<int> OriginalConsumedIndexes { get; set; }
    }

    internal static class TitleOccurrenceComparison
    {
        internal static bool ExplainsTitle(TitleOccurrenceExplanation title, IReadOnlyList<TitleOccurrenceExplanation> explanations)
        {
            var remaining = new HashSet<int>(title.MeaningfulConsumedIndexes);
            foreach (var explanation in explanations.Where(item =>
                string.Equals(item.OccurrenceKey, title.OccurrenceKey, StringComparison.Ordinal) &&
                (!item.IsNearExact || title.IsNearExact)))
            {
                remaining.ExceptWith(explanation.MeaningfulConsumedIndexes);
            }

            return remaining.Count == 0;
        }

        private static bool TryComparableIndexes(TitleOccurrenceExplanation left, TitleOccurrenceExplanation right,
            bool compareOriginal, out HashSet<int> leftIndexes, out HashSet<int> rightIndexes)
        {
            var leftKey = compareOriginal ? left.OriginalOccurrenceKey : left.OccurrenceKey;
            var rightKey = compareOriginal ? right.OriginalOccurrenceKey : right.OccurrenceKey;
            leftIndexes = compareOriginal ? left.OriginalConsumedIndexes : left.MeaningfulConsumedIndexes;
            rightIndexes = compareOriginal ? right.OriginalConsumedIndexes : right.MeaningfulConsumedIndexes;
            return leftIndexes != null && rightIndexes != null &&
                (!compareOriginal || !string.IsNullOrWhiteSpace(leftKey)) &&
                string.Equals(leftKey, rightKey, StringComparison.Ordinal);
        }

        internal static bool StrictlyExplainsMoreOfSameOccurrence(
            TitleOccurrenceExplanation left,
            TitleOccurrenceExplanation right,
            bool compareOriginal = false)
        {
            if (left == null || right == null ||
                string.IsNullOrWhiteSpace(compareOriginal ? left.OriginalOccurrenceKey : left.OccurrenceKey) ||
                !TryComparableIndexes(left, right, compareOriginal, out var leftIndexes, out var rightIndexes))
            {
                return false;
            }

            // A fuzzy explanation cannot displace an exact explanation merely by consuming more positions.
            if (left.IsNearExact && !right.IsNearExact)
            {
                return false;
            }

            return leftIndexes.IsProperSupersetOf(rightIndexes);
        }

        internal static List<TitleOccurrenceExplanation> MaximalExplanations(
            IReadOnlyList<TitleOccurrenceExplanation> explanations, bool compareOriginal = false) =>
            explanations.Where(explanation => !explanations.Any(other =>
                !ReferenceEquals(other, explanation) &&
                other.IsSeriesContext == explanation.IsSeriesContext &&
                StrictlyExplainsMoreOfSameOccurrence(other, explanation, compareOriginal))).ToList();

        internal static int CompareWorkOccurrenceExplanations(
            IReadOnlyList<TitleOccurrenceExplanation> left,
            IReadOnlyList<TitleOccurrenceExplanation> right,
            bool allowSeriesContext,
            bool compareOriginal = false)
        {
            var leftTitles = left.Where(item => !item.IsSeriesContext).ToList();
            var rightTitles = right.Where(item => !item.IsSeriesContext).ToList();
            bool Covers(TitleOccurrenceExplanation explanation, TitleOccurrenceExplanation title) =>
                (!explanation.IsNearExact || title.IsNearExact) &&
                TryComparableIndexes(explanation, title, compareOriginal, out var explanationIndexes, out var titleIndexes) &&
                explanationIndexes.IsSupersetOf(titleIndexes);

            bool ExplainsConnectedEvidence(
                IReadOnlyList<TitleOccurrenceExplanation> explanations,
                IReadOnlyList<TitleOccurrenceExplanation> titles,
                IReadOnlyList<TitleOccurrenceExplanation> otherExplanations,
                IReadOnlyList<TitleOccurrenceExplanation> otherTitles) =>
                explanations.Any(item => item.IsSeriesContext) && otherTitles.Count > 0 &&
                otherTitles.All(title => explanations.Any(item => Covers(item, title))) &&
                titles.Any(title => !title.IsNearExact && !otherExplanations.Any(item => Covers(item, title)));

            var leftExplainsMore = allowSeriesContext && ExplainsConnectedEvidence(left, leftTitles, right, rightTitles);
            var rightExplainsMore = allowSeriesContext && ExplainsConnectedEvidence(right, rightTitles, left, leftTitles);
            if (leftExplainsMore != rightExplainsMore)
            {
                return leftExplainsMore ? 1 : -1;
            }

            // A book's own series can explain an otherwise competing title; without that
            // connection, preserve the strict title comparison within each physical value.
            leftExplainsMore = leftTitles.Any(item => rightTitles.Any(other => StrictlyExplainsMoreOfSameOccurrence(item, other, compareOriginal)));
            rightExplainsMore = rightTitles.Any(item => leftTitles.Any(other => StrictlyExplainsMoreOfSameOccurrence(item, other, compareOriginal)));
            return leftExplainsMore == rightExplainsMore ? 0 : leftExplainsMore ? 1 : -1;
        }
    }
}
