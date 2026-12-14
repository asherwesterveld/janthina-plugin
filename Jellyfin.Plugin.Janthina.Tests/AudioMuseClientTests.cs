using Jellyfin.Plugin.Janthina.Services;
using Xunit;

namespace Jellyfin.Plugin.Janthina.Tests;

public sealed class AudioMuseClientTests
{
    [Fact]
    public void ParseSimilarTrackIds_HandlesRootArrayAndDeduplicates()
    {
        var id1 = Guid.NewGuid();
        var id2 = Guid.NewGuid();
        var json = $$"""
            [
              { "item_id": "{{id1:N}}", "title": "Song 1", "distance": 0.12 },
              { "song_id": "{{id2:D}}", "title": "Song 2", "distance": 0.25 },
              { "item_id": "{{id1:D}}", "title": "Song 1 dup", "distance": 0.30 }
            ]
            """;

        var parsed = AudioMuseClient.ParseSimilarTrackIds(json);
        Assert.Equal([id1, id2], parsed);
    }

    [Fact]
    public void ParseSimilarTrackIds_HandlesWrapperObjectAndBadJson()
    {
        var id1 = Guid.NewGuid();
        var wrapped = $$"""
            {
              "similar_tracks": [
                { "id": "{{id1:N}}" },
                { "item_id": "not-a-guid" }
              ]
            }
            """;

        Assert.Equal([id1], AudioMuseClient.ParseSimilarTrackIds(wrapped));
        Assert.Empty(AudioMuseClient.ParseSimilarTrackIds(""));
        Assert.Empty(AudioMuseClient.ParseSimilarTrackIds("{invalid"));
    }
}
