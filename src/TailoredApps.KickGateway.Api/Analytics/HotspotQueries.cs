using Microsoft.EntityFrameworkCore;
using TailoredApps.KickGateway.Api.Data;
using TailoredApps.KickGateway.Api.Transcripts;

namespace TailoredApps.KickGateway.Api.Analytics;

/// <summary>Events of one kind around a hotspot (<see cref="Amount"/> = gifted subs, kicks, sub months - see <see cref="ChatterEvent.Amount"/>).</summary>
public sealed record HotspotEvent(string Kind, int Count, int Amount);

/// <summary>One minute (bucket) where chat ran far above its usual rate, with what was happening around it.</summary>
public sealed record Hotspot(
    DateTime At,
    DateTime Until,
    int Messages,
    int Chatters,
    /// <summary><see cref="Messages"/> / the window's mean messages per active bucket.</summary>
    double Ratio,
    /// <summary>Likely cause, rule-based (see <see cref="Hotspots.Classify"/>): gifts, moderation, emote_wave, speech or chat.</summary>
    string Cause,
    /// <summary>"Why was it hot": the top emote + top words of the bucket, joined with " · "; null when nothing repeats.</summary>
    string? Why,
    double EmoteShare,
    IReadOnlyList<TermCount> TopEmotes,
    IReadOnlyList<TermCount> TopTerms,
    /// <summary>Events in <c>[at - 30 s, until)</c> - a gift or a ban just before the burst is usually what chat reacts to.</summary>
    IReadOnlyList<HotspotEvent> Events,
    /// <summary>Speech that ended in <c>[at - 45 s, until - 5 s)</c> - what viewers heard right before they typed.</summary>
    IReadOnlyList<TranscriptDto> Speech);

public sealed record HotspotList(
    string Channel,
    AnalyticsWindow Window,
    int BucketSeconds,
    double K,
    /// <summary>Buckets with at least one message - the mean and deviation are over these only (offline gaps don't count).</summary>
    int ActiveBuckets,
    double MeanMessages,
    double StdDevMessages,
    double Threshold,
    /// <summary>All hot buckets in the window; <see cref="Hotspots"/> holds the top <c>limit</c> of them, chronologically.</summary>
    int HotBuckets,
    IReadOnlyList<Hotspot> Hotspots,
    string Note);

/// <summary>
/// Pure part of the hotspot detection (same rule as kickstatistics' session page): a bucket is hot when its message count
/// is at least <c>mean + k * stddev</c> of the window's active buckets.
/// </summary>
public static class Hotspots
{
    public const double DefaultK = 2.0;

    public static (double Mean, double StdDev, double Threshold, IReadOnlyList<int> Hot) Detect(IReadOnlyList<int> counts, double k)
    {
        if (counts.Count == 0) return (0, 0, 0, []);
        var mean = counts.Average();
        var stdDev = Math.Sqrt(counts.Sum(c => (c - mean) * (c - mean)) / counts.Count);
        var threshold = mean + k * stdDev;
        var hot = new List<int>();
        if (stdDev > 0)
            for (var i = 0; i < counts.Count; i++)
                if (counts[i] > mean && counts[i] >= threshold) hot.Add(i);
        return (mean, stdDev, threshold, hot);
    }

    /// <summary>kickstatistics' label: the top emote (if used twice) then the top words (each used twice), at most three tokens.</summary>
    public static string? Why(ChatStyle style)
    {
        var tokens = new List<string>(3);
        if (style.TopEmotes.Count > 0 && style.TopEmotes[0].Count >= 2) tokens.Add(style.TopEmotes[0].Term);
        tokens.AddRange(style.TopTerms.Where(t => t.Count >= 2).Take(3 - tokens.Count).Select(t => t.Term));
        return tokens.Count == 0 ? null : string.Join(" · ", tokens);
    }

    /// <summary>
    /// Heuristic cause, first match wins: <c>gifts</c> (>= 5 gifted subs, or >= 3 subs / kicks gifts), <c>moderation</c>
    /// (>= 3 bans / timeouts / deletions), <c>emote_wave</c> (half the messages carry an emote), <c>speech</c> (something was
    /// said right before), else <c>chat</c>. A label, not a verdict - the events, speech and terms are returned with it.
    /// </summary>
    public static string Classify(IReadOnlyList<HotspotEvent> events, double emoteShare, bool hasSpeech)
    {
        int Count(params string[] kinds) => events.Where(e => kinds.Contains(e.Kind)).Sum(e => e.Count);
        var giftedSubs = events.Where(e => e.Kind == "subscription_gift").Sum(e => e.Amount);
        if (giftedSubs >= 5 || Count("subscription_new", "subscription_renewal", "subscription_gift", "kicks_gift") >= 3) return "gifts";
        if (Count("ban", "timeout", "message_deleted") >= 3) return "moderation";
        if (emoteShare >= 0.5) return "emote_wave";
        return hasSpeech ? "speech" : "chat";
    }
}

