using TailoredApps.KickGateway.Api.Analytics;
using Xunit;

namespace TailoredApps.KickGateway.Tests;

/// <summary>Pure hotspot rules: detection (mean + k * stddev), the "why" label and the cause heuristic.</summary>
public class HotspotsTests
{
    [Fact]
    public void Detect_flags_buckets_at_or_above_mean_plus_k_stddev()
    {
        // nine quiet minutes + one burst: mean 3.8, stddev 5.4, threshold 14.6
        var counts = Enumerable.Repeat(2, 5).Append(20).Concat(Enumerable.Repeat(2, 4)).ToList();
        var (mean, stdDev, threshold, hot) = Hotspots.Detect(counts, 2.0);
        Assert.Equal(3.8, mean, 6);
        Assert.Equal(5.4, stdDev, 6);
        Assert.Equal(14.6, threshold, 6);
        Assert.Equal(new[] { 5 }, hot);

        Assert.Empty(Hotspots.Detect(counts, 4.0).Hot);                       // 20 < 3.8 + 4 * 5.4
        Assert.Empty(Hotspots.Detect(Enumerable.Repeat(7, 30).ToList(), 2.0).Hot); // flat chat has no hotspot
        Assert.Empty(Hotspots.Detect([], 2.0).Hot);
    }

    [Fact]
    public void Why_takes_the_top_emote_then_repeated_words()
    {
        var style = ChatTextStats.Compute(["[emote:1:KEKW] haha", "[emote:1:KEKW] haha goal", "goal", "once"]);
        Assert.Equal("KEKW · goal · haha", Hotspots.Why(style)); // ties break alphabetically
        Assert.Null(Hotspots.Why(ChatTextStats.Compute(["one", "two", "three"])));
    }

    [Fact]
    public void Classify_prefers_gifts_then_moderation_then_emotes_then_speech()
    {
        HotspotEvent E(string kind, int count, int amount = 0) => new(kind, count, amount);

        Assert.Equal("gifts", Hotspots.Classify([E("subscription_gift", 5, 5)], 0.9, true));
        Assert.Equal("gifts", Hotspots.Classify([E("subscription_new", 2), E("kicks_gift", 1, 100)], 0, false));
        Assert.Equal("moderation", Hotspots.Classify([E("subscription_gift", 2, 2), E("timeout", 2), E("message_deleted", 1)], 0.9, true));
        Assert.Equal("emote_wave", Hotspots.Classify([E("follow", 9)], 0.5, true));
        Assert.Equal("speech", Hotspots.Classify([], 0.49, true));
        Assert.Equal("chat", Hotspots.Classify([], 0.1, false));
    }
}
