using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Renci.SshNet;
using TailoredApps.KickGateway.Api.Analytics;
using TailoredApps.KickGateway.Api.Data;
using TailoredApps.KickGateway.Api.Retention;
using Xunit;

namespace TailoredApps.KickGateway.Tests;

/// <summary><see cref="InboxArchiver"/> + <see cref="InboxRetention.PurgeAsync"/> against a real SQL Server (testcontainer, real migrations). Skipped without Docker.</summary>
public class InboxArchiveIntegrationTests(ChatAnalyticsDatabase fixture) : IClassFixture<ChatAnalyticsDatabase>
{
    // Cutoff = Now - 7 d = 2026-11-20 12:00, so whole days up to 2026-11-19 are archived and the purge stops at 2026-11-20 00:00.
    private static readonly DateTime Now = new(2026, 11, 27, 12, 0, 0, DateTimeKind.Utc);
    private static readonly InboxRetentionOptions Retention = new() { Days = 7, BatchSize = 100, PauseMilliseconds = 0 };
    private static readonly ChatAnalyticsOptions.ProjectionOptions NoProjector = new() { Enabled = false };

    [SkippableFact]
    public async Task Archives_whole_days_then_purges_only_what_was_archived()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        var cs = await fixture.CreateDatabaseAsync("archive_days");
        await SeedRealtimeAsync(cs);
        var sink = new MemorySink();

        var deleted = await InboxRetention.PurgeAsync(() => ChatAnalyticsDatabase.Open(cs), Retention, NoProjector, Now, default,
            new InboxArchiver(() => ChatAnalyticsDatabase.Open(cs), sink, NullLogger.Instance));

        // 11-17 (3 rows) and 11-19 (1 row); 11-18 has no rows, so no file; 11-20 is not over yet at the cutoff.
        Assert.Equal(
            new[] { "ReceivedRealtimeEvents/2026/ReceivedRealtimeEvents-2026-11-17.ndjson.gz", "ReceivedRealtimeEvents/2026/ReceivedRealtimeEvents-2026-11-19.ndjson.gz" },
            sink.Files.Keys.Order().ToArray());
        Assert.Equal(4, deleted["realtime"]);
        // The 11-20 06:00 row is older than the cutoff but its day is not archived yet: it stays.
        await using (var check = ChatAnalyticsDatabase.Open(cs))
            Assert.Equal(new[] { "rt-1120", "rt-new" }, await check.ReceivedRealtimeEvents.OrderBy(x => x.ReceivedAt).Select(x => x.DedupeKey).ToListAsync());

        var lines = Lines(sink.Files["ReceivedRealtimeEvents/2026/ReceivedRealtimeEvents-2026-11-17.ndjson.gz"]);
        Assert.Equal(new[] { "rt-1117-0", "rt-1117-1", "rt-1117-2" }, lines.Select(l => l.GetProperty("DedupeKey").GetString()).ToArray());
        Assert.Equal("{\"n\":0,\"text\":\"zażółć\"}", lines[0].GetProperty("RawData").GetString());   // payload kept verbatim
        Assert.Equal("alpha", lines[0].GetProperty("Slug").GetString());

