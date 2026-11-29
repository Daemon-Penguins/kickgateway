using System.ComponentModel.DataAnnotations;

namespace TailoredApps.KickGateway.Api.Data;

/// <summary>
/// One UTC day of one ingest inbox (<c>ReceivedWebhooks</c> / <c>ReceivedRealtimeEvents</c> /
/// <c>ReceivedTwitchEvents</c>) that was exported to the off-site archive before the retention purge deleted it.
/// Retention never deletes a row whose day has no entry here while the archive is on.
/// </summary>
public class InboxArchiveDay
{
    /// <summary>Inbox table name, e.g. <c>ReceivedRealtimeEvents</c>.</summary>
    [MaxLength(64)]
    public string Inbox { get; set; } = "";

    /// <summary>The UTC day: rows with <c>ReceivedAt</c> in [Day, Day + 1).</summary>
    public DateOnly Day { get; set; }

    public long Rows { get; set; }

    /// <summary>Size of the uploaded <c>.ndjson.gz</c> file.</summary>
    public long Bytes { get; set; }

    /// <summary>Hex SHA-256 of the uploaded file, to verify the copy on the NAS.</summary>
    [MaxLength(64)]
    public string Sha256 { get; set; } = "";

    /// <summary>Path of the file on the archive server.</summary>
    [MaxLength(400)]
    public string RemotePath { get; set; } = "";

    public DateTime ArchivedAt { get; set; }
}
