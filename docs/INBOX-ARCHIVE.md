# Inbox archive

The ingest inboxes (`ReceivedWebhooks`, `ReceivedRealtimeEvents`, `ReceivedTwitchEvents`) hold the
verbatim payloads and are purged after `InboxRetention:Days` (see `CHAT-ANALYTICS.md` → Inbox retention).
With `InboxArchive:Enabled`, every UTC day of every inbox is first copied off-site over SFTP - on prod to
the Synology NAS, reached over the WireGuard tunnel - and only then deleted. Code:
`src/TailoredApps.KickGateway.Api/Retention/InboxArchive.cs` (`InboxArchiver`, `SftpArchiveSink`).

## Behaviour

- **Whole days.** A day is archived once it lies entirely before the purge cutoff (now − `Days`, clamped to
  the projector's checkpoints as before). The purge then deletes up to the midnight on or before the
  cutoff, so with the archive on the inboxes keep 7-8 days instead of exactly 7.
- **Never delete without a copy.** A day that fails to export or upload stops that inbox's purge at the
  start of that day; the error is logged (`Inbox archive: ... failed`) and the next hourly run retries.
  An unreachable NAS therefore makes the inbox grow again - watch for that log line. The other inboxes
  carry on.
- **Once per day.** Each archived day gets a row in `InboxArchiveDays` (inbox, day, rows, bytes,
  SHA-256, remote path) and is never exported again. Deleting a row there makes the next run export
  that day again (only what is still in the inbox).
- **Atomic files.** Upload goes to `<file>.partial`, renamed when complete; an existing file of the same
  name is replaced.
- The export is one streamed read of the day (index on `ReceivedAt`), gzip-compressed into a temp file in
  the container (`/tmp`, deleted afterwards; a realtime day is a few hundred MB compressed).

## Files

```
<RemoteDirectory>/<Inbox>/<yyyy>/<Inbox>-<yyyy-MM-dd>.ndjson.gz
/kickgateway-archive/ReceivedRealtimeEvents/2026/ReceivedRealtimeEvents-2026-11-21.ndjson.gz
```

One JSON object per line, every column of the row under its property name (`DedupeKey`, `ReceivedAt`,
`RawData`, ...). Payload columns (`RawBody`, `RawData`, `Headers`) are the stored strings, unchanged. Times
are UTC (written without a `Z`). Read with `zcat <file> | jq .` (the payload itself:
`zcat <file> | jq '.RawData | fromjson'`). Check a copy: `sha256sum <file>` against `InboxArchiveDays.Sha256`.

The archive is also the only source for a read-model rebuild older than the retention window: re-insert the
rows into the inbox and move the checkpoints back (`CHAT-ANALYTICS.md` → Rebuild).

**Personal data.** The files hold chat messages and usernames. An erasure request covers the NAS archive
too (`CHAT-ANALYTICS.md` → Personal data): rewrite the affected day files without the person's lines.

## Configuration

| Setting | Prod (`deploy.yml` → `.env`) | Notes |
|---|---|---|
| `InboxArchive:Enabled` | var `INBOX_ARCHIVE_ENABLED` | `true` to turn on; default off |
| `InboxArchive:Host` / `Port` | vars `INBOX_ARCHIVE_HOST` / `INBOX_ARCHIVE_PORT` | NAS LAN address, port 22 by default |
| `InboxArchive:Username` | var `INBOX_ARCHIVE_USERNAME` | dedicated NAS user |
| `InboxArchive:Password` | secret `INBOX_ARCHIVE_PASSWORD` | used when no key is set |
| `InboxArchive:PrivateKeyBase64` (+ `PrivateKeyPassphrase`) | secret `INBOX_ARCHIVE_PRIVATE_KEY_BASE64` | `base64 -w0 id_ed25519`; wins over the password |
| `InboxArchive:HostKeySha256` | var `INBOX_ARCHIVE_HOST_KEY_SHA256` | **required**; any other server key is refused |
| `InboxArchive:RemoteDirectory` | var `INBOX_ARCHIVE_REMOTE_DIRECTORY` | default `/kickgateway-archive` |

## Prod setup (Synology over WireGuard)

1. **NAS.** Create a shared folder `kickgateway-archive` and a user (e.g. `kickgateway-archive`) with
   read/write on that folder only, no access to other folders and no DSM applications. Control Panel →
   File Services → FTP → enable **SFTP** (port 22). On Synology's SFTP the shared folders appear at the
   root, hence `/kickgateway-archive`. In the NAS firewall allow port 22 from `10.10.0.1` (the VPS
   tunnel address) only.
2. **Route.** The VPS reaches the home LAN only for addresses in the UDM-SE peer's `AllowedIPs`
   (hq-config `vault_wireguard_peers`). Add the NAS address as `/32` there and re-run hq-config's
   `wireguard` tag (the tunnel restarts for a moment). Containers need nothing more: Docker masquerades
   their traffic, so the NAS sees `10.10.0.1`. On the UDM-SE allow traffic from the WireGuard
   interface to the NAS on port 22 if a firewall rule blocks it.
3. **Check from the VPS:** `ssh-keyscan -p 22 <nas-ip> 2>/dev/null | ssh-keygen -lf -` prints the host
   key fingerprints - take the `SHA256:...` of the key type the server prefers (ED25519 when listed). Then
   `sftp kickgateway-archive@<nas-ip>` and `ls /kickgateway-archive`.
4. **GitHub** (repo settings → Secrets and variables → Actions): set the variables and the password secret
   from the table, `INBOX_ARCHIVE_ENABLED=true`, then deploy. The Api logs
   `Inbox archive on: ...` at start and `Inbox archive: <inbox> <day> -> <path> (...)` per day.
5. **Verify:**
   ```sql
   SELECT Inbox, Day, Rows, Bytes / 1048576 AS MB, RemotePath, ArchivedAt
   FROM InboxArchiveDays ORDER BY Day DESC, Inbox;
   ```