        await using (var check = ChatAnalyticsDatabase.Open(cs))
        {
            var ledger = await check.InboxArchiveDays.OrderBy(x => x.Day).ToListAsync();
            Assert.Equal(new[] { new DateOnly(2026, 11, 17), new DateOnly(2026, 11, 19) }, ledger.Select(x => x.Day).ToArray());
            Assert.All(ledger, x => Assert.Equal(InboxArchiver.Realtime, x.Inbox));
            Assert.Equal(new long[] { 3, 1 }, ledger.Select(x => x.Rows).ToArray());
            var file = sink.Files["ReceivedRealtimeEvents/2026/ReceivedRealtimeEvents-2026-11-17.ndjson.gz"];
            Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(file)), ledger[0].Sha256);
            Assert.Equal(file.Length, ledger[0].Bytes);
            Assert.Equal("mem://ReceivedRealtimeEvents/2026/ReceivedRealtimeEvents-2026-11-17.ndjson.gz", ledger[0].RemotePath);
        }

        // The next run has nothing new: no upload, nothing deleted.
        var again = await InboxRetention.PurgeAsync(() => ChatAnalyticsDatabase.Open(cs), Retention, NoProjector, Now, default,
            new InboxArchiver(() => ChatAnalyticsDatabase.Open(cs), sink, NullLogger.Instance));
        Assert.Equal(0, again["realtime"]);
        Assert.Equal(2, sink.Uploads);

        // A day later 11-20 is complete before the cutoff: archived and purged.
        var dayLater = await InboxRetention.PurgeAsync(() => ChatAnalyticsDatabase.Open(cs), Retention, NoProjector, Now.AddDays(1), default,
            new InboxArchiver(() => ChatAnalyticsDatabase.Open(cs), sink, NullLogger.Instance));
        Assert.Equal(1, dayLater["realtime"]);
        Assert.Contains("ReceivedRealtimeEvents/2026/ReceivedRealtimeEvents-2026-11-20.ndjson.gz", sink.Files.Keys);
    }

    [SkippableFact]
    public async Task A_failed_upload_keeps_that_day_and_everything_after_it()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        var cs = await fixture.CreateDatabaseAsync("archive_failure");
        await SeedRealtimeAsync(cs);
        var sink = new MemorySink { FailOn = "2026-11-19" };

        var deleted = await InboxRetention.PurgeAsync(() => ChatAnalyticsDatabase.Open(cs), Retention, NoProjector, Now, default,
            new InboxArchiver(() => ChatAnalyticsDatabase.Open(cs), sink, NullLogger.Instance));

        Assert.Equal(3, deleted["realtime"]);   // only 11-17
        await using var check = ChatAnalyticsDatabase.Open(cs);
        Assert.Equal(new[] { "rt-1119", "rt-1120", "rt-new" }, await check.ReceivedRealtimeEvents.OrderBy(x => x.ReceivedAt).Select(x => x.DedupeKey).ToListAsync());
        Assert.Equal(new[] { new DateOnly(2026, 11, 17) }, await check.InboxArchiveDays.Select(x => x.Day).ToListAsync());
    }

    [SkippableFact]
    public async Task Every_inbox_is_archived_under_its_own_name()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        var cs = await fixture.CreateDatabaseAsync("archive_inboxes");
        await using (var db = ChatAnalyticsDatabase.Open(cs))
        {
            var old = new DateTime(2026, 11, 10, 8, 0, 0, DateTimeKind.Utc);
            db.ReceivedWebhooks.Add(new ReceivedWebhook { MessageId = "wh-1", EventType = "chat.message.sent", ReceivedAt = old, RawBody = "{\"wh\":1}", Headers = "{}" });
            db.ReceivedTwitchEvents.Add(new ReceivedTwitchEvent { DedupeKey = "tw-1", EventType = "channel.chat.message", BroadcasterLogin = "alpha", ReceivedAt = old, RawData = "{\"tw\":1}" });
            await db.SaveChangesAsync();
        }
        var sink = new MemorySink();

        var deleted = await InboxRetention.PurgeAsync(() => ChatAnalyticsDatabase.Open(cs), Retention, NoProjector, Now, default,
            new InboxArchiver(() => ChatAnalyticsDatabase.Open(cs), sink, NullLogger.Instance));

        Assert.Equal((1L, 0L, 1L), (deleted["webhooks"], deleted["realtime"], deleted["twitch"]));
        Assert.Equal("{\"wh\":1}", Lines(sink.Files["ReceivedWebhooks/2026/ReceivedWebhooks-2026-11-10.ndjson.gz"])[0].GetProperty("RawBody").GetString());
        Assert.Equal("{\"tw\":1}", Lines(sink.Files["ReceivedTwitchEvents/2026/ReceivedTwitchEvents-2026-11-10.ndjson.gz"])[0].GetProperty("RawData").GetString());
    }

    [SkippableFact]
    public async Task Migrations_leave_ChatMessages_page_compressed_everywhere()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        var cs = await fixture.CreateDatabaseAsync("archive_compression");
        await using var db = ChatAnalyticsDatabase.Open(cs);

        var compression = await db.Database.SqlQuery<string>($"""
            SELECT p.data_compression_desc AS [Value]
            FROM sys.indexes AS i
            JOIN sys.partitions AS p ON p.object_id = i.object_id AND p.index_id = i.index_id
            WHERE i.object_id = OBJECT_ID(N'dbo.ChatMessages') AND i.index_id > 0
            """).ToListAsync();

        Assert.Equal(8, compression.Count);   // the clustered PK + 7 indexes
        Assert.All(compression, c => Assert.Equal("PAGE", c));
    }

    /// <summary>Realtime: three rows on 11-17, one at 11-19 23:59:59, one on 11-20 06:00 (before the cutoff, same day), one fresh.</summary>
    private static async Task SeedRealtimeAsync(string cs)
    {
        await using var db = ChatAnalyticsDatabase.Open(cs);
        void Add(string key, DateTime at, string raw) =>
            db.ReceivedRealtimeEvents.Add(new ReceivedRealtimeEvent { DedupeKey = key, EventName = "App\\Events\\ChatMessageEvent", PusherChannel = "chatrooms.1.v2", Slug = "alpha", ReceivedAt = at, RawData = raw });
        for (var i = 0; i < 3; i++) Add($"rt-1117-{i}", new DateTime(2026, 11, 17, 10, 0, i, DateTimeKind.Utc), $"{{\"n\":{i},\"text\":\"zażółć\"}}");
        Add("rt-1119", new DateTime(2026, 11, 19, 23, 59, 59, DateTimeKind.Utc), "{}");
        Add("rt-1120", new DateTime(2026, 11, 20, 6, 0, 0, DateTimeKind.Utc), "{}");
        Add("rt-new", Now.AddHours(-1), "{}");
        await db.SaveChangesAsync();
    }

    private static JsonElement[] Lines(byte[] gz)
    {
        using var reader = new StreamReader(new GZipStream(new MemoryStream(gz), CompressionMode.Decompress));
        return reader.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => JsonDocument.Parse(l).RootElement.Clone()).ToArray();
    }

    private sealed class MemorySink : IInboxArchiveSink
    {
        public Dictionary<string, byte[]> Files { get; } = new();
        public int Uploads { get; private set; }
        public string? FailOn { get; init; }

        public async Task<string> UploadAsync(string relativePath, Stream content, CancellationToken ct)
        {
            if (FailOn is not null && relativePath.Contains(FailOn)) throw new IOException("NAS unreachable");
            using var copy = new MemoryStream();
            await content.CopyToAsync(copy, ct);
            Files[relativePath] = copy.ToArray();
            Uploads++;
            return "mem://" + relativePath;
        }
    }
}

