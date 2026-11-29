using MassTransit;
using Microsoft.EntityFrameworkCore;

namespace TailoredApps.KickGateway.Api.Data;

public class KickGatewayDbContext : DbContext
{
    public KickGatewayDbContext(DbContextOptions<KickGatewayDbContext> options) : base(options) { }

    public DbSet<KickClientApp> ClientApps => Set<KickClientApp>();
    public DbSet<KickBroadcasterAccount> Broadcasters => Set<KickBroadcasterAccount>();
    public DbSet<RealtimeChannel> RealtimeChannels => Set<RealtimeChannel>();
    public DbSet<KickEventSubscription> EventSubscriptions => Set<KickEventSubscription>();
    public DbSet<PkceStateEntry> PkceStates => Set<PkceStateEntry>();
    public DbSet<ReceivedWebhook> ReceivedWebhooks => Set<ReceivedWebhook>();
    public DbSet<ReceivedRealtimeEvent> ReceivedRealtimeEvents => Set<ReceivedRealtimeEvent>();
    public DbSet<AdminUser> AdminUsers => Set<AdminUser>();
    public DbSet<AdminUserRole> AdminUserRoles => Set<AdminUserRole>();

    // Twitch side: the listener's roster, the bot account whose token EventSub uses, and the Twitch inbox.
    public DbSet<TwitchChannel> TwitchChannels => Set<TwitchChannel>();
    public DbSet<TwitchBotAccount> TwitchBotAccounts => Set<TwitchBotAccount>();
    public DbSet<ReceivedTwitchEvent> ReceivedTwitchEvents => Set<ReceivedTwitchEvent>();

    // Inbox days exported to the off-site archive (SFTP) before the retention purge deleted them.
    public DbSet<InboxArchiveDay> InboxArchiveDays => Set<InboxArchiveDay>();

    // Chat-analytics read model (projected from ReceivedWebhooks + ReceivedRealtimeEvents by the Api).
    public DbSet<ChatMessageRecord> ChatMessages => Set<ChatMessageRecord>();
    public DbSet<ChatMention> ChatMentions => Set<ChatMention>();
    public DbSet<ChatterEvent> ChatterEvents => Set<ChatterEvent>();
    public DbSet<AnalyticsCheckpoint> AnalyticsCheckpoints => Set<AnalyticsCheckpoint>();

    // Live speech-to-text slices from Subscribers.Transcriber (LiveTranscriptConsumer). Not derived from the inboxes.
    public DbSet<LiveTranscriptRecord> LiveTranscripts => Set<LiveTranscriptRecord>();
    public DbSet<LiveTranscriptTranslationRecord> LiveTranscriptTranslations => Set<LiveTranscriptTranslationRecord>();

    // Deterministic Guids for the bootstrap SuperAdmin so the EF migration is
    // reproducible. The username on the seeded row is a placeholder
    // ("superadmin"); the real username is set at startup from the
    // SEED_SUPERADMIN_USERNAME env var (see Program.cs). Existing prod rows
    // keep whatever username they already have.
    public static readonly Guid SeedSuperAdminId = new("11111111-1111-1111-1111-111111111111");
    public const string SeedSuperAdminPlaceholderUsername = "superadmin";
    private static readonly Guid SeedSuperAdminRoleId = new("22222222-2222-2222-2222-222222222222");
    private static readonly DateTime SeedTimestamp = new(2026, 5, 21, 0, 0, 0, DateTimeKind.Utc);

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<KickClientApp>(b =>
        {
            b.HasKey(x => x.Id);
            b.HasIndex(x => x.ClientId).IsUnique();
            b.HasIndex(x => x.Name).IsUnique();
            // Filtered unique index — only one client app can be the admin SSO client.
            b.HasIndex(x => x.IsAdminLoginClient)
                .IsUnique()
                .HasFilter("[IsAdminLoginClient] = 1");
        });

        modelBuilder.Entity<KickBroadcasterAccount>(b =>
        {
            b.HasKey(x => x.Id);
            b.HasOne(x => x.KickClientApp)
                .WithMany(x => x.Accounts)
                .HasForeignKey(x => x.KickClientAppId)
                .OnDelete(DeleteBehavior.Cascade);
            b.HasIndex(x => new { x.KickClientAppId, x.KickUserId }).IsUnique();
            // Existing broadcasters opt into the public OBS clips page by default,
            // with the original behaviour: newest-first, two lead-in clips, shuffle.
            b.Property(x => x.ClipsDisplayEnabled).HasDefaultValue(true);
            b.Property(x => x.VideoCaptureEnabled).HasDefaultValue(true);
            b.Property(x => x.ClipsSortMode).HasDefaultValue(ClipsSortMode.Latest);
            b.Property(x => x.ClipsTimeWindow).HasDefaultValue(ClipsTimeWindow.All);
            b.Property(x => x.ClipsLeadInCount).HasDefaultValue(2);
            b.Property(x => x.ClipsShuffle).HasDefaultValue(true);
        });

