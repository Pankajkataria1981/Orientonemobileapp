-- =====================================================================================================
-- manual/IndexMaintenance.sql  —  Weekly index & statistics maintenance (SQL Server 2014 Standard compatible).
-- NOT executed by the migration runner. Schedule as a SQL Agent job step in database OrientFieldForce
-- (e.g. Sunday 02:00, after the weekly FULL backup has finished), or use Ola Hallengren's IndexOptimize instead:
--   EXECUTE dbo.IndexOptimize @Databases = 'OrientFieldForce', @FragmentationLow = NULL,
--       @FragmentationMedium = 'INDEX_REORGANIZE', @FragmentationHigh = 'INDEX_REBUILD_OFFLINE',
--       @FragmentationLevel1 = 10, @FragmentationLevel2 = 30, @UpdateStatistics = 'ALL', @OnlyModifiedStatistics = 'Y';
-- Standard edition has no ONLINE rebuilds: REBUILD takes a schema lock on the table, so run it off-hours.
-- =====================================================================================================
SET NOCOUNT ON;

DECLARE @MinPages INT = 1000;          -- ignore small indexes
DECLARE @ReorgPct FLOAT = 10.0, @RebuildPct FLOAT = 30.0;
DECLARE @sql NVARCHAR(MAX), @msg NVARCHAR(400);

DECLARE work CURSOR LOCAL FAST_FORWARD FOR
SELECT CASE WHEN ps.avg_fragmentation_in_percent >= @RebuildPct
            THEN N'ALTER INDEX ' + QUOTENAME(i.name) + N' ON ' + QUOTENAME(s.name) + N'.' + QUOTENAME(o.name) + N' REBUILD WITH (SORT_IN_TEMPDB = ON);'
            ELSE N'ALTER INDEX ' + QUOTENAME(i.name) + N' ON ' + QUOTENAME(s.name) + N'.' + QUOTENAME(o.name) + N' REORGANIZE;' END,
       s.name + N'.' + o.name + N'.' + i.name + N' ' + CONVERT(NVARCHAR(20), CAST(ps.avg_fragmentation_in_percent AS DECIMAL(5,1))) + N'%'
FROM sys.dm_db_index_physical_stats(DB_ID(), NULL, NULL, NULL, 'LIMITED') AS ps
JOIN sys.indexes AS i ON i.object_id = ps.object_id AND i.index_id = ps.index_id
JOIN sys.objects AS o ON o.object_id = ps.object_id
JOIN sys.schemas AS s ON s.schema_id = o.schema_id
WHERE o.is_ms_shipped = 0 AND i.name IS NOT NULL AND ps.page_count >= @MinPages
  AND ps.avg_fragmentation_in_percent >= @ReorgPct AND ps.alloc_unit_type_desc = 'IN_ROW_DATA'
ORDER BY ps.page_count DESC;

OPEN work;
FETCH NEXT FROM work INTO @sql, @msg;
WHILE @@FETCH_STATUS = 0
BEGIN
    RAISERROR(N'%s', 0, 1, @msg) WITH NOWAIT;
    EXEC (@sql);
    FETCH NEXT FROM work INTO @sql, @msg;
END
CLOSE work; DEALLOCATE work;

-- Statistics: the GPS table grows append-only; auto-update thresholds (20%) are reached late on big tables.
UPDATE STATISTICS dbo.AppEmployeeGPSLog WITH SAMPLE 10 PERCENT;
EXEC sys.sp_updatestats;

-- Integrity check (weekly; on large databases run PHYSICAL_ONLY on weekdays)
DBCC CHECKDB (0) WITH NO_INFOMSGS, ALL_ERRORMSGS;
