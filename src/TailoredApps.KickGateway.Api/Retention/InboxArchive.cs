using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Renci.SshNet;
using TailoredApps.KickGateway.Api.Data;

namespace TailoredApps.KickGateway.Api.Retention;

/// <summary>Configuration section <c>InboxArchive</c>: where the retention purge copies each inbox day before deleting it.</summary>
public sealed class InboxArchiveOptions
{
    public const string SectionName = "InboxArchive";

    /// <summary>Archive every inbox day before the retention purge deletes it. Off = the purge deletes without a copy.</summary>
    public bool Enabled { get; set; }

    /// <summary>SFTP server (on prod: the Synology NAS, reached over the WireGuard tunnel).</summary>
    public string Host { get; set; } = "";

    public int Port { get; set; } = 22;

    public string Username { get; set; } = "";

    /// <summary>Password authentication. Used when <see cref="PrivateKeyBase64"/> is empty.</summary>
    public string Password { get; set; } = "";

    /// <summary>OpenSSH / PEM private key, base64 of the whole key file (an env var cannot hold the newlines).</summary>
    public string PrivateKeyBase64 { get; set; } = "";

    public string PrivateKeyPassphrase { get; set; } = "";

    /// <summary>
    /// The server's host key, as printed by <c>ssh-keygen -lf</c> or <c>ssh-keyscan host | ssh-keygen -lf -</c>
    /// (<c>SHA256:...</c>; the prefix is optional). Required: a server with any other key is refused, so the
    /// archive cannot be handed to whoever answers on that address.
    /// </summary>
    public string HostKeySha256 { get; set; } = "";

    /// <summary>Directory on the server the files go under (<c>&lt;dir&gt;/&lt;Inbox&gt;/&lt;yyyy&gt;/&lt;Inbox&gt;-&lt;yyyy-MM-dd&gt;.ndjson.gz</c>).</summary>
    public string RemoteDirectory { get; set; } = "/kickgateway-archive";

    /// <summary>Connect and per-operation timeout.</summary>
    public int TimeoutSeconds { get; set; } = 60;
}

/// <summary>Where archive files go. Production: <see cref="SftpArchiveSink"/>.</summary>
public interface IInboxArchiveSink
{
    /// <summary>Stores <paramref name="content"/> under <paramref name="relativePath"/>, replacing an earlier copy.</summary>
    /// <returns>The full location of the stored file, recorded in <see cref="InboxArchiveDay.RemotePath"/>.</returns>
    Task<string> UploadAsync(string relativePath, Stream content, CancellationToken ct);
}

