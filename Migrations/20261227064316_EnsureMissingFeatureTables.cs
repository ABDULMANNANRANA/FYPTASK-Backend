using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TODOLISTAPI.Migrations
{
    /// <inheritdoc />
    public partial class EnsureMissingFeatureTables : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // ============================================================
            // FOUR TABLES WERE MISSING FROM THE MIGRATION HISTORY
            // ------------------------------------------------------------
            // PersonalContacts, TaskMentions, TaskResponses and UserLocations
            // exist in Models/TodoSmartAlertsContext.cs and in
            // TodoSmartAlertsContextModelSnapshot.cs, but NO earlier migration
            // ever created them: this project was originally scaffolded
            // (Scaffold-DbContext) from a live database, so those tables were
            // present in that database without ever being recorded as a
            // migration step.
            //
            // Consequence: `dotnet ef database update` against a clean SQL
            // Server produced a database that was missing them, and the
            // contacts / @mention / task-response features failed at runtime
            // with "Invalid object name 'TaskMentions'" style errors, while
            // every restore from the committed .sql backup inherited the same
            // gap.
            //
            // Each block is guarded by IF OBJECT_ID(...) IS NULL, so this
            // migration is a NO-OP on the original database (where the tables
            // already exist) and a correct creation step on a clean one. No
            // existing table, row, key or index is touched.
            //
            // Defaults use GETUTCDATE() because instants are stored in UTC
            // now (Services/AppClock.cs); the application always supplies
            // these values explicitly, so the default is only a safety net.
            // ============================================================

            // ---- Users: the GPS columns ---------------------------------
            // Users.LastLatitude / LastLongitude / LastLocationUpdatedAt are
            // read by the nearest-member assignment engine, group arrival,
            // attendance geofencing and the live-location card — but no
            // migration never created them either. They only existed in the
            // original scaffolded database. On a clean server every one of
            // those features failed with "Invalid column name 'LastLatitude'".
            //
            // decimal(9,6) is the type the later migrations convert to
            // (see the "float -> decimal(9,6)" comments in AddTaskAttachments
            // and AddTaskDependencies); it is used from the start here.
            // datetime (not datetime2) matches the rest of the legacy schema.
            migrationBuilder.Sql(@"
IF COL_LENGTH('dbo.Users', 'LastLatitude') IS NULL
BEGIN
    ALTER TABLE dbo.Users ADD LastLatitude decimal(9,6) NULL;
END

IF COL_LENGTH('dbo.Users', 'LastLongitude') IS NULL
BEGIN
    ALTER TABLE dbo.Users ADD LastLongitude decimal(9,6) NULL;
END

IF COL_LENGTH('dbo.Users', 'LastLocationUpdatedAt') IS NULL
BEGIN
    ALTER TABLE dbo.Users ADD LastLocationUpdatedAt datetime NULL;
END
");

            // ---- Notifications: Sender + Type ----------------------------
            // Notifications.Type drives the client's icon/title and is set on
            // every notification the app creates ("TaskAssignmentOffer",
            // "GroupArrived", "AttendanceLate", ...); Notifications.SenderId
            // records who caused it. Neither column was ever created by a
            // migration, so on a clean database every notification INSERT that
            // supplied a Type failed with "Invalid column name 'Type'".
            migrationBuilder.Sql(@"
IF COL_LENGTH('dbo.Notifications', 'SenderId') IS NULL
BEGIN
    ALTER TABLE dbo.Notifications ADD SenderId int NULL;
END

IF COL_LENGTH('dbo.Notifications', 'Type') IS NULL
BEGIN
    ALTER TABLE dbo.Notifications ADD Type varchar(30) NULL;
END

IF NOT EXISTS (SELECT 1 FROM sys.foreign_keys WHERE name = 'FK_Notifications_Sender')
   AND COL_LENGTH('dbo.Notifications', 'SenderId') IS NOT NULL
BEGIN
    ALTER TABLE dbo.Notifications
        ADD CONSTRAINT FK_Notifications_Sender FOREIGN KEY (SenderId) REFERENCES dbo.Users (Id);
END

IF NOT EXISTS (SELECT 1 FROM sys.indexes
                WHERE name = 'IX_Notifications_SenderId'
                  AND object_id = OBJECT_ID('dbo.Notifications'))
BEGIN
    CREATE INDEX IX_Notifications_SenderId ON dbo.Notifications (SenderId);
END
");

            // ---- PersonalContacts -------------------------------------------------
            migrationBuilder.Sql(@"
IF OBJECT_ID(N'dbo.PersonalContacts', N'U') IS NULL
BEGIN
    CREATE TABLE [PersonalContacts] (
        [Id] int NOT NULL IDENTITY,
        [UserId] int NOT NULL,
        [ContactUserId] int NULL,
        [Name] varchar(150) NOT NULL,
        [Phone] varchar(20) NOT NULL,
        [AddedAt] datetime NOT NULL DEFAULT ((GETUTCDATE())),
        CONSTRAINT [PK_PersonalContacts] PRIMARY KEY ([Id]),
        CONSTRAINT [FK_PersonalContacts_User] FOREIGN KEY ([UserId]) REFERENCES [Users] ([Id]) ON DELETE CASCADE,
        CONSTRAINT [FK_PersonalContacts_Users_ContactUserId] FOREIGN KEY ([ContactUserId]) REFERENCES [Users] ([Id])
    );
    CREATE INDEX [IX_PersonalContacts_ContactUserId] ON [PersonalContacts] ([ContactUserId]);
    CREATE UNIQUE INDEX [IX_PersonalContacts_UserId_ContactUserId] ON [PersonalContacts] ([UserId], [ContactUserId]) WHERE [ContactUserId] IS NOT NULL;
    CREATE UNIQUE INDEX [UX_PersonalContacts_UserId_Phone] ON [PersonalContacts] ([UserId], [Phone]);
END
");

            // ---- TaskMentions -------------------------------------------------
            migrationBuilder.Sql(@"
IF OBJECT_ID(N'dbo.TaskMentions', N'U') IS NULL
BEGIN
    CREATE TABLE [TaskMentions] (
        [Id] int NOT NULL IDENTITY,
        [TaskId] int NOT NULL,
        [MentionedUserId] int NOT NULL,
        [MentionedBy] int NOT NULL,
        [MentionedAt] datetime NOT NULL DEFAULT ((GETUTCDATE())),
        CONSTRAINT [PK__TaskMent__3214EC0723C30B6C] PRIMARY KEY ([Id]),
        CONSTRAINT [FK_TaskMentions_MentionedBy] FOREIGN KEY ([MentionedBy]) REFERENCES [Users] ([Id]),
        CONSTRAINT [FK_TaskMentions_MentionedUser] FOREIGN KEY ([MentionedUserId]) REFERENCES [Users] ([Id]),
        CONSTRAINT [FK_TaskMentions_Task] FOREIGN KEY ([TaskId]) REFERENCES [Tasks] ([Id]) ON DELETE CASCADE
    );
    CREATE INDEX [IX_TaskMentions_MentionedBy] ON [TaskMentions] ([MentionedBy]);
    CREATE INDEX [IX_TaskMentions_MentionedUserId] ON [TaskMentions] ([MentionedUserId]);
    CREATE UNIQUE INDEX [UQ_TaskMention] ON [TaskMentions] ([TaskId], [MentionedUserId]);
END
");

            // ---- TaskResponses -------------------------------------------------
            migrationBuilder.Sql(@"
IF OBJECT_ID(N'dbo.TaskResponses', N'U') IS NULL
BEGIN
    CREATE TABLE [TaskResponses] (
        [Id] int NOT NULL IDENTITY,
        [TaskId] int NOT NULL,
        [UserId] int NOT NULL,
        [Response] varchar(20) NOT NULL,
        [RespondedAt] datetime NOT NULL DEFAULT ((GETUTCDATE())),
        CONSTRAINT [PK__TaskResp__3214EC0715247833] PRIMARY KEY ([Id]),
        CONSTRAINT [FK_TaskResponses_Task] FOREIGN KEY ([TaskId]) REFERENCES [Tasks] ([Id]) ON DELETE CASCADE,
        CONSTRAINT [FK_TaskResponses_User] FOREIGN KEY ([UserId]) REFERENCES [Users] ([Id])
    );
    CREATE INDEX [IX_TaskResponses_UserId] ON [TaskResponses] ([UserId]);
    CREATE UNIQUE INDEX [UQ_TaskResponses] ON [TaskResponses] ([TaskId], [UserId]);
END
");

            // ---- UserLocations -------------------------------------------------
            migrationBuilder.Sql(@"
IF OBJECT_ID(N'dbo.UserLocations', N'U') IS NULL
BEGIN
    CREATE TABLE [UserLocations] (
        [Id] int NOT NULL IDENTITY,
        [UserId] int NOT NULL,
        [Latitude] decimal(10,7) NOT NULL,
        [Longitude] decimal(10,7) NOT NULL,
        [Accuracy] decimal(10,2) NULL,
        [UpdatedAt] datetime NOT NULL DEFAULT ((GETUTCDATE())),
        CONSTRAINT [PK__UserLoca__3214EC0747FDD528] PRIMARY KEY ([Id]),
        CONSTRAINT [FK_UserLocations_User] FOREIGN KEY ([UserId]) REFERENCES [Users] ([Id]) ON DELETE CASCADE
    );
    CREATE UNIQUE INDEX [UQ__UserLoca__1788CC4D56EC433A] ON [UserLocations] ([UserId]);
END
");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Down is intentionally empty.
            //
            // These four tables are part of the model and may hold live user
            // data on the original database, so an automatic rollback could
            // destroy data that this migration never created there. Dropping
            // them is a deliberate manual decision, not a migration step.
        }
    }
}
