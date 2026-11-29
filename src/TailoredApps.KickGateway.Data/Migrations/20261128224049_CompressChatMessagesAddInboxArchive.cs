using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TailoredApps.KickGateway.Api.Data.Migrations
{
    /// <summary>
    /// PAGE compression for <c>ChatMessages</c> (the table and all its indexes) and the <c>InboxArchiveDays</c>
    /// ledger of the off-site inbox archive.
    /// <para>
    /// The compression is idempotent on purpose. On prod it was applied by hand first
    /// (<c>deploy/sql/20261128_chatmessages_page_compression.sql</c>, ONLINE + RESUMABLE, 46 -> 14 GB), because a
    /// rebuild here runs inside Api startup. This migration then finds every index compressed and only records
    /// itself; on a fresh or small database (dev, tests) it rebuilds what is not compressed yet. EF's own
    /// drop + create of the seven indexes is deliberately not used: the model snapshot carries the
    /// <c>UseDataCompression</c> annotations, the SQL below does the work.
    /// </para>
    /// </summary>
    public partial class CompressChatMessagesAddInboxArchive : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(Rebuild("PAGE"));

            migrationBuilder.CreateTable(
                name: "InboxArchiveDays",
                columns: table => new
                {
                    Inbox = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    Day = table.Column<DateOnly>(type: "date", nullable: false),
                    Rows = table.Column<long>(type: "bigint", nullable: false),
                    Bytes = table.Column<long>(type: "bigint", nullable: false),
                    Sha256 = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    RemotePath = table.Column<string>(type: "nvarchar(400)", maxLength: 400, nullable: false),
                    ArchivedAt = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_InboxArchiveDays", x => new { x.Inbox, x.Day });
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(name: "InboxArchiveDays");
            migrationBuilder.Sql(Rebuild("NONE"));
        }

        /// <summary>Rebuilds every <c>ChatMessages</c> index (clustered included) whose compression differs from <paramref name="compression"/>.</summary>
        private static string Rebuild(string compression) => $"""
            DECLARE @sql nvarchar(max) = N'';
            SELECT @sql += N'ALTER INDEX ' + QUOTENAME(i.name) + N' ON [dbo].[ChatMessages] REBUILD WITH (DATA_COMPRESSION = {compression});' + NCHAR(10)
            FROM sys.indexes AS i
            JOIN sys.partitions AS p ON p.object_id = i.object_id AND p.index_id = i.index_id
            WHERE i.object_id = OBJECT_ID(N'[dbo].[ChatMessages]')
              AND i.index_id > 0
              AND p.data_compression_desc <> N'{compression}'
            ORDER BY i.index_id;
            EXEC sys.sp_executesql @sql;
            """;
    }
}