/// <summary>
/// Exports whole UTC days of the ingest inboxes to gzip-compressed NDJSON (one row per line, every column, as
/// stored) and uploads them before the retention purge may delete them. A day is archived once it lies entirely
/// before the purge cutoff, so the purge boundary becomes the midnight on or before the cutoff. A day that fails
/// to export or upload stops that inbox's purge at the start of the day - nothing is ever deleted without a copy;
/// the next run retries it. Each archived day is recorded in <c>InboxArchiveDays</c> and never exported again.
/// </summary>
public sealed class InboxArchiver(Func<KickGatewayDbContext> openDb, IInboxArchiveSink sink, ILogger log)
{
    public const string Webhooks = nameof(KickGatewayDbContext.ReceivedWebhooks);
    public const string Realtime = nameof(KickGatewayDbContext.ReceivedRealtimeEvents);
    public const string Twitch = nameof(KickGatewayDbContext.ReceivedTwitchEvents);

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = false };

    /// <summary>Archives every not-yet-archived day of <paramref name="inbox"/> that ends on or before <paramref name="cutoff"/>.</summary>
    /// <returns>The boundary the purge may delete up to (exclusive): never later than <paramref name="cutoff"/>.</returns>
    public async Task<DateTime> ArchiveThroughAsync(string inbox, DateTime cutoff, CancellationToken ct)
    {
        var boundary = cutoff.Date;
        HashSet<DateOnly> archived;
        await using (var db = openDb())
            archived = (await db.InboxArchiveDays.AsNoTracking().Where(x => x.Inbox == inbox).Select(x => x.Day).ToListAsync(ct)).ToHashSet();

        var next = await FirstReceivedAtAsync(inbox, DateTime.MinValue, boundary, ct);
        while (next is { } at)
        {
            var day = DateOnly.FromDateTime(at);
            var start = day.ToDateTime(TimeOnly.MinValue);
            if (!archived.Contains(day))
            {
                try
                {
                    await ArchiveDayAsync(inbox, day, ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    log.LogError(ex, "Inbox archive: {Inbox} {Day:yyyy-MM-dd} failed; its rows stay until the next run", inbox, day);
                    return start;
                }
            }
            next = await FirstReceivedAtAsync(inbox, start.AddDays(1), boundary, ct);
        }
        return boundary;
    }

    private async Task ArchiveDayAsync(string inbox, DateOnly day, CancellationToken ct)
    {
        var from = day.ToDateTime(TimeOnly.MinValue);
        var to = from.AddDays(1);
        var started = DateTime.UtcNow;

        var temp = Path.Combine(Path.GetTempPath(), $"kickgateway-{inbox}-{day:yyyy-MM-dd}-{Guid.NewGuid():N}.ndjson.gz");
        await using var file = new FileStream(temp, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 1 << 16,
            FileOptions.DeleteOnClose | FileOptions.Asynchronous);

        long rows = 0;
        await using (var gz = new GZipStream(file, CompressionLevel.Optimal, leaveOpen: true))
        await using (var db = openDb())
        {
            // A day of realtime frames is ~0.5 M rows: one streamed read, well past the default 30 s.
            db.Database.SetCommandTimeout(TimeSpan.FromMinutes(30));
            await foreach (var row in Rows(db, inbox, from, to).WithCancellation(ct))
            {
                await gz.WriteAsync(JsonSerializer.SerializeToUtf8Bytes(row, row.GetType(), Json), ct);
                gz.WriteByte((byte)'\n');
                rows++;
            }
        }

        var bytes = file.Length;
        file.Position = 0;
        var sha = Convert.ToHexStringLower(await SHA256.HashDataAsync(file, ct));
        file.Position = 0;

        var relative = $"{inbox}/{day:yyyy}/{inbox}-{day:yyyy-MM-dd}.ndjson.gz";
        var location = await sink.UploadAsync(relative, file, ct);

        await using (var db = openDb())
        {
            db.InboxArchiveDays.Add(new InboxArchiveDay
            {
                Inbox = inbox, Day = day, Rows = rows, Bytes = bytes, Sha256 = sha, RemotePath = location, ArchivedAt = DateTime.UtcNow,
            });
            await db.SaveChangesAsync(ct);
        }
        log.LogInformation("Inbox archive: {Inbox} {Day:yyyy-MM-dd} -> {Location} ({Rows} rows, {Bytes} bytes, {Elapsed})",
            inbox, day, location, rows, bytes, DateTime.UtcNow - started);
    }

    /// <summary>Earliest <c>ReceivedAt</c> in [<paramref name="from"/>, <paramref name="before"/>) - an index seek on every inbox.</summary>
    private async Task<DateTime?> FirstReceivedAtAsync(string inbox, DateTime from, DateTime before, CancellationToken ct)
    {
        await using var db = openDb();
        return inbox switch
        {
            Webhooks => await db.ReceivedWebhooks.Where(x => x.ReceivedAt >= from && x.ReceivedAt < before).MinAsync(x => (DateTime?)x.ReceivedAt, ct),
            Realtime => await db.ReceivedRealtimeEvents.Where(x => x.ReceivedAt >= from && x.ReceivedAt < before).MinAsync(x => (DateTime?)x.ReceivedAt, ct),
            Twitch => await db.ReceivedTwitchEvents.Where(x => x.ReceivedAt >= from && x.ReceivedAt < before).MinAsync(x => (DateTime?)x.ReceivedAt, ct),
            _ => throw new ArgumentOutOfRangeException(nameof(inbox), inbox, "Unknown inbox"),
        };
    }

    private static IAsyncEnumerable<object> Rows(KickGatewayDbContext db, string inbox, DateTime from, DateTime to) => inbox switch
    {
        Webhooks => db.ReceivedWebhooks.AsNoTracking().Where(x => x.ReceivedAt >= from && x.ReceivedAt < to).OrderBy(x => x.ReceivedAt).AsAsyncEnumerable(),
        Realtime => db.ReceivedRealtimeEvents.AsNoTracking().Where(x => x.ReceivedAt >= from && x.ReceivedAt < to).OrderBy(x => x.ReceivedAt).AsAsyncEnumerable(),
        Twitch => db.ReceivedTwitchEvents.AsNoTracking().Where(x => x.ReceivedAt >= from && x.ReceivedAt < to).OrderBy(x => x.ReceivedAt).AsAsyncEnumerable(),
        _ => throw new ArgumentOutOfRangeException(nameof(inbox), inbox, "Unknown inbox"),
    };
}

