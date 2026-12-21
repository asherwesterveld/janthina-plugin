using Track = Jellyfin.Plugin.Janthina.Services.RecommendationEngine.TrackCandidate;

namespace Jellyfin.Plugin.Janthina.Services;

internal static class MixSelection
{
    // Build evidence only from the caller's visible, lane-eligible tracks.
    internal static Dictionary<Guid, int> PlayedAlbums(IEnumerable<Track> pool) => pool
        .Where(t => t.Plays > 0 && t.AlbumId.HasValue && t.AlbumId != Guid.Empty)
        .GroupBy(t => t.AlbumId!.Value)
        .ToDictionary(g => g.Key, g => g.Select(t => t.Id).Distinct().Count());

    internal static HashSet<string> TopGenres(IEnumerable<Track> pool) => pool
        .Where(t => t.Plays > 0 || t.IsFavorite)
        .SelectMany(t => t.Genres.Where(g => !string.IsNullOrWhiteSpace(g))
            .Distinct(StringComparer.OrdinalIgnoreCase).Select(g => (Genre: g, Weight: 1 + t.Affinity)))
        .GroupBy(x => x.Genre, StringComparer.OrdinalIgnoreCase)
        .OrderByDescending(g => g.Sum(x => x.Weight))
        .ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
        .Take(4).Select(g => g.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);

    internal sealed record Ranked(Track Track, double Score, string Slice);

    // Soft budgets: reserve slots when both pools have evidence. Backfill from
    // the overall ranking if the preferred slice runs out or conflicts with spacing.
    internal static List<Ranked> Pick(List<Ranked> ranked, bool mood, bool supermix)
    {
        var target = Math.Min(50, ranked.Count);
        if (target < 10) return [];
        var discovery = (int)Math.Round(target * 0.15, MidpointRounding.AwayFromZero);
        var favorites = (int)Math.Round(target * 0.35);
        var bySlice = ranked.GroupBy(r => r.Slice).ToDictionary(g => g.Key, g => g.ToList());
        foreach (var spacing in new[] { 4, 2, 1 })
        {
            var picked = new List<Ranked>();
            var ids = new HashSet<Guid>();
            var recent = new Queue<string>();
            bool Available(Ranked row) => !ids.Contains(row.Track.Id)
                && !recent.Contains(row.Track.Artist, StringComparer.OrdinalIgnoreCase);

            var counts = new Dictionary<string, int>();
            for (var i = 1; i <= target; i++)
            {
                // Track actual picks so a spacing conflict can be made up later.
                // Schedule favorites within the non-rediscovery slots to avoid collisions.
                var discoveryDue = i * discovery / target;
                string? preferred = null;
                if (mood)
                {
                    preferred = counts.GetValueOrDefault("Discovery") < discoveryDue ? "Discovery" : "Core";
                }
                else if (supermix)
                {
                    var favoritesDue = (i - discoveryDue) * favorites / (target - discovery);
                    preferred = counts.GetValueOrDefault("Rediscovery") < discoveryDue ? "Rediscovery"
                        : counts.GetValueOrDefault("Favorites") < favoritesDue ? "Favorites" : "Recent";
                }

                var next = preferred != null && bySlice.TryGetValue(preferred, out var slice)
                    ? slice.FirstOrDefault(Available) : null;
                next ??= ranked.FirstOrDefault(Available);
                if (next == null) break;
                picked.Add(next);
                counts[next.Slice] = counts.GetValueOrDefault(next.Slice) + 1;
                ids.Add(next.Track.Id);
                recent.Enqueue(next.Track.Artist);
                if (recent.Count > spacing) recent.Dequeue();
            }

            if (picked.Count >= 10) return picked;
        }

        return [];
    }
}