        modelBuilder.Entity<RealtimeChannel>(b =>
        {
            b.HasKey(x => x.Id);
            b.HasIndex(x => x.Slug).IsUnique();
            b.Property(x => x.IsEnabled).HasDefaultValue(true);
            b.Property(x => x.CaptureChat).HasDefaultValue(true);
            b.Property(x => x.CaptureChannel).HasDefaultValue(true);
            b.Property(x => x.VideoCaptureEnabled).HasDefaultValue(false);
        });

        modelBuilder.Entity<KickEventSubscription>(b =>
        {
            b.HasKey(x => x.Id);
            b.HasOne(x => x.Broadcaster)
                .WithMany(x => x.Subscriptions)
                .HasForeignKey(x => x.KickBroadcasterAccountId)
                .OnDelete(DeleteBehavior.Cascade);
            b.HasIndex(x => new { x.KickBroadcasterAccountId, x.EventType, x.Version }).IsUnique();
        });

        modelBuilder.Entity<PkceStateEntry>(b =>
        {
            b.HasKey(x => x.State);
            b.HasIndex(x => x.ExpiresAt);
        });

        modelBuilder.Entity<ReceivedWebhook>(b =>
        {
            b.HasKey(x => x.MessageId);
            b.HasIndex(x => x.ReceivedAt);
            b.HasIndex(x => x.BroadcasterAccountId);
        });

        modelBuilder.Entity<ReceivedRealtimeEvent>(b =>
        {
            b.HasKey(x => x.DedupeKey);
            b.HasIndex(x => x.ReceivedAt);
            b.HasIndex(x => x.Slug);
        });

        modelBuilder.Entity<TwitchChannel>(b =>
        {
            b.HasKey(x => x.Id);
            b.HasIndex(x => x.Login).IsUnique();
            b.HasIndex(x => x.UserId);
            b.Property(x => x.IsEnabled).HasDefaultValue(true);
            b.Property(x => x.CaptureChat).HasDefaultValue(true);
            b.Property(x => x.CaptureAudio).HasDefaultValue(false);
        });

        modelBuilder.Entity<TwitchBotAccount>(b =>
        {
            b.HasKey(x => x.Id);
            b.HasIndex(x => x.UserId).IsUnique();
        });

        modelBuilder.Entity<ReceivedTwitchEvent>(b =>
        {
            b.HasKey(x => x.DedupeKey);
            b.HasIndex(x => x.ReceivedAt);
            b.HasIndex(x => x.BroadcasterLogin);
        });

        modelBuilder.Entity<InboxArchiveDay>(b =>
        {
            b.HasKey(x => new { x.Inbox, x.Day });
        });

        modelBuilder.Entity<AdminUser>(b =>
        {
            b.HasKey(x => x.Id);
            // Filtered unique on KickUserId — bootstrap rows have "" until first login.
            b.HasIndex(x => x.KickUserId)
                .IsUnique()
                .HasFilter("[KickUserId] <> ''");
            b.HasIndex(x => x.Username);
            b.HasData(new AdminUser
            {
                Id = SeedSuperAdminId,
                KickUserId = "",                                  // resolved on first login
                Username = SeedSuperAdminPlaceholderUsername,     // overridden at startup from env var
                IsEnabled = true,
                CreatedAt = SeedTimestamp,
                UpdatedAt = SeedTimestamp,
            });
        });

        modelBuilder.Entity<AdminUserRole>(b =>
        {
            b.HasKey(x => x.Id);
            b.HasOne(x => x.AdminUser)
                .WithMany(x => x.Roles)
                .HasForeignKey(x => x.AdminUserId)
                .OnDelete(DeleteBehavior.Cascade);
            b.HasOne(x => x.KickClientApp)
                .WithMany()
                .HasForeignKey(x => x.KickClientAppId)
                .OnDelete(DeleteBehavior.Cascade);
            // Per-(user, client, role) uniqueness. KickClientAppId NULL groups
            // SuperAdmin rows; SQL Server treats NULL distinctly in unique
            // indexes by default, so two SuperAdmin grants for the same user
            // would be allowed without the filtered index below.
            b.HasIndex(x => new { x.AdminUserId, x.KickClientAppId, x.Role }).IsUnique();
            b.HasIndex(x => new { x.AdminUserId, x.Role })
                .IsUnique()
                .HasFilter("[KickClientAppId] IS NULL");
            // Bootstrap: SuperAdmin grant for the seeded user.
            b.HasData(new AdminUserRole
            {
                Id = SeedSuperAdminRoleId,
                AdminUserId = SeedSuperAdminId,
                Role = AdminRole.SuperAdmin,
                KickClientAppId = null,
                GrantedAt = SeedTimestamp,
            });
        });