/// <summary>Uploads archive files over SFTP: to <c>&lt;path&gt;.partial</c> first, renamed when complete, so a file under its real name is always whole.</summary>
public sealed class SftpArchiveSink(IOptions<InboxArchiveOptions> options) : IInboxArchiveSink
{
    public async Task<string> UploadAsync(string relativePath, Stream content, CancellationToken ct)
    {
        var o = options.Value;
        if (string.IsNullOrWhiteSpace(o.Host) || string.IsNullOrWhiteSpace(o.Username))
            throw new InvalidOperationException("InboxArchive:Host and InboxArchive:Username are required");
        if (string.IsNullOrWhiteSpace(o.HostKeySha256))
            throw new InvalidOperationException("InboxArchive:HostKeySha256 is required (ssh-keyscan <host> | ssh-keygen -lf -)");

        using var client = new SftpClient(Connection(o));
        client.OperationTimeout = TimeSpan.FromSeconds(Math.Max(5, o.TimeoutSeconds));
        string? offered = null;
        client.HostKeyReceived += (_, e) =>
        {
            offered = e.FingerPrintSHA256;
            e.CanTrust = HostKeyMatches(o.HostKeySha256, e.FingerPrintSHA256);
        };
        try
        {
            await client.ConnectAsync(ct);
        }
        catch (Exception ex) when (offered is not null && !HostKeyMatches(o.HostKeySha256, offered))
        {
            throw new InvalidOperationException($"SFTP host key SHA256:{offered} does not match InboxArchive:HostKeySha256", ex);
        }

        var remote = $"{o.RemoteDirectory.TrimEnd('/')}/{relativePath}";
        await EnsureDirectoryAsync(client, remote[..remote.LastIndexOf('/')], ct);
        var partial = remote + ".partial";
        await client.UploadFileAsync(content, partial, ct);
        if (await client.ExistsAsync(remote, ct)) await client.DeleteFileAsync(remote, ct);
        await client.RenameFileAsync(partial, remote, ct);
        client.Disconnect();
        return remote;
    }

    /// <summary>True when <paramref name="actual"/> (SSH.NET: unpadded base64) is the configured fingerprint, with or without <c>SHA256:</c> / padding.</summary>
    public static bool HostKeyMatches(string configured, string actual)
    {
        static string Normalize(string s)
        {
            s = s.Trim();
            if (s.StartsWith("SHA256:", StringComparison.OrdinalIgnoreCase)) s = s[7..];
            return s.TrimEnd('=');
        }
        return Normalize(configured).Length > 0 && string.Equals(Normalize(configured), Normalize(actual), StringComparison.Ordinal);
    }

    private static Renci.SshNet.ConnectionInfo Connection(InboxArchiveOptions o)
    {
        AuthenticationMethod auth;
        if (!string.IsNullOrWhiteSpace(o.PrivateKeyBase64))
        {
            var key = new MemoryStream(Convert.FromBase64String(o.PrivateKeyBase64.Trim()));
            var file = string.IsNullOrEmpty(o.PrivateKeyPassphrase) ? new PrivateKeyFile(key) : new PrivateKeyFile(key, o.PrivateKeyPassphrase);
            auth = new PrivateKeyAuthenticationMethod(o.Username, file);
        }
        else
        {
            auth = new PasswordAuthenticationMethod(o.Username, o.Password);
        }
        return new Renci.SshNet.ConnectionInfo(o.Host, o.Port, o.Username, auth) { Timeout = TimeSpan.FromSeconds(Math.Max(5, o.TimeoutSeconds)) };
    }

    private static async Task EnsureDirectoryAsync(SftpClient client, string path, CancellationToken ct)
    {
        var current = path.StartsWith('/') ? "" : ".";
        foreach (var part in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            current = current == "." ? part : $"{current}/{part}";
            if (!await client.ExistsAsync(current, ct)) await client.CreateDirectoryAsync(current, ct);
        }
    }
}
