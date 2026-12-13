using TailoredApps.KickGateway.Api.Analytics;
using TailoredApps.KickGateway.Api.Data;
using Xunit;

namespace TailoredApps.KickGateway.Tests;

/// <summary><see cref="HotspotQueries"/> against a real SQL Server (testcontainer, real migrations). Skipped without Docker.</summary>
public class HotspotsIntegrationTests(ChatAnalyticsDatabase fixture) : IClassFixture<ChatAnalyticsDatabase>
{
    private static readonly DateTime T0 = new(2026, 10, 13, 20, 0, 0, DateTimeKind.Utc);

    [SkippableFact]
    public async Task Hotspots_find_the_burst_and_what_happened_around_it()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        var cs = await fixture.CreateDatabaseAsync("hotspots");
        await using var db = ChatAnalyticsDatabase.Open(cs);
        await SeedAsync(db);

        var r = await HotspotQueries.ListAsync(db, "kick", "alpha", T0, T0.AddMinutes(10), 60, 2.0, 10, default);
        Assert.Equal(10, r.ActiveBuckets);
        Assert.Equal(3.8, r.MeanMessages);
        Assert.Equal(5.4, r.StdDevMessages);
        Assert.Equal(14.6, r.Threshold);
        Assert.Equal(1, r.HotBuckets);

        var h = Assert.Single(r.Hotspots);
        Assert.Equal(T0.AddMinutes(5), h.At);
        Assert.Equal(T0.AddMinutes(6), h.Until);
        Assert.Equal(20, h.Messages);
        Assert.Equal(4, h.Chatters);
        Assert.Equal(5.26, h.Ratio);
        Assert.Equal("KEKW · haha", h.Why);
        Assert.Equal(0.6, h.EmoteShare);
        Assert.Equal("emote_wave", h.Cause);
        // the gift 10 s before the bucket counts, the follow 100 s before it does not, beta never leaks in
        Assert.Equal(new[] { new HotspotEvent("subscription_gift", 2, 2) }, h.Events);
        // speech that ended 20 s before the bucket is in, the one 100 s before is not
        Assert.Equal("the joke", Assert.Single(h.Speech).Text);

        // a stricter k finds nothing; limit caps the list but not the count
        Assert.Empty((await HotspotQueries.ListAsync(db, "kick", "alpha", T0, T0.AddMinutes(10), 60, 4.0, 10, default)).Hotspots);
        var empty = await HotspotQueries.ListAsync(db, "kick", "gamma", T0, T0.AddMinutes(10), 60, 2.0, 10, default);
        Assert.Equal(0, empty.ActiveBuckets);
        Assert.Empty(empty.Hotspots);
    }

    private static async Task SeedAsync(KickGatewayDbContext db)
    {
        var n = 0;
        for (var minute = 0; minute < 10; minute++)
        {
            if (minute == 5)
                for (var i = 0; i < 20; i++)
                    db.ChatMessages.Add(Chat("alpha", $"h{n++}", 300 + i * 2, (i % 4).ToString(), i < 12 ? "[emote:1:KEKW] haha" : "haha xd"));
            else
                for (var i = 0; i < 2; i++)
                    db.ChatMessages.Add(Chat("alpha", $"q{n++}", minute * 60 + i * 20, "9", "quiet"));
        }
        for (var i = 0; i < 30; i++)
            db.ChatMessages.Add(Chat("beta", $"b{i}", 300 + i, "8", "beta burst"));

        db.ChatterEvents.AddRange(
            Event("alpha", "g1", ChatterEventKind.SubscriptionGift, 290),
            Event("alpha", "g2", ChatterEventKind.SubscriptionGift, 290),
            Event("alpha", "f1", ChatterEventKind.Follow, 200),
            Event("beta", "bg", ChatterEventKind.SubscriptionGift, 300));

        db.LiveTranscripts.AddRange(
            Speech("alpha", 180, 20, "too early"),
            Speech("alpha", 265, 15, "the joke"),
            Speech("beta", 290, 10, "beta speech"));

        await db.SaveChangesAsync();
    }

    private static ChatMessageRecord Chat(string slug, string id, int t, string userId, string content) => new()
    {
        MessageId = id,
        Source = ChatSource.Realtime,
        SourceId = "rt-" + id,
        BroadcasterUserId = "1000",
        ChannelSlug = slug,
        SenderUserId = userId,
        SenderUsername = "u" + userId,
        Content = content,
        CreatedAt = T0.AddSeconds(t),
    };

    private static ChatterEvent Event(string slug, string id, ChatterEventKind kind, int t) => new()
    {
        Id = id,
        Source = ChatSource.Realtime,
        SourceId = "rt-" + id,
        Kind = kind,
        ChannelSlug = slug,
        UserId = "7",
        Username = "gifter",
        Amount = 1,
        OccurredAt = T0.AddSeconds(t),
    };

    private static LiveTranscriptRecord Speech(string slug, int start, int seconds, string text)
    {
        var startedAt = T0.AddSeconds(start);
        var audioStart = 1000 + start;
        return new LiveTranscriptRecord
        {
            DedupeKey = LiveTranscriptRecord.BuildDedupeKey(slug, startedAt, audioStart),
            ChannelSlug = slug,
            KickChannelId = "1",
            StartedAt = startedAt,
            EndedAt = startedAt.AddSeconds(seconds),
            AudioStartSeconds = audioStart,
            AudioSeconds = seconds,
            Text = text,
            Language = "pl",
            Confidence = 0.9f,
            SegmentsJson = "[]",
            SegmentCount = 0,
            Model = "test",
            TranscribedAt = startedAt.AddSeconds(seconds + 2),
        };
    }
}