        modelBuilder.Entity<ChatMessageRecord>(b =>
        {
            b.HasKey(x => x.MessageId);
            // Every pre-Twitch row is Kick; the projectors set the column explicitly from now on.
            b.Property(x => x.Platform).HasDefaultValue(ChatPlatforms.Kick);
            // Every analytics query filters on Platform (slugs and user ids are only unique per platform), so it
            // sits right after the equality column of each index - without it each row costs a key lookup into
            // the clustered index and the aggregates fall back to scanning the table. Changes to these indexes
            // ship as idempotent SQL (see migration AddPlatformToAnalyticsIndexes), built by hand on prod first.
            // The table and every index are PAGE-compressed (46 -> 14 GB on prod, 2026-11-28): the read model keeps
            // the whole history and grows forever. EF can declare that for the nonclustered indexes only; the
            // clustered PK (the table's data) is compressed by migration CompressChatMessagesAddInboxArchive, so a future
            // migration that rebuilds PK_ChatMessages must keep DATA_COMPRESSION = PAGE by hand.
            // Channel windows (overview, graph, transcript); counts of replies / distinct chatters covered.
            b.HasIndex(x => new { x.ChannelSlug, x.Platform, x.CreatedAt })
                .IncludeProperties(x => new { x.SenderUserId, x.ReplyToMessageId, x.ReplyToUserId })
                .UseDataCompression(DataCompressionType.Page);
            // Per-chatter aggregates inside a channel (first seen, new vs returning).
            b.HasIndex(x => new { x.ChannelSlug, x.Platform, x.SenderUserId, x.CreatedAt })
                .UseDataCompression(DataCompressionType.Page);
            // Per-chatter profile across channels (+ "latest username of id" covered).
            b.HasIndex(x => new { x.SenderUserId, x.Platform, x.CreatedAt }).IncludeProperties(x => new { x.SenderUsername, x.ChannelSlug })
                .UseDataCompression(DataCompressionType.Page);
            // Replies received.
            b.HasIndex(x => new { x.ReplyToUserId, x.Platform, x.CreatedAt })
                .UseDataCompression(DataCompressionType.Page);
            b.HasIndex(x => x.ReplyToMessageId)
                .UseDataCompression(DataCompressionType.Page);
            // Username → user id resolution (projector + analytics) and search (covered, latest-first per name).
            b.HasIndex(x => new { x.SenderUsername, x.Platform, x.CreatedAt }).IncludeProperties(x => x.SenderUserId)
                .UseDataCompression(DataCompressionType.Page);
            // Cross-channel windows: channel list, oldest/newest message in /status.
            b.HasIndex(x => x.CreatedAt).IncludeProperties(x => new { x.Platform, x.ChannelSlug, x.SenderUserId })
                .UseDataCompression(DataCompressionType.Page);
            b.HasMany(x => x.Mentions)
                .WithOne(x => x.Message)
                .HasForeignKey(x => x.MessageId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<ChatMention>(b =>
        {
            b.HasKey(x => new { x.MessageId, x.MentionedUsername });
            b.HasIndex(x => x.MentionedUsername);
        });

        modelBuilder.Entity<ChatterEvent>(b =>
        {
            b.HasKey(x => x.Id);
            b.Property(x => x.Platform).HasDefaultValue(ChatPlatforms.Kick);
            // Platform placement: see ChatMessageRecord.
            b.HasIndex(x => new { x.UserId, x.Platform, x.OccurredAt });
            b.HasIndex(x => new { x.CounterpartUserId, x.Platform, x.OccurredAt });
            // Channel windows; the per-kind totals of the overview covered.
            b.HasIndex(x => new { x.ChannelSlug, x.Platform, x.OccurredAt }).IncludeProperties(x => new { x.Kind, x.Amount, x.RefId });
            // "Was this message deleted?" lookups (Kind = MessageDeleted AND RefId IN ...).
            b.HasIndex(x => new { x.RefId, x.Kind }).IncludeProperties(x => x.Platform);
        });

        modelBuilder.Entity<AnalyticsCheckpoint>(b => b.HasKey(x => x.Name));

        modelBuilder.Entity<LiveTranscriptRecord>(b =>
        {
            b.HasKey(x => x.Id);
            b.Property(x => x.Platform).HasDefaultValue(ChatPlatforms.Kick);
            // Redelivery / replica race guard (the consumer checks it first, the index enforces it).
            b.HasIndex(x => x.DedupeKey).IsUnique();
            // Channel timelines and joins with chat by time window (Platform placement: see ChatMessageRecord);
            // the per-language coverage of /status and the overview covered.
            b.HasIndex(x => new { x.ChannelSlug, x.Platform, x.StartedAt }).IncludeProperties(x => new { x.AudioSeconds, x.Language, x.Confidence });
            b.HasIndex(x => new { x.ChannelSlug, x.Platform, x.EndedAt });
        });

        modelBuilder.Entity<LiveTranscriptTranslationRecord>(b =>
        {
            b.HasKey(x => x.Id);
            b.Property(x => x.Platform).HasDefaultValue(ChatPlatforms.Kick);
            // One translation per slice and target language (the consumer checks first, the index enforces it).
            b.HasIndex(x => new { x.TranscriptDedupeKey, x.TargetLanguage }).IsUnique();
            b.HasIndex(x => new { x.ChannelSlug, x.StartedAt });
        });

        // MassTransit transactional outbox + inbox tables — registered here so EF migrations create them.
        modelBuilder.AddInboxStateEntity();
        modelBuilder.AddOutboxMessageEntity();
        modelBuilder.AddOutboxStateEntity();

        base.OnModelCreating(modelBuilder);
    }
}