/// <summary>
/// SQL side of <c>/channels/{slug}/hotspots</c>. One grouped range read of <c>(ChannelSlug, Platform, CreatedAt)</c> - covered,
/// the index includes <c>SenderUserId</c> - for the per-bucket counts, then per returned hotspot three bounded seeks: up to
/// <see cref="SampleMessages"/> message texts of the bucket, its events (<c>(ChannelSlug, Platform, OccurredAt)</c>, covered)
/// and the speech before it (<c>(ChannelSlug, Platform, EndedAt)</c>). The window is capped at <see cref="MaxSpan"/> because
/// the grouped read touches every message in it.
/// </summary>
public static class HotspotQueries
{
    public static readonly TimeSpan DefaultLookBack = TimeSpan.FromHours(24);
    public static readonly TimeSpan MaxSpan = TimeSpan.FromDays(7);
    public const int DefaultBucketSeconds = 60;
    public const int MinBucketSeconds = 30;
    public const int MaxBucketSeconds = 600;
    public const int DefaultLimit = 10;
    public const int MaxLimit = 25;
    public const int SampleMessages = 500;
    private static readonly TimeSpan EventLead = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan SpeechLagMin = TimeSpan.FromSeconds(SpeechReactionQueries.DefaultLagMin);
    private static readonly TimeSpan SpeechLagMax = TimeSpan.FromSeconds(SpeechReactionQueries.DefaultLagMax);

    public const string NoteText =
        "A hotspot is a bucket whose message count is at least mean + k * stddev of the window's active buckets (buckets with " +
        "chat; offline time is ignored). 'why' = top emote + words of the bucket, 'cause' a rule-based guess; check 'events' " +
        "(30 s before the bucket to its end) and 'speech' (slices that ended 45-5 s before chat, the viewer delay) before " +
        "concluding. Drill in with stream_timeline at=<at>.";

    public static async Task<HotspotList> ListAsync(
        KickGatewayDbContext db, string platform, string channel, DateTime from, DateTime to, int bucketSeconds, double k, int limit, CancellationToken ct)
    {
        var buckets = await db.ChatMessages.AsNoTracking()
            .Where(m => m.Platform == platform && m.ChannelSlug == channel && m.CreatedAt >= from && m.CreatedAt < to)
            .GroupBy(m => EF.Functions.DateDiffSecond(from, m.CreatedAt) / bucketSeconds)
            .Select(g => new { Index = g.Key, Messages = g.Count(), Chatters = g.Select(x => x.SenderUserId).Distinct().Count() })
            .OrderBy(b => b.Index)
            .ToListAsync(ct);

        var (mean, stdDev, threshold, hot) = Hotspots.Detect(buckets.Select(b => b.Messages).ToList(), k);
        var picked = hot.Select(i => buckets[i])
            .OrderByDescending(b => b.Messages).ThenBy(b => b.Index)
            .Take(limit)
            .OrderBy(b => b.Index)
            .ToList();

        var result = new List<Hotspot>(picked.Count);
        foreach (var b in picked)
        {
            var at = from.AddSeconds((long)b.Index * bucketSeconds);
            var until = at.AddSeconds(bucketSeconds);

            var contents = await db.ChatMessages.AsNoTracking()
                .Where(m => m.Platform == platform && m.ChannelSlug == channel && m.CreatedAt >= at && m.CreatedAt < until)
                .OrderBy(m => m.CreatedAt)
                .Take(SampleMessages)
                .Select(m => m.Content)
                .ToListAsync(ct);
            var style = ChatTextStats.Compute(contents, topTerms: 5, topEmotes: 3);

            var eventsFrom = at - EventLead;
            var eventRows = await db.ChatterEvents.AsNoTracking()
                .Where(e => e.Platform == platform && e.ChannelSlug == channel && e.OccurredAt >= eventsFrom && e.OccurredAt < until)
                .GroupBy(e => e.Kind)
                .Select(g => new { Kind = g.Key, Count = g.Count(), Amount = g.Sum(e => e.Amount) })
                .ToListAsync(ct);
            var events = eventRows
                .Select(e => new HotspotEvent(TimelineQueries.EventKindName(e.Kind), e.Count, e.Amount))
                .OrderByDescending(e => e.Count).ThenBy(e => e.Kind, StringComparer.Ordinal)
                .ToList();

            var speechFrom = at - SpeechLagMax;
            var speechTo = until - SpeechLagMin;
            var slices = await db.LiveTranscripts.AsNoTracking()
                .Where(x => x.Platform == platform && x.ChannelSlug == channel && x.EndedAt >= speechFrom && x.EndedAt < speechTo)
                .OrderBy(x => x.EndedAt).ThenBy(x => x.Id)
                .Take(6)
                .ToListAsync(ct);
            var translations = await TranscriptQueries.TranslationsForAsync(db, slices, ct);
            var speech = slices.Select(s => TranscriptQueries.ToDto(s, translations, includeSegments: false)).ToList();

            result.Add(new Hotspot(
                at, until, b.Messages, b.Chatters,
                mean > 0 ? Math.Round(b.Messages / mean, 2) : 0,
                Hotspots.Classify(events, style.EmoteShare, speech.Count > 0),
                Hotspots.Why(style),
                style.EmoteShare, style.TopEmotes, style.TopTerms, events, speech));
        }

        return new HotspotList(channel, new AnalyticsWindow(from, to), bucketSeconds, k, buckets.Count,
            Math.Round(mean, 2), Math.Round(stdDev, 2), Math.Round(threshold, 2), hot.Count, result, NoteText);
    }
}