public class SftpHostKeyTests
{
    [Theory]
    [InlineData("SHA256:abcDEF123+/xyz", "abcDEF123+/xyz", true)]
    [InlineData("abcDEF123+/xyz=", "abcDEF123+/xyz", true)]
    [InlineData(" sha256:abcDEF123+/xyz ", "abcDEF123+/xyz", true)]
    [InlineData("SHA256:abcdef123+/xyz", "abcDEF123+/xyz", false)]   // base64 is case-sensitive
    [InlineData("", "", false)]
    [InlineData("SHA256:", "", false)]
    public void Host_key_comparison(string configured, string actual, bool expected) =>
        Assert.Equal(expected, SftpArchiveSink.HostKeyMatches(configured, actual));
}

/// <summary><see cref="SftpArchiveSink"/> against a real OpenSSH SFTP server (atmoz/sftp container). Skipped without Docker.</summary>
public sealed class SftpServer : IAsyncLifetime
{
    public const string User = "archive", Password = "archive-test-pw";
    private IContainer? _container;

    public string? SkipReason { get; private set; }
    public string Host => _container!.Hostname;
    public int Port => _container!.GetMappedPublicPort(22);

    public async Task InitializeAsync()
    {
        try
        {
            _container = new ContainerBuilder("atmoz/sftp:alpine")
                .WithCommand($"{User}:{Password}:1001::upload")
                .WithPortBinding(22, true)
                .WithWaitStrategy(Wait.ForUnixContainer().UntilMessageIsLogged("Server listening on"))
                .Build();
            await _container.StartAsync();
        }
        catch (Exception ex)
        {
            SkipReason = $"SFTP container unavailable ({ex.GetType().Name}: {ex.Message})";
        }
    }

    /// <summary>The server's SHA-256 host key fingerprint, read the way an operator would with ssh-keyscan.</summary>
    public string HostKey()
    {
        string? key = null;
        using var probe = new SshClient(Host, Port, User, Password);
        probe.HostKeyReceived += (_, e) => { key = e.FingerPrintSHA256; e.CanTrust = true; };
        probe.Connect();
        probe.Disconnect();
        return "SHA256:" + key;
    }

    public SftpClient Client()
    {
        var c = new SftpClient(Host, Port, User, Password);
        c.HostKeyReceived += (_, e) => e.CanTrust = true;
        c.Connect();
        return c;
    }

    public async Task DisposeAsync()
    {
        if (_container is not null) await _container.DisposeAsync();
    }
}

public class SftpArchiveSinkTests(SftpServer server) : IClassFixture<SftpServer>
{
    private SftpArchiveSink Sink(string hostKey) => new(Options.Create(new InboxArchiveOptions
    {
        Enabled = true, Host = server.Host, Port = server.Port, Username = SftpServer.User, Password = SftpServer.Password,
        HostKeySha256 = hostKey, RemoteDirectory = "/upload/kickgateway-archive", TimeoutSeconds = 20,
    }));

    [SkippableFact]
    public async Task Uploads_creating_directories_and_replaces_an_earlier_copy()
    {
        Skip.If(server.SkipReason is not null, server.SkipReason);
        var sink = Sink(server.HostKey());
        const string path = "ReceivedRealtimeEvents/2026/ReceivedRealtimeEvents-2026-11-17.ndjson.gz";

        var location = await sink.UploadAsync(path, new MemoryStream("first, longer content"u8.ToArray()), default);
        await sink.UploadAsync(path, new MemoryStream("second"u8.ToArray()), default);

        Assert.Equal("/upload/kickgateway-archive/" + path, location);
        using var client = server.Client();
        using var read = new MemoryStream();
        client.DownloadFile(location, read);
        Assert.Equal("second", System.Text.Encoding.UTF8.GetString(read.ToArray()));
        Assert.False(client.Exists(location + ".partial"));
    }

    [SkippableFact]
    public async Task Refuses_a_server_with_another_host_key()
    {
        Skip.If(server.SkipReason is not null, server.SkipReason);
        var sink = Sink("SHA256:AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA");

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            sink.UploadAsync("x/never.ndjson.gz", new MemoryStream([1, 2, 3]), default));

        Assert.Contains("does not match", ex.Message);
        using var client = server.Client();
        Assert.False(client.Exists("/upload/kickgateway-archive/x"));
    }
}
