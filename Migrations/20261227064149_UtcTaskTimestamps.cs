using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TODOLISTAPI.Migrations
{
    /// <inheritdoc />
    public partial class UtcTaskTimestamps : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // ------------------------------------------------------------
            // Tasks.CreatedAt default + trg_Tasks_UpdatedAt used GETDATE(),
            // i.e. the SERVER's local wall clock. Everything that compares a
            // stored instant to "now" now uses UTC (see Services/AppClock.cs),
            // so both of these must write UTC or a task updated by the trigger
            // would be stamped 5 hours in the future on a PKT server.
            //
            // Constraint names are looked up rather than hard-coded: the
            // default constraint was created by SQL Server with a generated
            // name (DF__Tasks__Created__...), so dropping it by guessing the
            // name would fail on a database created from any other script.
            // ------------------------------------------------------------

            migrationBuilder.Sql(@"
DECLARE @existingDefault sysname;

SELECT @existingDefault = dc.name
FROM sys.default_constraints AS dc
INNER JOIN sys.columns AS c
        ON c.object_id = dc.parent_object_id
       AND c.column_id = dc.parent_column_id
WHERE dc.parent_object_id = OBJECT_ID(N'dbo.Tasks')
  AND c.name = N'CreatedAt';

IF @existingDefault IS NOT NULL
BEGIN
    EXEC(N'ALTER TABLE dbo.Tasks DROP CONSTRAINT ' + QUOTENAME(@existingDefault));
END

IF NOT EXISTS (
    SELECT 1
    FROM sys.default_constraints AS dc
    INNER JOIN sys.columns AS c
            ON c.object_id = dc.parent_object_id
           AND c.column_id = dc.parent_column_id
    WHERE dc.parent_object_id = OBJECT_ID(N'dbo.Tasks')
      AND c.name = N'CreatedAt')
BEGIN
    ALTER TABLE dbo.Tasks
        ADD CONSTRAINT DF_Tasks_CreatedAt_Utc DEFAULT (GETUTCDATE()) FOR CreatedAt;
END
");

            // Recreate the AFTER UPDATE trigger so it stamps UTC. The guards
            // mirror the original definition exactly (RETURN when UpdatedAt was
            // set explicitly, and no recursion), only GETDATE() -> GETUTCDATE().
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

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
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
    UPDATE t SET UpdatedAt = GETDATE()
    FROM dbo.Tasks t INNER JOIN inserted i ON i.Id = t.Id;
END
");

            migrationBuilder.Sql(@"
DECLARE @existingDefault sysname;

SELECT @existingDefault = dc.name
FROM sys.default_constraints AS dc
INNER JOIN sys.columns AS c
        ON c.object_id = dc.parent_object_id
       AND c.column_id = dc.parent_column_id
WHERE dc.parent_object_id = OBJECT_ID(N'dbo.Tasks')
  AND c.name = N'CreatedAt';

IF @existingDefault IS NOT NULL
BEGIN
    EXEC(N'ALTER TABLE dbo.Tasks DROP CONSTRAINT ' + QUOTENAME(@existingDefault));
END

ALTER TABLE dbo.Tasks
    ADD CONSTRAINT DF_Tasks_CreatedAt DEFAULT (GETDATE()) FOR CreatedAt;
");
        }
    }
}
