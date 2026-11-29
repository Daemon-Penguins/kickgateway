/*
  PAGE compression of ChatMessages - the hand-run half of migration 20261128224049_CompressChatMessagesAddInboxArchive.

  Run it on the kickgateway database BEFORE deploying the Api that contains that migration, on any database whose
  ChatMessages is large: the migration rebuilds every index that is not PAGE-compressed yet, inside Api startup.
  After this script it finds them all compressed and only records itself. Already run on prod on 2026-11-28
  (45.9 -> 14.1 GB, about 13 minutes, online).

  Safe to re-run: it skips indexes that are already PAGE. RESUMABLE = ON: if the session drops, the rebuild pauses
  instead of rolling back -
      SELECT name, state_desc, percent_complete FROM sys.index_resumable_operations;
      ALTER INDEX [<name>] ON dbo.ChatMessages RESUME;
  then run the script again. ONLINE and RESUMABLE need EngineEdition 3 (Enterprise / Developer) or Azure; on
  Standard drop both options and expect each rebuild to block writes to ChatMessages while it runs.

  Disk: each rebuild needs room for the new copy of that index (the PK is the largest, ~1/3 of its current size
  once compressed). The old copies stay inside the data file as free space - shrink the file afterwards if needed
  (TRUNCATEONLY first; it gave nothing on prod because the new copies landed at the end of the file).

  Progress shows up in SSMS's Messages tab as each index starts and finishes.
*/
SET NOCOUNT ON;
SET LOCK_TIMEOUT -1;

DECLARE @table sysname = N'dbo.ChatMessages';
DECLARE @index sysname, @sql nvarchar(max), @t0 datetime2, @mb bigint, @s int;

-- Nonclustered first, the clustered PK (the largest) last.
DECLARE todo CURSOR LOCAL FAST_FORWARD FOR
    SELECT i.name
    FROM sys.indexes AS i
    JOIN sys.partitions AS p
        ON p.object_id = i.object_id
       AND p.index_id  = i.index_id
    WHERE i.object_id = OBJECT_ID(@table)
      AND i.index_id > 0
      AND p.data_compression_desc <> N'PAGE'
    ORDER BY CASE WHEN i.index_id = 1 THEN 1 ELSE 0 END, i.index_id;

OPEN todo;
FETCH NEXT FROM todo INTO @index;

WHILE @@FETCH_STATUS = 0
BEGIN
    SELECT @mb = SUM(used_page_count) / 128
    FROM sys.dm_db_partition_stats
    WHERE object_id = OBJECT_ID(@table)
      AND index_id  = INDEXPROPERTY(OBJECT_ID(@table), @index, 'IndexID');

    SET @t0 = SYSDATETIME();
    RAISERROR(N'%s: start (%I64d MB)', 0, 1, @index, @mb) WITH NOWAIT;

    SET @sql = N'ALTER INDEX ' + QUOTENAME(@index) + N' ON ' + @table + N' REBUILD WITH ('
             + N'DATA_COMPRESSION = PAGE, '
             + N'ONLINE = ON (WAIT_AT_LOW_PRIORITY (MAX_DURATION = 5 MINUTES, ABORT_AFTER_WAIT = SELF)), '
             + N'RESUMABLE = ON, MAXDOP = 4);';
    EXEC sys.sp_executesql @sql;

    SELECT @mb = SUM(used_page_count) / 128
    FROM sys.dm_db_partition_stats
    WHERE object_id = OBJECT_ID(@table)
      AND index_id  = INDEXPROPERTY(OBJECT_ID(@table), @index, 'IndexID');

    SET @s = DATEDIFF(second, @t0, SYSDATETIME());
    RAISERROR(N'%s: done -> %I64d MB in %d s', 0, 1, @index, @mb, @s) WITH NOWAIT;

    FETCH NEXT FROM todo INTO @index;
END

CLOSE todo;
DEALLOCATE todo;

SELECT
    [Index]       = i.name,
    [Compression] = p.data_compression_desc,
    [MB]          = SUM(ps.used_page_count) / 128
FROM sys.indexes AS i
JOIN sys.partitions AS p
    ON p.object_id = i.object_id
   AND p.index_id  = i.index_id
JOIN sys.dm_db_partition_stats AS ps
    ON ps.partition_id = p.partition_id
WHERE i.object_id = OBJECT_ID(@table)
GROUP BY i.name, p.data_compression_desc
ORDER BY [MB] DESC;
