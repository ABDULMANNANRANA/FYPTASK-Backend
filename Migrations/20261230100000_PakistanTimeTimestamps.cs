using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using TODOLISTAPI.Models;

#nullable disable

namespace TODOLISTAPI.Migrations
{
    /// <summary>
    /// Database-generated timestamps become PAKISTAN time (UTC+05:00).
    ///
    /// The application now writes and reads every timestamp in Pakistan time
    /// (Services/AppClock.cs). Any column default or trigger that still uses
    /// GETUTCDATE() would stamp UTC values into the same columns, so every
    /// such default is switched to DATEADD(HOUR, 5, GETUTCDATE()). Pakistan has
    /// no daylight saving time, so this fixed offset is exact.
    ///
    /// Every server-local GETDATE() default and every GETUTCDATE() default is
    /// moved to the fixed PKT expression, so the database no longer depends on
    /// the SQL Server's own zone. Down() restores GETUTCDATE(), the state the
    /// UTC migrations left; columns that used GETDATE() before this migration
    /// will then be UTC, so review them after a rollback.
    ///
    /// This migration does NOT change existing row values. See
    /// docs/PAKISTAN_TIME.md for the data review.
    /// </summary>
    [DbContext(typeof(TodoSmartAlertsContext))]
    [Migration("20261230100000_PakistanTimeTimestamps")]
    public partial class PakistanTimeTimestamps : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(@"
DECLARE @tbl sysname, @col sysname, @dc sysname;
DECLARE c CURSOR LOCAL FAST_FORWARD FOR
    SELECT OBJECT_NAME(dc.parent_object_id), col.name, dc.name
    FROM sys.default_constraints AS dc
    INNER JOIN sys.columns AS col
            ON col.object_id = dc.parent_object_id
           AND col.column_id = dc.parent_column_id
    WHERE (UPPER(dc.definition) LIKE '%GETDATE%' OR UPPER(dc.definition) LIKE '%GETUTCDATE%')
      AND UPPER(dc.definition) NOT LIKE '%DATEADD%';

OPEN c;
FETCH NEXT FROM c INTO @tbl, @col, @dc;
WHILE @@FETCH_STATUS = 0
BEGIN
    EXEC(N'ALTER TABLE dbo.' + QUOTENAME(@tbl) + N' DROP CONSTRAINT ' + QUOTENAME(@dc));
    EXEC(N'ALTER TABLE dbo.' + QUOTENAME(@tbl) + N' ADD CONSTRAINT ' + QUOTENAME(@dc)
         + N' DEFAULT (DATEADD(HOUR, 5, GETUTCDATE())) FOR ' + QUOTENAME(@col));
    FETCH NEXT FROM c INTO @tbl, @col, @dc;
END
CLOSE c;
DEALLOCATE c;
");

            migrationBuilder.Sql(@"
IF OBJECT_ID(N'dbo.trg_Tasks_UpdatedAt', N'TR') IS NOT NULL
BEGIN
    DROP TRIGGER dbo.trg_Tasks_UpdatedAt;
END
");

            migrationBuilder.Sql(@"
CREATE TRIGGER trg_Tasks_UpdatedAt ON dbo.Tasks AFTER UPDATE AS
BEGIN
    SET NOCOUNT ON;
    IF UPDATE(UpdatedAt) RETURN;
    UPDATE t SET UpdatedAt = DATEADD(HOUR, 5, GETUTCDATE())
    FROM dbo.Tasks t INNER JOIN inserted i ON i.Id = t.Id;
END
");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(@"
DECLARE @tbl sysname, @col sysname, @dc sysname;
DECLARE c CURSOR LOCAL FAST_FORWARD FOR
    SELECT OBJECT_NAME(dc.parent_object_id), col.name, dc.name
    FROM sys.default_constraints AS dc
    INNER JOIN sys.columns AS col
            ON col.object_id = dc.parent_object_id
           AND col.column_id = dc.parent_column_id
    WHERE UPPER(dc.definition) LIKE '%DATEADD%GETUTCDATE%';

OPEN c;
FETCH NEXT FROM c INTO @tbl, @col, @dc;
WHILE @@FETCH_STATUS = 0
BEGIN
    EXEC(N'ALTER TABLE dbo.' + QUOTENAME(@tbl) + N' DROP CONSTRAINT ' + QUOTENAME(@dc));
    EXEC(N'ALTER TABLE dbo.' + QUOTENAME(@tbl) + N' ADD CONSTRAINT ' + QUOTENAME(@dc)
         + N' DEFAULT (GETUTCDATE()) FOR ' + QUOTENAME(@col));
    FETCH NEXT FROM c INTO @tbl, @col, @dc;
END
CLOSE c;
DEALLOCATE c;
");

            migrationBuilder.Sql(@"
IF OBJECT_ID(N'dbo.trg_Tasks_UpdatedAt', N'TR') IS NOT NULL
BEGIN
    DROP TRIGGER dbo.trg_Tasks_UpdatedAt;
END
");

            migrationBuilder.Sql(@"
CREATE TRIGGER trg_Tasks_UpdatedAt ON dbo.Tasks AFTER UPDATE AS
BEGIN
    SET NOCOUNT ON;
    IF UPDATE(UpdatedAt) RETURN;
    UPDATE t SET UpdatedAt = GETUTCDATE()
    FROM dbo.Tasks t INNER JOIN inserted i ON i.Id = t.Id;
END
");
        }
    }
}
