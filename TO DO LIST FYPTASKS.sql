-- TodoSmartAlerts | Basic version (final schema, plain commands)
-- Run on an empty SQL Server database.

CREATE DATABASE TodoListSmartAlertsTask;
GO
USE TodoListSmartAlertsTask;
GO

-- ========== TABLES ==========

CREATE TABLE Users (
    Id          int IDENTITY(1,1) PRIMARY KEY,
    FirstName   varchar(100) NOT NULL,
    LastName    varchar(100) NOT NULL,
    Email       varchar(200) NOT NULL UNIQUE,
    PhoneNumber varchar(20)  NULL,
    Password    varchar(255) NOT NULL,
    CreatedAt   datetime NULL DEFAULT GETDATE(),
    IsActive    bit NULL DEFAULT 1
);

CREATE TABLE GroupsUser (
    Id        int IDENTITY(1,1) PRIMARY KEY,
    Name      varchar(150) NOT NULL,
    CreatedBy int NOT NULL,
    CreatedAt datetime NOT NULL DEFAULT GETDATE(),
    FOREIGN KEY (CreatedBy) REFERENCES Users(Id)
);

CREATE TABLE UserSettings (
    Id                  int IDENTITY(1,1) PRIMARY KEY,
    UserId              int NOT NULL UNIQUE,
    NotificationEnabled bit NOT NULL DEFAULT 1,
    DarkModeEnabled     bit NOT NULL,
    SnoozeMinutes       int NOT NULL DEFAULT 5,
    UpdatedAt           datetime NOT NULL DEFAULT GETDATE(),
    FOREIGN KEY (UserId) REFERENCES Users(Id) ON DELETE CASCADE
);

CREATE TABLE GroupMembers (
    Id           int IDENTITY(1,1) PRIMARY KEY,
    GroupId      int NOT NULL,
    UserId       int NULL,
    Name         varchar(150) NULL,
    Phone        varchar(20) NULL,
    Role         varchar(10) NOT NULL DEFAULT 'Member',
    AddedAt      datetime NOT NULL DEFAULT GETDATE(),
    AddedBy      int NULL,
    ExpiresAtUtc datetime NULL,
    IsTemporary  bit NOT NULL DEFAULT 0,
    FOREIGN KEY (GroupId) REFERENCES GroupsUser(Id) ON DELETE CASCADE,
    FOREIGN KEY (UserId)  REFERENCES Users(Id)
);

CREATE TABLE Tasks (
    Id                   int IDENTITY(1,1) PRIMARY KEY,
    Title                varchar(300) NOT NULL,
    Description          varchar(max) NULL,
    IsTimeBased          bit NOT NULL DEFAULT 1,
    DueDate              date NULL,
    DueTime              time NULL,
    GroupId              int NULL,
    CreatedBy            int NOT NULL,
    AssignedTo           int NULL,
    Status               varchar(20) NOT NULL DEFAULT 'Pending',
    CreatedAt            datetime NOT NULL DEFAULT GETDATE(),
    UpdatedAt            datetime NOT NULL DEFAULT GETDATE(),
    -- geofence
    GeofenceEnabled      bit NOT NULL DEFAULT 1,
    GeofenceRadiusMeters int NOT NULL DEFAULT 200,
    Latitude             decimal(10,7) NULL,
    Longitude            decimal(10,7) NULL,
    -- group arrival
    IsGroupArrival       bit NOT NULL DEFAULT 0,
    GroupArrivalStatus   nvarchar(30) NULL,
    DestinationName      nvarchar(300) NULL,
    DestinationAddress   nvarchar(500) NULL,
    ArrivalNotified      bit NOT NULL DEFAULT 0,
    ArrivalNotifiedAt    datetime2 NULL,
    FOREIGN KEY (AssignedTo) REFERENCES Users(Id),
    FOREIGN KEY (CreatedBy)  REFERENCES Users(Id),
    FOREIGN KEY (GroupId)    REFERENCES GroupsUser(Id) ON DELETE SET NULL
);

CREATE TABLE ForwardedTasks (
    Id             int IDENTITY(1,1) PRIMARY KEY,
    OriginalTaskId int NOT NULL,
    ForwardedBy    int NOT NULL,
    ForwardedTo    int NOT NULL,
    ForwardedAt    datetime NOT NULL DEFAULT GETDATE(),
    FOREIGN KEY (ForwardedBy)    REFERENCES Users(Id),
    FOREIGN KEY (OriginalTaskId) REFERENCES Tasks(Id) ON DELETE CASCADE,
    FOREIGN KEY (ForwardedTo)    REFERENCES Users(Id)
);

CREATE TABLE Notifications (
    Id      int IDENTITY(1,1) PRIMARY KEY,
    TaskId  int NOT NULL,
    UserId  int NOT NULL,
    Message varchar(max) NULL,
    IsRead  bit NOT NULL,
    SentAt  datetime NOT NULL DEFAULT GETDATE(),
    FOREIGN KEY (TaskId) REFERENCES Tasks(Id) ON DELETE CASCADE,
    FOREIGN KEY (UserId) REFERENCES Users(Id)
);

CREATE TABLE SnoozeLogs (
    Id        int IDENTITY(1,1) PRIMARY KEY,
    TaskId    int NOT NULL,
    UserId    int NOT NULL,
    SnoozedAt datetime NOT NULL DEFAULT GETDATE(),
    WakeAt    datetime NOT NULL,
    FOREIGN KEY (TaskId) REFERENCES Tasks(Id) ON DELETE CASCADE,
    FOREIGN KEY (UserId) REFERENCES Users(Id)
);

CREATE TABLE TaskResponses (
    Id          int IDENTITY(1,1) PRIMARY KEY,
    TaskId      int NOT NULL,
    UserId      int NOT NULL,
    Response    varchar(20) NOT NULL CHECK (Response IN ('Picked','Ignored')),
    RespondedAt datetime NOT NULL DEFAULT GETDATE(),
    FOREIGN KEY (TaskId) REFERENCES Tasks(Id) ON DELETE CASCADE,
    FOREIGN KEY (UserId) REFERENCES Users(Id),
    UNIQUE (TaskId, UserId)
);

CREATE TABLE TaskMentions (
    Id              int IDENTITY(1,1) PRIMARY KEY,
    TaskId          int NOT NULL,
    MentionedUserId int NOT NULL,
    MentionedBy     int NOT NULL,
    MentionedAt     datetime NOT NULL DEFAULT GETDATE(),
    FOREIGN KEY (TaskId)          REFERENCES Tasks(Id) ON DELETE CASCADE,
    FOREIGN KEY (MentionedUserId) REFERENCES Users(Id),
    FOREIGN KEY (MentionedBy)     REFERENCES Users(Id),
    UNIQUE (TaskId, MentionedUserId)
);

CREATE TABLE UserLocations (
    Id        int IDENTITY(1,1) PRIMARY KEY,
    UserId    int NOT NULL UNIQUE,
    Latitude  decimal(10,7) NOT NULL,
    Longitude decimal(10,7) NOT NULL,
    Accuracy  decimal(10,2) NULL,
    UpdatedAt datetime NOT NULL DEFAULT GETDATE(),
    FOREIGN KEY (UserId) REFERENCES Users(Id) ON DELETE CASCADE
);

CREATE TABLE PersonalContacts (
    Id            int IDENTITY(1,1) PRIMARY KEY,
    UserId        int NOT NULL,
    Name          varchar(150) NOT NULL,
    Phone         varchar(20) NOT NULL,
    AddedAt       datetime NOT NULL DEFAULT GETDATE(),
    ContactUserId int NULL,
    FOREIGN KEY (UserId)        REFERENCES Users(Id) ON DELETE CASCADE,
    FOREIGN KEY (ContactUserId) REFERENCES Users(Id)
);

CREATE TABLE ContactRequests (
    Id              int IDENTITY(1,1) PRIMARY KEY,
    LowerUserId     int NOT NULL,
    UpperUserId     int NOT NULL,
    SenderUserId    int NOT NULL,
    RecipientUserId int NOT NULL,
    SenderAlias     nvarchar(150) NULL,
    Status          nvarchar(16) NOT NULL
        CHECK (Status IN ('Pending','Accepted','Rejected','Cancelled','Removed')),
    Version         uniqueidentifier NOT NULL,
    CreatedAt       datetime2 NOT NULL,
    UpdatedAt       datetime2 NOT NULL,
    CHECK (LowerUserId < UpperUserId AND (
        (SenderUserId = LowerUserId AND RecipientUserId = UpperUserId) OR
        (SenderUserId = UpperUserId AND RecipientUserId = LowerUserId))),
    FOREIGN KEY (LowerUserId)     REFERENCES Users(Id),
    FOREIGN KEY (UpperUserId)     REFERENCES Users(Id),
    FOREIGN KEY (SenderUserId)    REFERENCES Users(Id),
    FOREIGN KEY (RecipientUserId) REFERENCES Users(Id)
);

CREATE TABLE TaskRequiredMembers (
    Id                 int IDENTITY(1,1) PRIMARY KEY,
    TaskId             int NOT NULL,
    UserId             int NOT NULL,
    HasArrived         bit NOT NULL DEFAULT 0,
    LeftLocation       bit NOT NULL DEFAULT 0,
    ArrivedAt          datetime NULL,
    LastLatitude       decimal(9,6) NULL,
    LastLongitude      decimal(9,6) NULL,
    LastAccuracyMeters float NULL,
    LastLocationAt     datetime NULL,
    LastDistanceMeters float NULL,
    FOREIGN KEY (TaskId) REFERENCES Tasks(Id) ON DELETE CASCADE,
    FOREIGN KEY (UserId) REFERENCES Users(Id)
);

CREATE TABLE TaskDemoTrips (
    TaskId          int PRIMARY KEY,
    IsRunning       bit NOT NULL DEFAULT 0,
    ArrivalNotified bit NOT NULL DEFAULT 0,
    StartedAt       datetime2 NOT NULL,
    CompletedAt     datetime2 NULL,
    FOREIGN KEY (TaskId) REFERENCES Tasks(Id) ON DELETE CASCADE
);

CREATE TABLE TaskDemoTripMembers (
    Id             int IDENTITY(1,1) PRIMARY KEY,
    TaskId         int NOT NULL,
    UserId         int NOT NULL,
    Latitude       decimal(10,7) NOT NULL,
    Longitude      decimal(10,7) NOT NULL,
    DistanceMeters float NOT NULL,
    HasArrived     bit NOT NULL,
    ArrivedAt      datetime2 NULL,
    UpdatedAt      datetime2 NOT NULL,
    IsRunning      bit NOT NULL DEFAULT 0,
    FOREIGN KEY (TaskId) REFERENCES TaskDemoTrips(TaskId) ON DELETE CASCADE,
    FOREIGN KEY (UserId) REFERENCES Users(Id)
);
GO

-- ========== INDEXES ==========

CREATE INDEX IX_ForwardedTasks_ForwardedBy    ON ForwardedTasks(ForwardedBy);
CREATE INDEX IX_ForwardedTasks_ForwardedTo    ON ForwardedTasks(ForwardedTo);
CREATE INDEX IX_ForwardedTasks_OriginalTaskId ON ForwardedTasks(OriginalTaskId);

CREATE INDEX IX_GroupMembers_GroupId ON GroupMembers(GroupId);
CREATE INDEX IX_GroupMembers_UserId  ON GroupMembers(UserId);
CREATE INDEX IX_GroupMembers_ExpiresAtUtc ON GroupMembers(ExpiresAtUtc) WHERE ExpiresAtUtc IS NOT NULL;

CREATE INDEX IX_GroupsUser_CreatedBy ON GroupsUser(CreatedBy);

CREATE INDEX IX_Notifications_TaskId ON Notifications(TaskId);
CREATE INDEX IX_Notifications_UserId ON Notifications(UserId);

CREATE INDEX IX_SnoozeLogs_TaskId ON SnoozeLogs(TaskId);
CREATE INDEX IX_SnoozeLogs_UserId ON SnoozeLogs(UserId);

CREATE INDEX IX_Tasks_AssignedTo     ON Tasks(AssignedTo);
CREATE INDEX IX_Tasks_CreatedBy      ON Tasks(CreatedBy);
CREATE INDEX IX_Tasks_GroupId        ON Tasks(GroupId);
CREATE INDEX IX_Tasks_IsGroupArrival ON Tasks(IsGroupArrival, GroupArrivalStatus);

CREATE UNIQUE INDEX UX_PersonalContacts_UserId_Phone ON PersonalContacts(UserId, Phone);
CREATE INDEX IX_PersonalContacts_ContactUserId ON PersonalContacts(ContactUserId);
CREATE UNIQUE INDEX IX_PersonalContacts_UserId_ContactUserId
    ON PersonalContacts(UserId, ContactUserId) WHERE ContactUserId IS NOT NULL;

CREATE UNIQUE INDEX IX_ContactRequests_LowerUserId_UpperUserId ON ContactRequests(LowerUserId, UpperUserId);
CREATE INDEX IX_ContactRequests_RecipientUserId_Status ON ContactRequests(RecipientUserId, Status);
CREATE INDEX IX_ContactRequests_SenderUserId_Status    ON ContactRequests(SenderUserId, Status);
CREATE INDEX IX_ContactRequests_UpperUserId            ON ContactRequests(UpperUserId);

CREATE UNIQUE INDEX UX_TaskRequiredMembers_Task_User ON TaskRequiredMembers(TaskId, UserId);
CREATE INDEX IX_TaskRequiredMembers_Task_Arrived ON TaskRequiredMembers(TaskId, HasArrived);
CREATE INDEX IX_TaskRequiredMembers_User         ON TaskRequiredMembers(UserId);

CREATE UNIQUE INDEX UX_TaskDemoTripMembers_Task_User ON TaskDemoTripMembers(TaskId, UserId);
CREATE INDEX IX_TaskDemoTripMembers_UserId           ON TaskDemoTripMembers(UserId);
GO

-- ========== TRIGGER ==========
-- Automatically refreshes Tasks.UpdatedAt whenever a task is updated.

CREATE TRIGGER trg_Tasks_UpdatedAt ON Tasks AFTER UPDATE AS
BEGIN
    SET NOCOUNT ON;
    IF UPDATE(UpdatedAt) RETURN;
    UPDATE t SET UpdatedAt = GETDATE()
    FROM Tasks t INNER JOIN inserted i ON i.Id = t.Id;
END;
GO

-- ========== CHECK ==========
-- Should list 16 tables.
SELECT name FROM sys.tables ORDER BY name;













SELECT COUNT(*) FROM Users;                 -- unchanged
SELECT * FROM __EFMigrationsHistory;        -- 0 rows












/* ============================================================================
   FIX_RECURRING_TASKS_DB.sql
   ----------------------------------------------------------------------------
   Purpose : Make an EXISTING TDLMS database (built from the .sql schema dump)
             compatible with the EF Core migration chain, then add everything
             the Recurring Tasks feature needs.

   Why     : The database already contains all tables, but __EFMigrationsHistory
             is empty, so `dotnet ef database update` tries to re-create the
             whole schema from InitialCreate and fails with
             "There is already an object named 'Users' in the database."

   Safety  : - Never deletes or renames a table, column, index or row.
             - Every statement checks the live schema first.
             - Safe to run more than once.
             - No transaction needed; if it stops halfway just run it again.

   Usage   : SSMS / Azure Data Studio
             1. Select YOUR database (e.g. "FYP TASKS") in the dropdown.
             2. Paste this whole file, press Execute (F5).
             3. Read the result grid at the very end -> expect all "OK".
             4. In the backend: dotnet ef database update
                (should say "No migrations were applied. The database is up to date.")
   ============================================================================ */

SET NOCOUNT ON;
SET XACT_ABORT OFF;
GO

/* -- Guard: never run against a system database ---------------------------- */
IF DB_NAME() IN (N'master', N'tempdb', N'model', N'msdb')
BEGIN
    RAISERROR (N'You are connected to a system database. Pick your FYPTASK database and run again.', 16, 1, DB_NAME());
    RETURN;
END
GO

/* ===
=========================================================================
   SECTION 0 - EF migration history table
   ============================================================================ */
IF OBJECT_ID(N'dbo.__EFMigrationsHistory', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.__EFMigrationsHistory (
        MigrationId    nvarchar(150) NOT NULL CONSTRAINT PK___EFMigrationsHistory PRIMARY KEY,
        ProductVersion nvarchar(32)  NOT NULL
    );
    PRINT 'Created __EFMigrationsHistory.';
END
GO

/* ============================================================================
   SECTION 1 - Make the existing schema match migrations 2..7
               (only adds what is genuinely missing)
   ============================================================================ */

/* ---- 1a. Geofence columns on Tasks (migration: AddTaskGeofenceFields) ---- */
IF COL_LENGTH(N'dbo.Tasks', N'GeofenceEnabled') IS NULL
    EXEC(N'ALTER TABLE dbo.Tasks ADD GeofenceEnabled bit NOT NULL CONSTRAINT DF_Tasks_GeofenceEnabled DEFAULT(1) WITH VALUES;');
IF COL_LENGTH(N'dbo.Tasks', N'GeofenceRadiusMeters') IS NULL
    EXEC(N'ALTER TABLE dbo.Tasks ADD GeofenceRadiusMeters int NOT NULL CONSTRAINT DF_Tasks_GeofenceRadiusMeters DEFAULT(200) WITH VALUES;');
IF COL_LENGTH(N'dbo.Tasks', N'Latitude') IS NULL
    EXEC(N'ALTER TABLE dbo.Tasks ADD Latitude decimal(10,7) NULL;');
IF COL_LENGTH(N'dbo.Tasks', N'Longitude') IS NULL
    EXEC(N'ALTER TABLE dbo.Tasks ADD Longitude decimal(10,7) NULL;');
GO

/* ---- 1b. Contact requests (migration: ContactRequests) ------------------- */
IF OBJECT_ID(N'dbo.PersonalContacts', N'U') IS NOT NULL
   AND COL_LENGTH(N'dbo.PersonalContacts', N'ContactUserId') IS NULL
    EXEC(N'ALTER TABLE dbo.PersonalContacts ADD ContactUserId int NULL;');
GO

IF OBJECT_ID(N'dbo.PersonalContacts', N'U') IS NOT NULL
   AND COL_LENGTH(N'dbo.PersonalContacts', N'ContactUserId') IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.PersonalContacts') AND name = N'IX_PersonalContacts_ContactUserId')
    EXEC(N'CREATE INDEX IX_PersonalContacts_ContactUserId ON dbo.PersonalContacts(ContactUserId);');
GO

IF OBJECT_ID(N'dbo.PersonalContacts', N'U') IS NOT NULL
   AND COL_LENGTH(N'dbo.PersonalContacts', N'ContactUserId') IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.PersonalContacts') AND name = N'IX_PersonalContacts_UserId_ContactUserId')
    EXEC(N'CREATE UNIQUE INDEX IX_PersonalContacts_UserId_ContactUserId ON dbo.PersonalContacts(UserId, ContactUserId) WHERE ContactUserId IS NOT NULL;');
GO

IF OBJECT_ID(N'dbo.PersonalContacts', N'U') IS NOT NULL
   AND COL_LENGTH(N'dbo.PersonalContacts', N'ContactUserId') IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM sys.foreign_keys WHERE name = N'FK_PersonalContacts_Users_ContactUserId')
    EXEC(N'ALTER TABLE dbo.PersonalContacts ADD CONSTRAINT FK_PersonalContacts_Users_ContactUserId FOREIGN KEY (ContactUserId) REFERENCES dbo.Users(Id);');
GO

IF OBJECT_ID(N'dbo.ContactRequests', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.ContactRequests (
        Id              int               NOT NULL IDENTITY(1,1),
        LowerUserId     int               NOT NULL,
        UpperUserId     int               NOT NULL,
        SenderUserId    int               NOT NULL,
        RecipientUserId int               NOT NULL,
        SenderAlias     nvarchar(150)     NULL,
        Status          nvarchar(16)      NOT NULL,
        [Version]       uniqueidentifier  NOT NULL,
        CreatedAt       datetime2         NOT NULL,
        UpdatedAt       datetime2         NOT NULL,
        CONSTRAINT PK_ContactRequests PRIMARY KEY (Id),
        CONSTRAINT CK_ContactRequests_Pair CHECK (
            [LowerUserId] < [UpperUserId] AND
            (([SenderUserId] = [LowerUserId] AND [RecipientUserId] = [UpperUserId]) OR
             ([SenderUserId] = [UpperUserId] AND [RecipientUserId] = [LowerUserId]))),
        CONSTRAINT CK_ContactRequests_Status CHECK ([Status] IN ('Pending','Accepted','Rejected','Cancelled','Removed')),
        CONSTRAINT FK_ContactRequests_Users_LowerUserId     FOREIGN KEY (LowerUserId)     REFERENCES dbo.Users(Id),
        CONSTRAINT FK_ContactRequests_Users_UpperUserId     FOREIGN KEY (UpperUserId)     REFERENCES dbo.Users(Id),
        CONSTRAINT FK_ContactRequests_Users_SenderUserId    FOREIGN KEY (SenderUserId)    REFERENCES dbo.Users(Id),
        CONSTRAINT FK_ContactRequests_Users_RecipientUserId FOREIGN KEY (RecipientUserId) REFERENCES dbo.Users(Id)
    );
    PRINT 'Created ContactRequests.';
END
GO

IF OBJECT_ID(N'dbo.ContactRequests', N'U') IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.ContactRequests') AND name = N'IX_ContactRequests_LowerUserId_UpperUserId')
    EXEC(N'CREATE UNIQUE INDEX IX_ContactRequests_LowerUserId_UpperUserId ON dbo.ContactRequests(LowerUserId, UpperUserId);');
IF OBJECT_ID(N'dbo.ContactRequests', N'U') IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.ContactRequests') AND name = N'IX_ContactRequests_RecipientUserId_Status')
    EXEC(N'CREATE INDEX IX_ContactRequests_RecipientUserId_Status ON dbo.ContactRequests(RecipientUserId, Status);');
IF OBJECT_ID(N'dbo.ContactRequests', N'U') IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.ContactRequests') AND name = N'IX_ContactRequests_SenderUserId_Status')
    EXEC(N'CREATE INDEX IX_ContactRequests_SenderUserId_Status ON dbo.ContactRequests(SenderUserId, Status);');
IF OBJECT_ID(N'dbo.ContactRequests', N'U') IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.ContactRequests') AND name = N'IX_ContactRequests_UpperUserId')
    EXEC(N'CREATE INDEX IX_ContactRequests_UpperUserId ON dbo.ContactRequests(UpperUserId);');
GO

/* ---- 1c. Group arrival + demo trip (migration: AddGroupArrivalAndDemoTrip) */
IF COL_LENGTH(N'dbo.Tasks', N'IsGroupArrival') IS NULL
    EXEC(N'ALTER TABLE dbo.Tasks ADD IsGroupArrival bit NOT NULL CONSTRAINT DF_Tasks_IsGroupArrival DEFAULT(0) WITH VALUES;');
IF COL_LENGTH(N'dbo.Tasks', N'GroupArrivalStatus') IS NULL
    EXEC(N'ALTER TABLE dbo.Tasks ADD GroupArrivalStatus nvarchar(30) NULL;');
IF COL_LENGTH(N'dbo.Tasks', N'DestinationName') IS NULL
    EXEC(N'ALTER TABLE dbo.Tasks ADD DestinationName nvarchar(300) NULL;');
IF COL_LENGTH(N'dbo.Tasks', N'DestinationAddress') IS NULL
    EXEC(N'ALTER TABLE dbo.Tasks ADD DestinationAddress nvarchar(500) NULL;');
IF COL_LENGTH(N'dbo.Tasks', N'ArrivalNotified') IS NULL
    EXEC(N'ALTER TABLE dbo.Tasks ADD ArrivalNotified bit NOT NULL CONSTRAINT DF_Tasks_ArrivalNotified DEFAULT(0) WITH VALUES;');
IF COL_LENGTH(N'dbo.Tasks', N'ArrivalNotifiedAt') IS NULL
    EXEC(N'ALTER TABLE dbo.Tasks ADD ArrivalNotifiedAt datetime2 NULL;');
GO

IF OBJECT_ID(N'dbo.TaskRequiredMembers', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.TaskRequiredMembers (
        Id                 int            NOT NULL IDENTITY(1,1) CONSTRAINT PK_TaskRequiredMembers PRIMARY KEY,
        TaskId             int            NOT NULL,
        UserId             int            NOT NULL,
        HasArrived         bit            NOT NULL CONSTRAINT DF_TaskRequiredMembers_HasArrived DEFAULT(0),
        LeftLocation       bit            NOT NULL CONSTRAINT DF_TaskRequiredMembers_LeftLocation DEFAULT(0),
        ArrivedAt          datetime       NULL,
        LastLatitude       decimal(9,6)   NULL,
        LastLongitude      decimal(9,6)   NULL,
        LastAccuracyMeters float          NULL,
        LastLocationAt     datetime       NULL,
        LastDistanceMeters float          NULL,
        CONSTRAINT FK_TaskRequiredMembers_Task FOREIGN KEY (TaskId) REFERENCES dbo.Tasks(Id) ON DELETE CASCADE,
        CONSTRAINT FK_TaskRequiredMembers_User FOREIGN KEY (UserId) REFERENCES dbo.Users(Id)
    );
    PRINT 'Created TaskRequiredMembers.';
END
GO

IF OBJECT_ID(N'dbo.TaskRequiredMembers', N'U') IS NOT NULL
   AND COL_LENGTH(N'dbo.TaskRequiredMembers', N'LeftLocation') IS NULL
    EXEC(N'ALTER TABLE dbo.TaskRequiredMembers ADD LeftLocation bit NOT NULL CONSTRAINT DF_TaskRequiredMembers_LeftLocation DEFAULT(0) WITH VALUES;');
GO

IF OBJECT_ID(N'dbo.TaskRequiredMembers', N'U') IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.TaskRequiredMembers') AND name = N'UX_TaskRequiredMembers_Task_User')
    EXEC(N'CREATE UNIQUE INDEX UX_TaskRequiredMembers_Task_User ON dbo.TaskRequiredMembers(TaskId, UserId);');
IF OBJECT_ID(N'dbo.TaskRequiredMembers', N'U') IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.TaskRequiredMembers') AND name = N'IX_TaskRequiredMembers_Task_Arrived')
    EXEC(N'CREATE INDEX IX_TaskRequiredMembers_Task_Arrived ON dbo.TaskRequiredMembers(TaskId, HasArrived);');
IF OBJECT_ID(N'dbo.TaskRequiredMembers', N'U') IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.TaskRequiredMembers') AND name = N'IX_TaskRequiredMembers_User')
    EXEC(N'CREATE INDEX IX_TaskRequiredMembers_User ON dbo.TaskRequiredMembers(UserId);');
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.Tasks') AND name = N'IX_Tasks_IsGroupArrival')
    EXEC(N'CREATE INDEX IX_Tasks_IsGroupArrival ON dbo.Tasks(IsGroupArrival, GroupArrivalStatus);');
GO

IF OBJECT_ID(N'dbo.TaskDemoTrips', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.TaskDemoTrips (
        TaskId         int       NOT NULL CONSTRAINT PK_TaskDemoTrips PRIMARY KEY,
        IsRunning      bit       NOT NULL CONSTRAINT DF_TaskDemoTrips_IsRunning DEFAULT(0),
        ArrivalNotified bit      NOT NULL CONSTRAINT DF_TaskDemoTrips_ArrivalNotified DEFAULT(0),
        StartedAt      datetime2 NOT NULL,
        CompletedAt    datetime2 NULL,
        CONSTRAINT FK_TaskDemoTrips_Task FOREIGN KEY (TaskId) REFERENCES dbo.Tasks(Id) ON DELETE CASCADE
    );
    PRINT 'Created TaskDemoTrips.';
END
GO

IF OBJECT_ID(N'dbo.TaskDemoTripMembers', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.TaskDemoTripMembers (
        Id             int            NOT NULL IDENTITY(1,1) CONSTRAINT PK_TaskDemoTripMembers PRIMARY KEY,
        TaskId         int            NOT NULL,
        UserId         int            NOT NULL,
        Latitude       decimal(10,7)  NOT NULL,
        Longitude      decimal(10,7)  NOT NULL,
        DistanceMeters float          NOT NULL,
        HasArrived     bit            NOT NULL,
        ArrivedAt      datetime2      NULL,
        UpdatedAt      datetime2      NOT NULL,
        CONSTRAINT FK_TaskDemoTripMembers_Trip FOREIGN KEY (TaskId) REFERENCES dbo.TaskDemoTrips(TaskId) ON DELETE CASCADE,
        CONSTRAINT FK_TaskDemoTripMembers_User FOREIGN KEY (UserId) REFERENCES dbo.Users(Id)
    );
    EXEC(N'CREATE UNIQUE INDEX UX_TaskDemoTripMembers_Task_User ON dbo.TaskDemoTripMembers(TaskId, UserId);');
    PRINT 'Created TaskDemoTripMembers.';
END
GO

/* ---- 1d. AlignCurrentModel + AddPerMemberDemoTripState ------------------- */
IF COL_LENGTH(N'dbo.GroupMembers', N'AddedBy') IS NULL
    EXEC(N'ALTER TABLE dbo.GroupMembers ADD AddedBy int NULL;');
IF COL_LENGTH(N'dbo.GroupMembers', N'ExpiresAtUtc') IS NULL
    EXEC(N'ALTER TABLE dbo.GroupMembers ADD ExpiresAtUtc datetime NULL;');
IF COL_LENGTH(N'dbo.GroupMembers', N'IsTemporary') IS NULL
    EXEC(N'ALTER TABLE dbo.GroupMembers ADD IsTemporary bit NOT NULL CONSTRAINT DF_GroupMembers_IsTemporary DEFAULT(0) WITH VALUES;');
GO

IF OBJECT_ID(N'dbo.GroupMembers', N'U') IS NOT NULL
   AND COL_LENGTH(N'dbo.GroupMembers', N'ExpiresAtUtc') IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.GroupMembers') AND name = N'IX_GroupMembers_ExpiresAtUtc')
    EXEC(N'CREATE INDEX IX_GroupMembers_ExpiresAtUtc ON dbo.GroupMembers(ExpiresAtUtc) WHERE ExpiresAtUtc IS NOT NULL;');
GO

IF OBJECT_ID(N'dbo.TaskDemoTripMembers', N'U') IS NOT NULL
   AND COL_LENGTH(N'dbo.TaskDemoTripMembers', N'IsRunning') IS NULL
    EXEC(N'ALTER TABLE dbo.TaskDemoTripMembers ADD IsRunning bit NOT NULL CONSTRAINT DF_TaskDemoTripMembers_IsRunning DEFAULT(0) WITH VALUES;');
GO

IF OBJECT_ID(N'dbo.TaskDemoTripMembers', N'U') IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.TaskDemoTripMembers') AND name = N'IX_TaskDemoTripMembers_UserId')
    EXEC(N'CREATE INDEX IX_TaskDemoTripMembers_UserId ON dbo.TaskDemoTripMembers(UserId);');
GO

/* ============================================================================
   SECTION 2 - Record migrations 1..7 as applied (baseline)
               Does NOT touch any table or row.
   ============================================================================ */
;WITH BaselineMigration AS (
    SELECT * FROM (VALUES
        (N'20260824121739_InitialCreate'),
        (N'20261010120000_AddTaskGeofenceFields'),
        (N'20261101093258_ContactRequests'),
        (N'20261214120000_AddGroupArrivalAndDemoTrip'),
        (N'20261214130000_EnsureTaskRequiredMemberLeftLocation'),
        (N'20261214140000_AlignCurrentModel'),
        (N'20261214150000_AddPerMemberDemoTripState')
    ) AS v(MigrationId)
)
INSERT INTO dbo.__EFMigrationsHistory (MigrationId, ProductVersion)
SELECT b.MigrationId, N'9.0.18'
FROM BaselineMigration b
WHERE NOT EXISTS (SELECT 1 FROM dbo.__EFMigrationsHistory h WHERE h.MigrationId = b.MigrationId);
PRINT 'Baselined earlier migrations.';
GO

/* ============================================================================
   SECTION 3 - Recurring Tasks objects (migration: 20261220064220_AddTaskRecurrence)
   ============================================================================ */

/* 3a. New nullable columns on the existing Tasks table */
IF COL_LENGTH(N'dbo.Tasks', N'RecurrenceSeriesId') IS NULL
    EXEC(N'ALTER TABLE dbo.Tasks ADD RecurrenceSeriesId int NULL;');
IF COL_LENGTH(N'dbo.Tasks', N'OccurrenceDate') IS NULL
    EXEC(N'ALTER TABLE dbo.Tasks ADD OccurrenceDate date NULL;');
GO

/* 3b. Recurrence series table */
IF OBJECT_ID(N'dbo.TaskRecurrences', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.TaskRecurrences (
        Id                   int            NOT NULL IDENTITY(1,1),
        RecurrenceType       varchar(20)    NOT NULL,
        DaysOfWeek           varchar(20)    NULL,
        DayOfMonth           int            NULL,
        StartDate            date           NOT NULL,
        NextOccurrenceDate   date           NULL,
        DueTime              time(7)        NULL,
        IsTimeBased          bit            NOT NULL CONSTRAINT DF_TaskRecurrences_IsTimeBased      DEFAULT(1),
        IsActive             bit            NOT NULL CONSTRAINT DF_TaskRecurrences_IsActive         DEFAULT(1),
        GroupId              int            NULL,
        AssignedTo           int            NULL,
        CreatedBy            int            NOT NULL,
        Title                varchar(300)   NOT NULL,
        [Description]        varchar(max)   NULL,
        Latitude             decimal(10,7)  NULL,
        Longitude            decimal(10,7)  NULL,
        GeofenceRadiusMeters int            NOT NULL CONSTRAINT DF_TaskRecurrences_GeofenceRadius   DEFAULT(200),
        GeofenceEnabled      bit            NOT NULL CONSTRAINT DF_TaskRecurrences_GeofenceEnabled  DEFAULT(1),
        CreatedAt            datetime       NOT NULL CONSTRAINT DF_TaskRecurrences_CreatedAt        DEFAULT(GETDATE()),
        UpdatedAt            datetime       NOT NULL CONSTRAINT DF_TaskRecurrences_UpdatedAt        DEFAULT(GETDATE()),
        StoppedAt            datetime       NULL,
        StoppedBy            int            NULL,
        CONSTRAINT PK_TaskRecurrences PRIMARY KEY (Id),
        CONSTRAINT FK_TaskRecurrences_CreatedBy FOREIGN KEY (CreatedBy) REFERENCES dbo.Users(Id),
        CONSTRAINT FK_TaskRecurrences_Group     FOREIGN KEY (GroupId)   REFERENCES dbo.GroupsUser(Id) ON DELETE SET NULL
    );
    PRINT 'Created TaskRecurrences.';
END
GO

/* 3c. Indexes (created through dynamic SQL: the columns may be brand new) */
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.Tasks') AND name = N'IX_Tasks_RecurrenceSeriesId')
    EXEC(N'CREATE INDEX IX_Tasks_RecurrenceSeriesId ON dbo.Tasks(RecurrenceSeriesId);');

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.Tasks') AND name = N'UX_Tasks_Recurrence_Occurrence')
    EXEC(N'CREATE UNIQUE INDEX UX_Tasks_Recurrence_Occurrence ON dbo.Tasks(RecurrenceSeriesId, OccurrenceDate) WHERE RecurrenceSeriesId IS NOT NULL AND OccurrenceDate IS NOT NULL;');

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.TaskRecurrences') AND name = N'IX_TaskRecurrences_Group_Active')
    EXEC(N'CREATE INDEX IX_TaskRecurrences_Group_Active ON dbo.TaskRecurrences(GroupId, IsActive);');

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.TaskRecurrences') AND name = N'IX_TaskRecurrences_Owner')
    EXEC(N'CREATE INDEX IX_TaskRecurrences_Owner ON dbo.TaskRecurrences(CreatedBy, AssignedTo);');
GO

/* 3d. Link Tasks.RecurrenceSeriesId -> TaskRecurrences.Id */
IF NOT EXISTS (SELECT 1 FROM sys.foreign_keys WHERE name = N'FK_Tasks_RecurrenceSeries')
    EXEC(N'ALTER TABLE dbo.Tasks ADD CONSTRAINT FK_Tasks_RecurrenceSeries FOREIGN KEY (RecurrenceSeriesId) REFERENCES dbo.TaskRecurrences(Id) ON DELETE SET NULL;');
GO

/* ============================================================================
   SECTION 4 - Record the Recurring Tasks migration as applied
   ============================================================================ */
IF NOT EXISTS (SELECT 1 FROM dbo.__EFMigrationsHistory WHERE MigrationId = N'20261220064220_AddTaskRecurrence')
    INSERT INTO dbo.__EFMigrationsHistory (MigrationId, ProductVersion)
    VALUES (N'20261220064220_AddTaskRecurrence', N'9.0.18');
GO

/* ============================================================================
   SECTION 5 - Verification
   ============================================================================ */
PRINT '--- Migration history ---------------------------------------------';
SELECT MigrationId, ProductVersion FROM dbo.__EFMigrationsHistory ORDER BY MigrationId;

PRINT '--- Schema check (every row must say OK) -------------------------';
SELECT * FROM (
    SELECT 1 AS Seq, 'Table Users'               AS Object, CASE WHEN OBJECT_ID(N'dbo.Users',N'U')               IS NOT NULL THEN 'OK' ELSE 'MISSING' END AS State
    UNION ALL SELECT  2, 'Table Tasks',                       CASE WHEN OBJECT_ID(N'dbo.Tasks',N'U')               IS NOT NULL THEN 'OK' ELSE 'MISSING' END
    UNION ALL SELECT  3, 'Table GroupsUser',                  CASE WHEN OBJECT_ID(N'dbo.GroupsUser',N'U')          IS NOT NULL THEN 'OK' ELSE 'MISSING' END
    UNION ALL SELECT  4, 'Table GroupMembers',                CASE WHEN OBJECT_ID(N'dbo.GroupMembers',N'U')        IS NOT NULL THEN 'OK' ELSE 'MISSING' END
    UNION ALL SELECT  5, 'Table Notifications',               CASE WHEN OBJECT_ID(N'dbo.Notifications',N'U')       IS NOT NULL THEN 'OK' ELSE 'MISSING' END
    UNION ALL SELECT  6, 'Table ContactRequests',             CASE WHEN OBJECT_ID(N'dbo.ContactRequests',N'U')     IS NOT NULL THEN 'OK' ELSE 'MISSING' END
    UNION ALL SELECT  7, 'Table TaskRequiredMembers',          CASE WHEN OBJECT_ID(N'dbo.TaskRequiredMembers',N'U') IS NOT NULL THEN 'OK' ELSE 'MISSING' END
    UNION ALL SELECT  8, 'Table TaskDemoTrips',                CASE WHEN OBJECT_ID(N'dbo.TaskDemoTrips',N'U')       IS NOT NULL THEN 'OK' ELSE 'MISSING' END
    UNION ALL SELECT  9, 'Table TaskDemoTripMembers',          CASE WHEN OBJECT_ID(N'dbo.TaskDemoTripMembers',N'U') IS NOT NULL THEN 'OK' ELSE 'MISSING' END
    UNION ALL SELECT 10, 'Table TaskRecurrences',              CASE WHEN OBJECT_ID(N'dbo.TaskRecurrences',N'U')     IS NOT NULL THEN 'OK' ELSE 'MISSING' END
    UNION ALL SELECT 11, 'Tasks.GeofenceEnabled',              CASE WHEN COL_LENGTH(N'dbo.Tasks',N'GeofenceEnabled')          IS NOT NULL THEN 'OK' ELSE 'MISSING' END
    UNION ALL SELECT 12, 'Tasks.IsGroupArrival',               CASE WHEN COL_LENGTH(N'dbo.Tasks',N'IsGroupArrival')           IS NOT NULL THEN 'OK' ELSE 'MISSING' END
    UNION ALL SELECT 13, 'Tasks.RecurrenceSeriesId',           CASE WHEN COL_LENGTH(N'dbo.Tasks',N'RecurrenceSeriesId')       IS NOT NULL THEN 'OK' ELSE 'MISSING' END
    UNION ALL SELECT 14, 'Tasks.OccurrenceDate',               CASE WHEN COL_LENGTH(N'dbo.Tasks',N'OccurrenceDate')           IS NOT NULL THEN 'OK' ELSE 'MISSING' END
    UNION ALL SELECT 15, 'GroupMembers.IsTemporary',           CASE WHEN COL_LENGTH(N'dbo.GroupMembers',N'IsTemporary')       IS NOT NULL THEN 'OK' ELSE 'MISSING' END
    UNION ALL SELECT 16, 'GroupMembers.ExpiresAtUtc',          CASE WHEN COL_LENGTH(N'dbo.GroupMembers',N'ExpiresAtUtc')      IS NOT NULL THEN 'OK' ELSE 'MISSING' END
    UNION ALL SELECT 17, 'PersonalContacts.ContactUserId',     CASE WHEN COL_LENGTH(N'dbo.PersonalContacts',N'ContactUserId') IS NOT NULL THEN 'OK' ELSE 'MISSING' END
    UNION ALL SELECT 18, 'TaskDemoTripMembers.IsRunning',      CASE WHEN COL_LENGTH(N'dbo.TaskDemoTripMembers',N'IsRunning')  IS NOT NULL THEN 'OK' ELSE 'MISSING' END
    UNION ALL SELECT 19, 'TaskRequiredMembers.LeftLocation',   CASE WHEN COL_LENGTH(N'dbo.TaskRequiredMembers',N'LeftLocation') IS NOT NULL THEN 'OK' ELSE 'MISSING' END
    UNION ALL SELECT 20, 'Index UX_Tasks_Recurrence_Occurrence', CASE WHEN EXISTS (SELECT 1 FROM sys.indexes WHERE object_id=OBJECT_ID(N'dbo.Tasks') AND name=N'UX_Tasks_Recurrence_Occurrence') THEN 'OK' ELSE 'MISSING' END
    UNION ALL SELECT 21, 'FK FK_Tasks_RecurrenceSeries',       CASE WHEN EXISTS (SELECT 1 FROM sys.foreign_keys WHERE name=N'FK_Tasks_RecurrenceSeries') THEN 'OK' ELSE 'MISSING' END
) x ORDER BY Seq;

PRINT '--- Row counts (your data must be unchanged) ---------------------';
SELECT 'Users'               AS TableName, COUNT(*) AS Rows FROM dbo.Users
UNION ALL SELECT 'Tasks',                COUNT(*) FROM dbo.Tasks
UNION ALL SELECT 'GroupsUser',           COUNT(*) FROM dbo.GroupsUser
UNION ALL SELECT 'GroupMembers',         COUNT(*) FROM dbo.GroupMembers
UNION ALL SELECT 'TaskRecurrences',      COUNT(*) FROM dbo.TaskRecurrences;
GO







SELECT DB_NAME() AS Db,
       (SELECT COUNT(*) FROM __EFMigrationsHistory)                AS MigrationRows,
       (SELECT COUNT(*) FROM __EFMigrationsHistory
        WHERE MigrationId LIKE '%AddTaskRecurrence')                AS HasRecurrenceMigration,
       CASE WHEN OBJECT_ID('dbo.TaskRecurrences','U') IS NULL
            THEN 'MISSING' ELSE 'OK' END                            AS RecurrenceTable;





            SET IDENTITY_INSERT Users ON;

INSERT INTO Users (Id, FirstName, LastName, Email, PhoneNumber, Password, CreatedAt, IsActive, LastLatitude, LastLongitude, LastLocationUpdatedAt)
VALUES
(1,  'MAnnan',   'Rana',   'abc@gmail.com',      '0333322344',  '123', '2026-08-06 14:17:45', 1, 33.6066465, 73.108458,      '2026-12-16 22:09:37'),
(18, 'Muhammad', 'Mazhar', 'mazhar@gmail.com',   '03334396278', '123', '2026-09-27 16:38:09', 1, 33.6435032, 73.079105,      '2026-12-16 14:40:54'),
(19, 'Wasiq',    'Rana',   'wasiq@gmail.com',    '03160516963', '123', '2026-09-27 16:39:01', 1, 33.6068150, 73.108563333,   '2026-12-16 22:19:52'),
(20, 'MAMA',     'G',      'mama@gmail.com',     '0331441140',  '123', '2026-11-28 16:41:39', 1, 33.6434909, 73.079112,      '2026-12-16 12:39:08'),
(21, 'Mesam',    'Abbas',  'mesam123@gmail.com', '03331111111', '123', '2026-12-01 15:11:20', 1, NULL,       NULL,            NULL);

SET IDENTITY_INSERT Users OFF;

SELECT * FROM Users;

USE TodoSmartAlerts;
GO

ALTER TABLE Users ADD LastLatitude decimal(10,7) NULL;
ALTER TABLE Users ADD LastLongitude decimal(10,7) NULL;
ALTER TABLE Users ADD LastLocationUpdatedAt datetime NULL;
GO

SET IDENTITY_INSERT Users ON;

INSERT INTO Users (Id, FirstName, LastName, Email, PhoneNumber, Password, CreatedAt, IsActive, LastLatitude, LastLongitude, LastLocationUpdatedAt)
VALUES
(1,  'MAnnan',   'Rana',   'abc@gmail.com',      '0333322344',  '123', '2026-08-06 14:17:45', 1, 33.6066465, 73.108458,    '2026-12-16 22:09:37'),
(18, 'Muhammad', 'Mazhar', 'mazhar@gmail.com',   '03334396278', '123', '2026-09-27 16:38:09', 1, 33.6435032, 73.079105,    '2026-12-16 14:40:54'),
(19, 'Wasiq',    'Rana',   'wasiq@gmail.com',    '03160516963', '123', '2026-09-27 16:39:01', 1, 33.6068150, 73.1085633,   '2026-12-16 22:19:52'),
(20, 'MAMA',     'G',      'mama@gmail.com',     '0331441140',  '123', '2026-11-28 16:41:39', 1, 33.6434909, 73.079112,    '2026-12-16 12:39:08'),
(21, 'Mesam',    'Abbas',  'mesam123@gmail.com', '03331111111', '123', '2026-12-01 15:11:20', 1, NULL,       NULL,          NULL);

SET IDENTITY_INSERT Users OFF;
GO

SELECT * FROM Users;

SET IDENTITY_INSERT GroupMembers ON;

INSERT INTO GroupMembers (Id, GroupId, UserId, Name, Phone, Role, AddedAt, IsTemporary, AddedBy, ExpiresAtUtc)
VALUES
(29, 22, 1,    'Mannan Rana',     '0333322344',  'Admin',  '2026-09-27 17:01:39.547', 0, NULL, NULL),
(30, 23, 19,   'Wasiq Rana',      '03160516963', 'Member', '2026-09-27 17:01:39.547', 0, NULL, NULL),
(31, 22, 18,   'Muhammad Mazhar', '03334396278', 'Admin',  '2026-09-27 17:01:39.547', 0, NULL, NULL),
(32, 23, 19,   'Wasiq Rana',      '03160516963', 'Member', '2026-09-27 17:01:39.547', 0, NULL, NULL),
(33, 24, 1,    NULL,              NULL,          'Admin',  '2026-09-27 17:31:03.530', 0, NULL, NULL),
(34, 24, 19,   NULL,              NULL,          'Member', '2026-09-27 17:31:03.620', 0, NULL, NULL),
(35, 24, 18,   NULL,              NULL,          'Member', '2026-09-27 17:31:03.623', 0, NULL, NULL),
(36, 25, 1,    NULL,              NULL,          'Admin',  '2026-10-10 21:59:28.193', 0, NULL, NULL),
(37, 25, 19,   NULL,              NULL,          'Member', '2026-10-10 21:59:28.490', 0, NULL, NULL),
(38, 24, 20,   'MAMA G',          '03314411140', 'Member', '2026-11-28 16:48:40.537', 0, NULL, NULL),
(45, 28, 19,   NULL,              NULL,          'Admin',  '2026-11-28 20:49:42.173', 0, NULL, NULL),
(46, 28, 1,    NULL,              NULL,          'Member', '2026-11-28 20:49:42.190', 0, NULL, NULL),
(47, 28, 20,   'MAMA G',          '03314411140', 'Member', '2026-11-28 20:49:42.193', 0, NULL, NULL),
(48, 29, 1,    NULL,              NULL,          'Admin',  '2026-12-01 14:33:28.823', 0, NULL, NULL),
(49, 29, 20,   'Mama G',          '03314411140', 'Member', '2026-12-01 14:33:28.833', 0, NULL, NULL),
(50, 30, 1,    NULL,              NULL,          'Admin',  '2026-12-01 15:13:07.627', 0, NULL, NULL),
(51, 30, 21,   'Mesam Abbas',     '03331111111', 'Member', '2026-12-01 15:13:07.630', 0, NULL, NULL),
(52, 30, 18,   'Baba',            '03334396278', 'Member', '2026-12-01 15:14:02.430', 0, NULL, NULL),
(53, 22, 1,    'Mannan Rana',     '0333322344',  'Admin',  '2026-12-06 14:51:31.010', 0, NULL, NULL),
(54, 23, 19,   'Wasiq Rana',      '03160516963', 'Member', '2026-12-06 14:51:31.010', 0, NULL, NULL),
(55, 22, 18,   'Muhammad Mazhar', '03334396278', 'Admin',  '2026-12-06 14:51:31.010', 0, NULL, NULL),
(56, 23, 19,   'Wasiq Rana',      '03160516963', 'Member', '2026-12-06 14:51:31.010', 0, NULL, NULL),
(57, 22, NULL, 'Bhna',            '03332561781', 'Member', '2026-12-06 17:10:26.843', 0, NULL, NULL),
(58, 37, 1,    NULL,              NULL,          'Admin',  '2026-12-06 18:40:18.847', 0, 1,    NULL),
(59, 37, 18,   NULL,              NULL,          'Member', '2026-12-06 18:40:18.853', 0, 1,    NULL),
(60, 37, 19,   NULL,              NULL,          'Member', '2026-12-06 18:40:18.857', 0, 1,    NULL);

SET IDENTITY_INSERT GroupMembers OFF;

SELECT * FROM GroupMembers;







SET IDENTITY_INSERT GroupsUser ON;

INSERT INTO GroupsUser (Id, Name, CreatedBy, CreatedAt)
VALUES
(22, 'Family Group', 1,  '2026-09-27 17:00:59.637'),
(23, 'Office Team',  18, '2026-09-27 17:00:59.637'),
(24, 'Family',       1,  '2026-09-27 17:31:03.430'),
(25, 'BROTHER''S',   1,  '2026-10-10 21:59:27.783'),
(28, 'happy',        19, '2026-11-28 20:49:42.143'),
(29, 'Mama',         1,  '2026-12-01 14:33:28.777'),
(30, 'Brother''s',   1,  '2026-12-01 15:13:07.610'),
(31, 'Family Group', 1,  '2026-12-06 14:51:30.980'),
(32, 'Office Team',  18, '2026-12-06 14:51:30.980'),
(37, 'Family',       1,  '2026-12-06 18:40:18.833');

SET IDENTITY_INSERT GroupsUser OFF;
GO

SELECT * FROM GroupsUser;



SET IDENTITY_INSERT Tasks ON;

INSERT INTO Tasks (Id, Title, Description, IsTimeBased, DueDate, DueTime, GroupId, CreatedBy, AssignedTo, Status, CreatedAt, UpdatedAt, Latitude, Longitude, GeofenceRadiusMeters, GeofenceEnabled, IsGroupArrival, DestinationName, DestinationAddress, GroupArrivalStatus, ArrivalNotified, ArrivalNotifiedAt)
VALUES
(42, 'Buy Groceries', 'Milk, eggs, bread', 1, '2026-09-28', '18:00:00', 22, 1, 19, 'Pending', '2026-09-27 17:04:28.913', '2026-09-27 17:04:28.913', 33.6844000, 73.0479000, 200, 1, 0, NULL, NULL, NULL, 0, NULL),
(43, 'Team Meeting', 'Discuss sprint planning', 1, '2026-09-29', '10:30:00', 23, 18, 19, 'Pending', '2026-09-27 17:04:28.913', '2026-09-27 17:04:28.913', NULL, NULL, 200, 0, 0, NULL, NULL, NULL, 0, NULL),
(44, 'Pick up Package', 'Collect parcel from office', 0, NULL, NULL, NULL, 19, NULL, 'Pending', '2026-09-27 17:04:28.913', '2026-09-27 17:04:28.913', 33.6938000, 73.0651000, 150, 1, 0, NULL, NULL, NULL, 0, NULL),
(45, 'Design PPT for Monday meeting', 'Committee will check work', 1, '2026-09-28', '10:50:00', 24, 1, NULL, 'Pending', '2026-09-27 17:32:47.430', '2026-09-27 17:32:47.430', NULL, NULL, 200, 1, 0, NULL, NULL, NULL, 0, NULL),
(46, 'Pick the car from workshop', 'Car is ready', 1, '2026-09-27', '20:33:00', 24, 18, 1, 'Pending', '2026-09-27 17:33:51.047', '2026-09-27 17:40:40.050', NULL, NULL, 200, 1, 0, NULL, NULL, NULL, 0, NULL),
(47, 'Design the PPT for Monday Meeting', 'Committee check the screens', 1, '2026-09-28', '10:50:00', NULL, 1, NULL, 'Done', '2026-09-27 17:37:03.183', '2026-10-10 19:22:17.063', NULL, NULL, 200, 1, 0, NULL, NULL, NULL, 0, NULL),
(48, 'Buy yougrt', 'Yogurt is ended in home', 0, '2026-09-27', NULL, NULL, 1, NULL, 'Done', '2026-09-27 17:37:44.687', '2026-10-10 19:41:21.027', NULL, NULL, 200, 1, 0, NULL, NULL, NULL, 0, NULL),
(49, 'Buy Mama''s Medicine', 'Medicine is ended', 0, NULL, NULL, NULL, 1, NULL, 'Done', '2026-09-27 17:38:27.280', '2026-10-10 22:48:06.593', 33.6764866, 73.0152655, 200, 1, 0, NULL, NULL, NULL, 0, NULL),
(50, 'Schedule Annual HVAC Service', 'Call local technician to book a seasonal inspection and replace air filters before winter.', 1, '2026-09-28', '19:46:00', NULL, 1, NULL, 'Done', '2026-09-27 17:48:33.790', '2026-12-04 00:26:01.693', NULL, NULL, 200, 1, 0, NULL, NULL, NULL, 0, NULL),
(51, 'Fix Screen UI', 'For Final Demo', 0, '2026-10-17', NULL, NULL, 1, NULL, 'Pending', '2026-10-10 19:02:06.497', '2026-10-10 19:02:06.497', 33.6699018, 72.9195213, 200, 1, 0, NULL, NULL, NULL, 0, NULL),
(52, 'Understand the traffic Rule', 'To pass driving licensce test', 1, '2026-10-16', '22:45:00', NULL, 1, NULL, 'Done', '2026-10-10 19:07:29.413', '2026-10-12 11:17:51.673', 33.6647347, 73.0844224, 200, 1, 0, NULL, NULL, NULL, 0, NULL),
(53, 'go to market', 'purchase milk,bread,butter and eggs', 0, '2026-10-11', NULL, NULL, 1, NULL, 'Pending', '2026-10-10 19:44:49.607', '2026-10-10 19:44:49.607', NULL, NULL, 200, 1, 0, NULL, NULL, NULL, 0, NULL),
(54, 'Demo', 'Check the implementation', 1, '2026-10-12', '11:30:00', NULL, 1, NULL, 'Done', '2026-10-12 11:17:35.837', '2026-10-12 11:18:48.693', NULL, NULL, 200, 1, 0, NULL, NULL, NULL, 0, NULL),
(55, 'Fyp demo', 'Fyp', 1, '2026-10-12', '12:11:00', 24, 1, 1, 'Done', '2026-10-12 12:12:51.200', '2026-12-04 00:25:05.917', 33.6435783, 73.0790333, 200, 1, 0, NULL, NULL, NULL, 0, NULL),
(56, 'Meeting', 'Check implemented screens', 1, '2026-11-02', '11:45:00', NULL, 1, NULL, 'Pending', '2026-11-01 22:39:45.413', '2026-11-01 22:39:45.413', NULL, NULL, 200, 0, 0, NULL, NULL, NULL, 0, NULL),
(57, 'Pick medicine from Dwatson', 'Fathers medicine has ended', 1, '2026-11-01', '23:30:00', 24, 1, 1, 'Pending', '2026-11-01 23:11:10.873', '2026-12-07 11:42:05.580', 33.5968292, 73.0469620, 200, 1, 0, NULL, NULL, NULL, 0, NULL),
(58, 'pick sis from uni', 'i m busy today', 0, '2026-11-02', NULL, 24, 18, 1, 'Done', '2026-11-01 23:34:59.797', '2026-11-01 23:41:04.460', NULL, NULL, 200, 0, 0, NULL, NULL, NULL, 0, NULL),
(59, 'GO TO BARBER', 'BEARD SETTING', 1, '2026-11-09', '22:00:00', NULL, 1, NULL, 'Pending', '2026-11-09 21:28:27.810', '2026-11-09 21:28:27.810', NULL, NULL, 200, 0, 0, NULL, NULL, NULL, 0, NULL),
(60, 'Sleep 11 O clock', 'In morning attend meeting', 1, '2026-11-09', '23:15:00', NULL, 1, NULL, 'Pending', '2026-11-09 21:53:20.353', '2026-11-09 22:12:41.383', NULL, NULL, 200, 0, 0, NULL, NULL, NULL, 0, NULL),
(61, 'go to market', 'bring a shirt for your brother', 1, '2026-11-28', '16:40:00', NULL, 18, 1, 'Done', '2026-11-28 15:53:37.680', '2026-12-06 14:55:03.880', NULL, NULL, 200, 0, 0, NULL, NULL, NULL, 0, NULL),
(62, 'BRING FATHERS MEDICINE', 'FROM SADDAR ON YOUR OFF TIME WHEN YOU ARE ABOUT TO LEAVE', 1, '2026-11-28', '16:55:00', NULL, 19, 1, 'Done', '2026-11-28 16:08:07.237', '2026-12-16 14:49:14.363', 33.5983684, 73.0457926, 200, 1, 0, NULL, NULL, NULL, 0, NULL),
(63, 'BRING MEDICINE', 'FROM SADDAR', 1, '2026-11-28', '16:12:00', NULL, 18, 1, 'Done', '2026-11-28 16:12:58.410', '2026-11-28 16:14:40.013', NULL, NULL, 200, 0, 0, NULL, NULL, NULL, 0, NULL),
(64, 'BRING MEDICINE', 'BLOOD pressure FROM D WATSON SADDAR', 1, '2026-11-28', '20:16:00', 24, 18, 19, 'Done', '2026-11-28 16:17:50.250', '2026-11-28 16:23:46.633', NULL, NULL, 200, 0, 0, NULL, NULL, NULL, 0, NULL),
(65, 'make a biryani for my dinner', 'its should spicy and raita and salad', 1, '2026-11-28', '18:00:00', NULL, 1, 20, 'Done', '2026-11-28 16:57:01.653', '2026-11-28 17:02:42.943', NULL, NULL, 200, 0, 0, NULL, NULL, NULL, 0, NULL),
(66, 'go to market for checking  my clothes', 'go', 1, '2026-11-28', '19:32:00', NULL, 1, NULL, 'Done', '2026-11-28 18:59:09.013', '2026-11-28 19:08:13.927', NULL, NULL, 200, 0, 0, NULL, NULL, NULL, 0, NULL),
(67, 'bring medicine', 'my bp medicine ends', 1, '2026-11-30', '17:00:00', 24, 18, 19, 'Pending', '2026-11-29 21:02:10.283', '2026-12-01 14:26:47.827', 33.6673063, 73.0713844, 200, 1, 0, NULL, NULL, NULL, 0, NULL),
(68, 'home', 'location', 1, '2026-11-29', '23:27:00', NULL, 1, NULL, 'Pending', '2026-11-29 22:50:22.100', '2026-11-29 22:52:32.193', NULL, NULL, 200, 0, 0, NULL, NULL, NULL, 0, NULL),
(71, 'FYP Creation', 'For Tuesday Demo', 0, '2026-12-01', NULL, NULL, 1, NULL, 'Pending', '2026-12-01 13:54:04.837', '2026-12-01 13:54:04.837', 33.6798100, 73.0247702, 200, 1, 0, NULL, NULL, NULL, 0, NULL),
(72, 'go to market', 'bring a shirt for your brother', 1, '2026-11-28', '16:40:00', NULL, 19, 19, 'Done', '2026-12-04 00:11:20.663', '2026-12-04 00:12:25.733', NULL, NULL, 200, 0, 0, NULL, NULL, NULL, 0, NULL),
(73, 'pick up bat from messam home', 'we wanna play cicket', 0, '2026-12-05', NULL, NULL, 1, NULL, 'Done', '2026-12-04 00:16:00.587', '2026-12-07 12:03:52.843', NULL, NULL, 200, 0, 0, NULL, NULL, NULL, 0, NULL),
(74, 'pick up bat from messam home', 'we wanna play cicket', 0, '2026-12-05', NULL, NULL, 21, 21, 'Pending', '2026-12-04 00:16:45.313', '2026-12-04 00:16:45.313', NULL, NULL, 200, 0, 0, NULL, NULL, NULL, 0, NULL),
(75, 'Buy Groceries', 'Milk, eggs, bread', 1, '2026-09-28', '18:00:00', 22, 1, 19, 'Pending', '2026-12-06 14:51:31.113', '2026-12-06 14:51:31.113', 33.6844000, 73.0479000, 200, 1, 0, NULL, NULL, NULL, 0, NULL),
(76, 'Team Meeting', 'Discuss sprint planning', 1, '2026-09-29', '10:30:00', 23, 18, 19, 'Pending', '2026-12-06 14:51:31.113', '2026-12-06 14:51:31.113', NULL, NULL, 200, 0, 0, NULL, NULL, NULL, 0, NULL),
(77, 'Pick up Package', 'Collect parcel from office', 0, NULL, NULL, NULL, 19, NULL, 'Pending', '2026-12-06 14:51:31.113', '2026-12-06 14:51:31.113', 33.6938000, 73.0651000, 150, 1, 0, NULL, NULL, NULL, 0, NULL),
(78, 'Come to me', 'For work out', 0, '2026-12-06', NULL, 25, 1, 19, 'Pending', '2026-12-06 20:01:11.393', '2026-12-06 20:03:05.677', 33.6798173, 73.0247666, 500, 1, 0, NULL, NULL, NULL, 0, NULL),
(79, 'Come to my room', 'Going for shopping', 0, '2026-12-06', NULL, 25, 1, NULL, 'Pending', '2026-12-06 20:33:40.740', '2026-12-06 20:33:40.740', 33.6798303, 73.0244595, 500, 1, 0, NULL, NULL, NULL, 0, NULL),
(80, 'Demo', 'Preparation', 0, '2026-12-07', NULL, 25, 1, NULL, 'Pending', '2026-12-07 11:46:56.150', '2026-12-07 11:46:56.150', 33.6434932, 73.0790302, 100, 1, 0, NULL, NULL, NULL, 0, NULL),
(81, 'Come to research lab', 'To check work', 1, '2026-12-14', '00:15:00', 24, 1, NULL, 'Done', '2026-12-14 11:46:23.693', '2026-12-15 16:11:41.070', 33.6428999, 73.0798892, 200, 1, 1, N'Come to research lab', N'', 'WaitingForMembers', 0, NULL),
(82, 'BRING FATHERS MEDICINE', 'FROM SADDAR ON YOUR OFF TIME WHEN YOU ARE ABOUT TO LEAVE', 1, '2026-11-28', '16:55:00', NULL, 18, 18, 'Done', '2026-12-14 11:54:10.870', '2026-12-14 11:57:30.637', 33.5983684, 73.0457926, 200, 1, 0, NULL, NULL, NULL, 0, NULL),
(83, 'Come to library', 'For preparation', 1, '2026-12-14', '17:05:00', 24, 1, NULL, 'Done', '2026-12-14 16:29:38.390', '2026-12-15 16:07:29.453', 33.6437317, 73.0793017, 200, 1, 1, N'Library', N'6th Road', 'WaitingForMembers', 0, NULL),
(84, 'Go to market', 'Grocery shopping', 0, '2026-12-14', NULL, 24, 1, 18, 'Done', '2026-12-14 22:50:29.833', '2026-12-14 22:51:29.227', 33.6068700, 73.1084333, 200, 1, 0, NULL, NULL, NULL, 0, NULL),
(85, 'GO TO BARBER', 'BEARD SETTING', 1, '2026-11-09', '22:00:00', NULL, 19, 19, 'Pending', '2026-12-15 10:49:42.007', '2026-12-15 10:49:42.007', NULL, NULL, 200, 0, 0, NULL, NULL, NULL, 0, NULL),
(86, 'come to uni', 'for meeting', 0, '2026-12-15', NULL, 24, 1, NULL, 'Done', '2026-12-15 15:31:17.650', '2026-12-15 16:06:56.753', 33.6434750, 73.0791075, 200, 1, 1, N'Biit', N'6th road', 'WaitingForMembers', 0, NULL),
(87, 'helloo', 'ggggg', 0, '2026-12-15', NULL, 24, 1, NULL, 'Done', '2026-12-15 16:44:20.727', '2026-12-15 16:52:16.770', 33.6433333, 73.0792367, 200, 1, 1, N'hhjj', N'', 'WaitingForMembers', 0, NULL),
(88, 'Hug', 'Funny', 0, '2026-12-16', NULL, 24, 1, NULL, 'Done', '2026-12-16 11:59:18.563', '2026-12-16 12:42:05.110', 33.6434977, 73.0791027, 200, 1, 1, N'Gjk', N'', 'WaitingForMembers', 0, NULL),
(89, 'abc', 'fffjgfg', 0, '2026-12-16', NULL, 24, 1, NULL, 'Done', '2026-12-16 13:00:38.097', '2026-12-16 14:06:27.433', 33.6434819, 73.0791039, 200, 1, 0, NULL, NULL, NULL, 0, NULL),
(90, '1334', '67888', 0, '2026-12-16', NULL, 24, 1, NULL, 'Done', '2026-12-16 13:25:52.790', '2026-12-16 14:05:16.617', 33.6434646, 73.0791067, 200, 1, 0, NULL, NULL, NULL, 0, NULL),
(91, 'come to??', 'for preparation of exams', 0, '2026-12-16', NULL, 24, 1, NULL, 'Done', '2026-12-16 14:08:31.873', '2026-12-16 14:18:05.700', 33.6434983, 73.0791102, 200, 1, 1, N'home', N'', 'WaitingForMembers', 0, NULL),
(92, 'Hhh', 'Hhykk', 0, '2026-12-16', NULL, 24, 1, 19, 'Done', '2026-12-16 14:20:52.487', '2026-12-16 14:23:08.993', 33.6434983, 73.0791102, 200, 1, 0, NULL, NULL, NULL, 0, NULL),
(93, 'Here', 'It is', 1, '2026-12-16', '14:26:00', NULL, 19, NULL, 'Done', '2026-12-16 14:27:06.293', '2026-12-16 14:28:44.837', 33.6435032, 73.0791050, 200, 1, 0, NULL, NULL, NULL, 0, NULL),
(94, 'Bgthj', 'Buff', 1, '2026-12-16', '14:28:00', NULL, 19, NULL, 'Done', '2026-12-16 14:29:01.887', '2026-12-16 14:29:19.620', 33.6435032, 73.0791050, 200, 1, 0, NULL, NULL, NULL, 0, NULL),
(95, 'Go to uni', 'Today presentation', 0, '2026-12-16', NULL, 24, 19, 1, 'Done', '2026-12-16 14:30:09.880', '2026-12-16 14:31:19.443', 33.6435032, 73.0791050, 200, 1, 0, NULL, NULL, NULL, 0, NULL),
(96, 'Hhjj', 'Jhrt', 0, '2026-12-16', NULL, 24, 1, NULL, 'Done', '2026-12-16 14:33:35.007', '2026-12-16 14:34:02.263', 33.6435032, 73.0791050, 200, 1, 0, NULL, NULL, NULL, 0, NULL),
(97, 'Come to home', 'For important discussion', 0, '2026-12-16', NULL, 24, 18, NULL, 'Done', '2026-12-16 14:35:15.443', '2026-12-16 14:41:40.857', 33.6435032, 73.0791050, 200, 1, 1, N'Home🏠', N'', 'WaitingForMembers', 0, NULL),
(98, 'go to ??', 'for taking my notes', 1, '2026-12-16', '22:39:00', 24, 1, NULL, 'Done', '2026-12-16 22:12:16.277', '2026-12-16 22:13:12.273', 33.6066465, 73.1084580, 200, 1, 0, NULL, NULL, NULL, 0, NULL),
(99, 'come for a meeting in drawing room', 'for personal', 0, '2026-12-16', NULL, 24, 19, NULL, 'Done', '2026-12-16 22:15:11.387', '2026-12-16 22:20:35.760', 33.6065950, 73.1084867, 200, 1, 1, N'Home🏠🤍', N'', 'WaitingForMembers', 0, NULL);

SET IDENTITY_INSERT Tasks OFF;
GO

SELECT * FROM Tasks;









USE TodoSmartAlerts;
GO

-- Your data has 8 columns, but the Notifications table in the schema script only has 6.
-- Add the 2 extra columns first (skip this if they already exist; rename to match your real column names).
ALTER TABLE Notifications ADD SenderId int NULL;
ALTER TABLE Notifications ADD Type varchar(50) NULL;
GO

SET IDENTITY_INSERT Notifications ON;

INSERT INTO Notifications (Id, TaskId, UserId, Message, IsRead, SentAt, SenderId, Type)
VALUES
(32, 42, 19, 'You have been assigned: Buy Groceries', 0, '2026-09-27 17:05:16.423', 1, 'Assignment'),
(33, 43, 19, 'Reminder: Team Meeting at 10:30 AM', 0, '2026-09-27 17:05:16.423', 18, 'Reminder'),
(34, 44, 19, 'Geofence alert: near pickup location', 0, '2026-09-27 17:05:16.423', NULL, 'Geofence'),
(35, 45, 18, 'Mannan Rana created the task "Design PPT for Monday meeting" in group "Family".', 1, '2026-09-27 17:32:47.457', 1, 'TaskCreated'),
(36, 45, 19, 'Mannan Rana created the task "Design PPT for Monday meeting" in group "Family".', 0, '2026-09-27 17:32:47.457', 1, 'TaskCreated'),
(37, 45, 18, 'Mannan Rana mentioned you in task "Design PPT for Monday meeting".', 1, '2026-09-27 17:32:47.650', 1, 'Mention'),
(38, 45, 19, 'Mannan Rana mentioned you in task "Design PPT for Monday meeting".', 0, '2026-09-27 17:32:47.650', 1, 'Mention'),
(39, 46, 18, 'Mannan Rana created the task "Pick the car from workshop" in group "Family".', 1, '2026-09-27 17:33:51.080', 1, 'TaskCreated'),
(40, 46, 19, 'Mannan Rana created the task "Pick the car from workshop" in group "Family".', 0, '2026-09-27 17:33:51.080', 1, 'TaskCreated'),
(41, 46, 18, 'Mannan Rana mentioned you in task "Pick the car from workshop".', 1, '2026-09-27 17:33:51.207', 1, 'Mention'),
(42, 46, 19, 'Mannan Rana mentioned you in task "Pick the car from workshop".', 0, '2026-09-27 17:33:51.207', 1, 'Mention'),
(43, 46, 1, 'Wasiq Rana ignored the task "Pick the car from workshop".', 1, '2026-09-27 17:35:08.163', 19, 'TaskIgnored'),
(44, 46, 18, 'Wasiq Rana ignored the task "Pick the car from workshop".', 1, '2026-09-27 17:35:08.163', 19, 'TaskIgnored'),
(45, 46, 18, 'Mannan Rana picked the task "Pick the car from workshop".', 1, '2026-09-27 17:35:54.390', 1, 'TaskPicked'),
(46, 46, 19, 'Mannan Rana picked the task "Pick the car from workshop".', 0, '2026-09-27 17:35:54.390', 1, 'TaskPicked'),
(47, 55, 18, 'Mannan Rana created the task "Fyp demo" in group "Family".', 1, '2026-10-12 12:12:51.440', 1, 'TaskCreated'),
(48, 55, 19, 'Mannan Rana created the task "Fyp demo" in group "Family".', 0, '2026-10-12 12:12:51.553', 1, 'TaskCreated'),
(49, 55, 18, 'Mannan Rana picked the task "Fyp demo".', 1, '2026-10-12 12:13:49.180', 1, 'TaskPicked'),
(50, 55, 19, 'Mannan Rana picked the task "Fyp demo".', 0, '2026-10-12 12:13:49.180', 1, 'TaskPicked'),
(51, 57, 18, 'Mannan Rana created the task "Pick medicine from Dwatson" in group "Family".', 1, '2026-11-01 23:11:10.983', 1, 'TaskCreated'),
(52, 57, 19, 'Mannan Rana created the task "Pick medicine from Dwatson" in group "Family".', 0, '2026-11-01 23:11:11.053', 1, 'TaskCreated'),
(53, 57, 18, 'Mannan Rana mentioned you in task "Pick medicine from Dwatson".', 1, '2026-11-01 23:11:11.073', 1, 'Mention'),
(54, 57, 1, 'Muhammad Mazhar picked the task "Pick medicine from Dwatson".', 1, '2026-11-01 23:33:33.600', 18, 'TaskPicked'),
(55, 57, 19, 'Muhammad Mazhar picked the task "Pick medicine from Dwatson".', 0, '2026-11-01 23:33:33.610', 18, 'TaskPicked'),
(56, 58, 1, 'Muhammad Mazhar created the task "pick sis from uni" in group "Family".', 1, '2026-11-01 23:34:59.853', 18, 'TaskCreated'),
(57, 58, 19, 'Muhammad Mazhar created the task "pick sis from uni" in group "Family".', 0, '2026-11-01 23:34:59.853', 18, 'TaskCreated'),
(58, 58, 1, 'Muhammad Mazhar mentioned you in task "pick sis from uni".', 1, '2026-11-01 23:34:59.857', 18, 'Mention'),
(59, 58, 18, 'Mannan Rana picked the task "pick sis from uni".', 1, '2026-11-01 23:37:51.813', 1, 'TaskPicked'),
(60, 58, 19, 'Mannan Rana picked the task "pick sis from uni".', 0, '2026-11-01 23:37:51.817', 1, 'TaskPicked'),
(61, 58, 18, 'Mannan Rana completed the task "pick sis from uni".', 1, '2026-11-01 23:41:04.350', 1, 'TaskDone'),
(62, 58, 19, 'Mannan Rana completed the task "pick sis from uni".', 0, '2026-11-01 23:41:04.350', 1, 'TaskDone'),
(63, 61, 1, 'Muhammad Mazhar assigned the task "go to market" to you.', 0, '2026-11-28 15:53:39.650', 18, 'TaskAssigned'),
(64, 62, 1, 'Wasiq Rana assigned the task "BRING FATHERS MEDICINE" to you.', 0, '2026-11-28 16:08:07.293', 19, 'TaskAssigned'),
(65, 63, 1, 'Muhammad Mazhar assigned the task "BRING MEDICINE" to you.', 0, '2026-11-28 16:12:58.460', 18, 'TaskAssigned'),
(66, 63, 18, 'Mannan Rana completed the task "BRING MEDICINE".', 1, '2026-11-28 16:14:39.933', 1, 'TaskDone'),
(67, 64, 1, 'Muhammad Mazhar created the task "BRING MEDICINE" in group "Family".', 1, '2026-11-28 16:17:50.343', 18, 'TaskCreated'),
(68, 64, 19, 'Muhammad Mazhar created the task "BRING MEDICINE" in group "Family".', 0, '2026-11-28 16:17:50.343', 18, 'TaskCreated'),
(69, 64, 1, 'Muhammad Mazhar mentioned you in task "BRING MEDICINE".', 1, '2026-11-28 16:17:50.440', 18, 'Mention'),
(70, 64, 19, 'Muhammad Mazhar mentioned you in task "BRING MEDICINE".', 1, '2026-11-28 16:17:50.440', 18, 'Mention'),
(71, 64, 1, 'Wasiq Rana picked the task "BRING MEDICINE".', 1, '2026-11-28 16:20:57.510', 19, 'TaskPicked'),
(72, 64, 18, 'Wasiq Rana picked the task "BRING MEDICINE".', 0, '2026-11-28 16:20:57.510', 19, 'TaskPicked'),
(73, 64, 1, 'Wasiq Rana completed the task "BRING MEDICINE".', 1, '2026-11-28 16:23:46.537', 19, 'TaskDone'),
(74, 64, 18, 'Wasiq Rana completed the task "BRING MEDICINE".', 0, '2026-11-28 16:23:46.537', 19, 'TaskDone'),
(75, 65, 20, 'Mannan Rana assigned the task "make a biryani for my dinner" to you.', 0, '2026-11-28 16:57:01.697', 1, 'TaskAssigned'),
(76, 65, 1, 'MAMA G completed the task "make a biryani for my dinner".', 1, '2026-11-28 17:02:42.900', 20, 'TaskDone'),
(77, 66, 1, 'You created the task "go to market for checking  my clothes" for yourself.', 0, '2026-11-28 18:59:10.113', 1, 'TaskCreated'),
(78, 66, 1, 'You completed the task "go to market for checking  my clothes".', 0, '2026-11-28 19:08:13.840', 1, 'TaskDone'),
(79, 67, 1, 'Muhammad Mazhar created the task "bring medicine" in group "Family".', 0, '2026-11-29 21:02:10.627', 18, 'TaskCreated'),
(80, 67, 19, 'Muhammad Mazhar created the task "bring medicine" in group "Family".', 0, '2026-11-29 21:02:10.670', 18, 'TaskCreated'),
(81, 67, 1, 'Muhammad Mazhar mentioned you in task "bring medicine".', 0, '2026-11-29 21:02:10.697', 18, 'Mention'),
(82, 67, 18, 'Mannan Rana picked the task "bring medicine".', 0, '2026-11-29 21:03:40.753', 1, 'TaskPicked'),
(83, 67, 19, 'Mannan Rana picked the task "bring medicine".', 0, '2026-11-29 21:03:40.757', 1, 'TaskPicked'),
(84, 68, 1, 'You created the task "home" for yourself.', 0, '2026-11-29 22:50:23.097', 1, 'TaskCreated'),
(89, 71, 1, 'You created the task "FYP Creation" for yourself.', 1, '2026-12-01 13:54:04.860', 1, 'TaskCreated'),
(90, 71, 1, 'You arrived 0 m from the place saved for "FYP Creation".', 1, '2026-12-01 13:54:30.863', 1, 'GeofenceArrival'),
(91, 67, 1, 'Wasiq Rana has voluntarily picked the task "bring medicine". It has been removed from your picked tasks.', 0, '2026-12-01 14:26:47.543', 19, 'TaskVolunteerPicked'),
(92, 67, 18, 'Wasiq Rana has voluntarily picked the task "bring medicine" (previously picked by Mannan Rana).', 0, '2026-12-01 14:26:47.603', 19, 'TaskVolunteerPicked'),
(93, 67, 19, 'You voluntarily picked the task "bring medicine" (previously picked by Mannan Rana).', 0, '2026-12-01 14:26:47.603', 19, 'TaskVolunteerPicked'),
(94, 50, 21, 'A task "Schedule Annual HVAC Service" has been forwarded to you.', 1, '2026-12-01 15:28:01.903', 1, 'TaskForwarded'),
(95, 72, 19, 'A task "go to market" has been forwarded to you.', 0, '2026-12-04 00:11:20.663', 1, 'TaskForwarded'),
(96, 61, 1, 'Wasiq Rana completed the task "go to market".', 0, '2026-12-04 00:12:25.617', 19, 'TaskDone'),
(97, 73, 1, 'You created the task "pick up bat from messam home" for yourself.', 0, '2026-12-04 00:16:00.727', 1, 'TaskCreated'),
(98, 74, 21, 'A task "pick up bat from messam home" has been forwarded to you.', 0, '2026-12-04 00:16:45.313', 1, 'TaskForwarded'),
(99, 55, 18, 'Mannan Rana completed the task "Fyp demo".', 0, '2026-12-04 00:25:05.810', 1, 'TaskDone'),
(100, 55, 19, 'Mannan Rana completed the task "Fyp demo".', 0, '2026-12-04 00:25:05.813', 1, 'TaskDone'),
(101, 55, 20, 'Mannan Rana completed the task "Fyp demo".', 0, '2026-12-04 00:25:05.813', 1, 'TaskDone'),
(102, 50, 1, 'You completed the task "Schedule Annual HVAC Service".', 0, '2026-12-04 00:26:01.653', 1, 'TaskDone'),
(103, 42, 19, 'You have been assigned: Buy Groceries', 0, '2026-12-06 14:51:31.200', 1, 'Assignment'),
(104, 43, 19, 'Reminder: Team Meeting at 10:30 AM', 0, '2026-12-06 14:51:31.200', 18, 'Reminder'),
(105, 44, 19, 'Geofence alert: near pickup location', 0, '2026-12-06 14:51:31.200', NULL, 'Geofence'),
(106, 61, 18, 'Mannan Rana completed the task "go to market".', 0, '2026-12-06 14:55:03.383', 1, 'TaskDone'),
(107, 71, 1, 'You arrived 1 m from the place saved for "FYP Creation".', 0, '2026-12-06 16:41:28.327', 1, 'GeofenceArrival'),
(108, 71, 1, 'You arrived 184 m from the place saved for "FYP Creation".', 0, '2026-12-06 17:03:49.733', 1, 'GeofenceArrival'),
(109, 78, 19, 'Mannan Rana created the task "Come to me" in group "BROTHER''S".', 0, '2026-12-06 20:01:11.853', 1, 'TaskCreated'),
(110, 78, 1, 'Wasiq Rana picked the task "Come to me".', 0, '2026-12-06 20:03:05.607', 19, 'TaskPicked'),
(111, 78, 19, 'You arrived 0 m from the place saved for "Come to me".', 0, '2026-12-06 20:03:36.420', 19, 'GeofenceArrival'),
(112, 79, 19, 'Mannan Rana created the task "Come to my room" in group "BROTHER''S".', 0, '2026-12-06 20:33:40.767', 1, 'TaskCreated'),
(113, 79, 19, 'Mannan Rana mentioned you in task "Come to my room".', 0, '2026-12-06 20:33:40.790', 1, 'Mention'),
(114, 79, 1, 'You arrived 29 m from the place saved for "Come to my room".', 0, '2026-12-06 20:37:11.560', 1, 'GeofenceArrival'),
(115, 57, 18, 'Mannan Rana picked the task "Pick medicine from Dwatson".', 0, '2026-12-07 11:42:04.397', 1, 'TaskPicked'),
(116, 57, 19, 'Mannan Rana picked the task "Pick medicine from Dwatson".', 0, '2026-12-07 11:42:04.590', 1, 'TaskPicked'),
(117, 57, 20, 'Mannan Rana picked the task "Pick medicine from Dwatson".', 0, '2026-12-07 11:42:04.593', 1, 'TaskPicked'),
(118, 57, 21, 'Mannan Rana picked the task "Pick medicine from Dwatson".', 0, '2026-12-07 11:42:04.593', 1, 'TaskPicked'),
(119, 80, 19, 'Mannan Rana created the task "Demo" in group "BROTHER''S".', 0, '2026-12-07 11:46:56.287', 1, 'TaskCreated'),
(120, 80, 1, 'Wasiq Rana ignored the task "Demo".', 1, '2026-12-07 11:47:50.683', 19, 'TaskIgnored'),
(121, 80, 1, 'You arrived 0 m from the place saved for "Demo".', 1, '2026-12-07 11:48:44.687', 1, 'GeofenceArrival'),
(122, 73, 1, 'You completed the task "pick up bat from messam home".', 0, '2026-12-07 12:03:52.813', 1, 'TaskDone'),
(123, 81, 18, 'Mannan Rana created the task "Come to research lab" in group "Family".', 0, '2026-12-14 11:46:24.107', 1, 'TaskCreated'),
(124, 81, 19, 'Mannan Rana created the task "Come to research lab" in group "Family".', 0, '2026-12-14 11:46:24.133', 1, 'TaskCreated'),
(125, 81, 20, 'Mannan Rana created the task "Come to research lab" in group "Family".', 0, '2026-12-14 11:46:24.133', 1, 'TaskCreated'),
(126, 81, 20, 'Mannan Rana mentioned you in task "Come to research lab".', 0, '2026-12-14 11:46:24.150', 1, 'Mention'),
(127, 81, 18, 'Mannan Rana mentioned you in task "Come to research lab".', 0, '2026-12-14 11:46:24.150', 1, 'Mention'),
(128, 81, 19, 'Mannan Rana mentioned you in task "Come to research lab".', 0, '2026-12-14 11:46:24.150', 1, 'Mention'),
(129, 81, 1, 'You arrived 4 m from the place saved for "Come to research lab".', 0, '2026-12-14 11:47:17.047', 1, 'GeofenceArrival'),
(130, 82, 18, 'A task "BRING FATHERS MEDICINE" has been forwarded to you.', 0, '2026-12-14 11:54:10.920', 1, 'TaskForwarded'),
(131, 62, 1, 'Muhammad Mazhar completed the task "BRING FATHERS MEDICINE".', 0, '2026-12-14 11:57:30.363', 18, 'TaskDone'),
(132, 62, 1, 'Muhammad Mazhar completed the task "BRING FATHERS MEDICINE".', 0, '2026-12-14 11:57:30.603', 18, 'TaskDone'),
(133, 62, 1, 'Muhammad Mazhar completed the task "BRING FATHERS MEDICINE".', 0, '2026-12-14 11:57:30.603', 18, 'TaskDone'),
(134, 62, 1, 'Muhammad Mazhar completed the task "BRING FATHERS MEDICINE".', 0, '2026-12-14 11:57:30.573', 18, 'TaskDone'),
(135, 62, 1, 'Muhammad Mazhar completed the task "BRING FATHERS MEDICINE".', 0, '2026-12-14 11:57:30.603', 18, 'TaskDone'),
(136, 81, 1, 'DEMO: Everyone has arrived at Come to research lab.', 0, '2026-12-14 13:38:21.373', NULL, 'DemoGroupArrived'),
(137, 81, 1, 'DEMO: Everyone has arrived at Come to research lab.', 0, '2026-12-14 13:38:58.200', NULL, 'DemoGroupArrived'),
(138, 81, 1, 'DEMO: Everyone has arrived at Come to research lab.', 0, '2026-12-14 14:32:42.640', NULL, 'DemoGroupArrived'),
(139, 81, 1, 'You arrived 181 m from the place saved for "Come to research lab".', 0, '2026-12-14 14:34:24.453', 1, 'GeofenceArrival'),
(140, 80, 1, 'You arrived 88 m from the place saved for "Demo".', 0, '2026-12-14 14:35:19.123', 1, 'GeofenceArrival'),
(141, 81, 1, 'DEMO: Everyone has arrived at Come to research lab. You can come now!', 0, '2026-12-14 15:13:26.487', NULL, 'DemoGroupArrived'),
(142, 83, 18, 'Mannan Rana created the task "Come to library" in group "Family".', 0, '2026-12-14 16:29:39.053', 1, 'TaskCreated'),
(143, 83, 19, 'Mannan Rana created the task "Come to library" in group "Family".', 0, '2026-12-14 16:29:39.100', 1, 'TaskCreated'),
(144, 83, 20, 'Mannan Rana created the task "Come to library" in group "Family".', 0, '2026-12-14 16:29:39.100', 1, 'TaskCreated'),
(145, 83, 1, 'DEMO: Everyone has arrived at Library. You can come now!', 0, '2026-12-14 16:33:05.363', NULL, 'DemoGroupArrived'),
(146, 81, 1, 'DEMO: Everyone has arrived at Come to research lab. You can come now!', 0, '2026-12-14 22:47:16.823', NULL, 'DemoGroupArrived'),
(147, 84, 18, 'Mannan Rana created the task "Go to market" in group "Family".', 0, '2026-12-14 22:50:30.137', 1, 'TaskCreated'),
(148, 84, 19, 'Mannan Rana created the task "Go to market" in group "Family".', 0, '2026-12-14 22:50:30.147', 1, 'TaskCreated'),
(149, 84, 20, 'Mannan Rana created the task "Go to market" in group "Family".', 0, '2026-12-14 22:50:30.147', 1, 'TaskCreated'),
(150, 84, 1, 'Muhammad Mazhar picked the task "Go to market".', 0, '2026-12-14 22:51:23.497', 18, 'TaskPicked'),
(151, 84, 19, 'Muhammad Mazhar picked the task "Go to market".', 0, '2026-12-14 22:51:23.503', 18, 'TaskPicked'),
(152, 84, 20, 'Muhammad Mazhar picked the task "Go to market".', 0, '2026-12-14 22:51:23.503', 18, 'TaskPicked'),
(153, 84, 1, 'Muhammad Mazhar completed the task "Go to market".', 1, '2026-12-14 22:51:29.133', 18, 'TaskDone'),
(154, 84, 19, 'Muhammad Mazhar completed the task "Go to market".', 0, '2026-12-14 22:51:29.133', 18, 'TaskDone'),
(155, 84, 20, 'Muhammad Mazhar completed the task "Go to market".', 0, '2026-12-14 22:51:29.133', 18, 'TaskDone'),
(156, 80, 1, 'You arrived 44 m from the place saved for "Demo".', 0, '2026-12-15 10:41:15.873', 1, 'GeofenceArrival'),
(157, 81, 1, 'You arrived 137 m from the place saved for "Come to research lab".', 0, '2026-12-15 10:41:15.843', 1, 'GeofenceArrival'),
(158, 83, 1, 'You arrived 76 m from the place saved for "Come to library".', 0, '2026-12-15 10:41:15.873', 1, 'GeofenceArrival'),
(159, 85, 19, 'A task "GO TO BARBER" has been forwarded to you.', 0, '2026-12-15 10:49:42.173', 1, 'TaskForwarded'),
(160, 86, 18, 'Mannan Rana created the task "come to uni" in group "Family".', 0, '2026-12-15 15:31:18.693', 1, 'TaskCreated'),
(161, 86, 19, 'Mannan Rana created the task "come to uni" in group "Family".', 0, '2026-12-15 15:31:18.757', 1, 'TaskCreated'),
(162, 86, 20, 'Mannan Rana created the task "come to uni" in group "Family".', 0, '2026-12-15 15:31:18.760', 1, 'TaskCreated'),
(163, 86, 1, 'You arrived 26 m from the place saved for "come to uni".', 0, '2026-12-15 15:32:28.707', 1, 'GeofenceArrival'),
(164, 86, 1, 'DEMO: Everyone has arrived at Biit. You can come now!', 0, '2026-12-15 15:50:02.137', NULL, 'DemoGroupArrived'),
(165, 86, 18, 'Mannan Rana completed the task "come to uni".', 0, '2026-12-15 16:06:56.250', 1, 'TaskDone'),
(166, 86, 19, 'Mannan Rana completed the task "come to uni".', 0, '2026-12-15 16:06:56.417', 1, 'TaskDone'),
(167, 86, 20, 'Mannan Rana completed the task "come to uni".', 0, '2026-12-15 16:06:56.420', 1, 'TaskDone'),
(168, 83, 18, 'Mannan Rana completed the task "Come to library".', 0, '2026-12-15 16:07:29.387', 1, 'TaskDone'),
(169, 83, 19, 'Mannan Rana completed the task "Come to library".', 0, '2026-12-15 16:07:29.387', 1, 'TaskDone'),
(170, 83, 20, 'Mannan Rana completed the task "Come to library".', 0, '2026-12-15 16:07:29.387', 1, 'TaskDone'),
(171, 81, 18, 'Mannan Rana completed the task "Come to research lab".', 0, '2026-12-15 16:11:41.013', 1, 'TaskDone'),
(172, 81, 19, 'Mannan Rana completed the task "Come to research lab".', 0, '2026-12-15 16:11:41.013', 1, 'TaskDone'),
(173, 81, 20, 'Mannan Rana completed the task "Come to research lab".', 0, '2026-12-15 16:11:41.013', 1, 'TaskDone'),
(174, 80, 1, 'You arrived 43 m from the place saved for "Demo".', 0, '2026-12-15 16:27:15.610', 1, 'GeofenceArrival'),
(175, 87, 18, 'Mannan Rana created the task "helloo" in group "Family".', 0, '2026-12-15 16:44:21.070', 1, 'TaskCreated'),
(176, 87, 19, 'Mannan Rana created the task "helloo" in group "Family".', 0, '2026-12-15 16:44:21.093', 1, 'TaskCreated'),
(177, 87, 20, 'Mannan Rana created the task "helloo" in group "Family".', 0, '2026-12-15 16:44:21.093', 1, 'TaskCreated'),
(178, 87, 1, 'You arrived 0 m from the place saved for "helloo".', 0, '2026-12-15 16:45:02.043', 1, 'GeofenceArrival'),
(179, 87, 1, 'DEMO: Everyone has arrived at hhjj. You can come now!', 0, '2026-12-15 16:49:33.800', NULL, 'DemoGroupArrived'),
(180, 87, 18, 'Mannan Rana completed the task "helloo".', 0, '2026-12-15 16:52:16.740', 1, 'TaskDone'),
(181, 87, 19, 'Mannan Rana completed the task "helloo".', 0, '2026-12-15 16:52:16.743', 1, 'TaskDone'),
(182, 87, 20, 'Mannan Rana completed the task "helloo".', 0, '2026-12-15 16:52:16.743', 1, 'TaskDone'),
(183, 88, 18, 'Mannan Rana created the task "Hug" in group "Family".', 0, '2026-12-16 11:59:20.007', 1, 'TaskCreated'),
(184, 88, 19, 'Mannan Rana created the task "Hug" in group "Family".', 0, '2026-12-16 11:59:20.087', 1, 'TaskCreated'),
(185, 88, 20, 'Mannan Rana created the task "Hug" in group "Family".', 0, '2026-12-16 11:59:20.087', 1, 'TaskCreated'),
(186, 88, 1, 'DEMO: Wasiq Rana, Muhammad Mazhar, MAMA G have arrived at Gjk. All required members are here — you can now mark the task Done.', 0, '2026-12-16 12:41:15.617', NULL, 'DemoGroupArrived'),
(187, 88, 18, 'Mannan Rana completed the task "Hug".', 0, '2026-12-16 12:42:05.047', 1, 'TaskDone'),
(188, 88, 19, 'Mannan Rana completed the task "Hug".', 0, '2026-12-16 12:42:05.053', 1, 'TaskDone'),
(189, 88, 20, 'Mannan Rana completed the task "Hug".', 0, '2026-12-16 12:42:05.053', 1, 'TaskDone'),
(190, 89, 18, 'Mannan Rana created the task "abc" in group "Family".', 0, '2026-12-16 13:00:38.150', 1, 'TaskCreated'),
(191, 89, 19, 'Mannan Rana created the task "abc" in group "Family".', 0, '2026-12-16 13:00:38.150', 1, 'TaskCreated'),
(192, 89, 20, 'Mannan Rana created the task "abc" in group "Family".', 0, '2026-12-16 13:00:38.150', 1, 'TaskCreated'),
(193, 89, 20, 'Mannan Rana mentioned you in task "abc".', 0, '2026-12-16 13:00:38.167', 1, 'Mention'),
(194, 89, 1, 'You arrived 0 m from the place saved for "abc".', 0, '2026-12-16 13:01:49.967', 1, 'GeofenceArrival'),
(195, 90, 18, 'Mannan Rana created the task "1334" in group "Family".', 0, '2026-12-16 13:25:53.063', 1, 'TaskCreated'),
(196, 90, 19, 'Mannan Rana created the task "1334" in group "Family".', 0, '2026-12-16 13:25:53.107', 1, 'TaskCreated'),
(197, 90, 20, 'Mannan Rana created the task "1334" in group "Family".', 0, '2026-12-16 13:25:53.107', 1, 'TaskCreated'),
(198, 90, 19, 'Mannan Rana mentioned you in task "1334".', 0, '2026-12-16 13:25:53.123', 1, 'Mention'),
(199, 90, 1, 'Wasiq Rana completed the task "1334".', 0, '2026-12-16 14:05:16.250', 19, 'TaskDone'),
(200, 90, 18, 'Wasiq Rana completed the task "1334".', 0, '2026-12-16 14:05:16.400', 19, 'TaskDone'),
(201, 90, 20, 'Wasiq Rana completed the task "1334".', 0, '2026-12-16 14:05:16.403', 19, 'TaskDone'),
(202, 89, 1, 'MAMA G completed the task "abc".', 0, '2026-12-16 14:06:27.403', 20, 'TaskDone'),
(203, 89, 18, 'MAMA G completed the task "abc".', 0, '2026-12-16 14:06:27.403', 20, 'TaskDone'),
(204, 89, 19, 'MAMA G completed the task "abc".', 0, '2026-12-16 14:06:27.403', 20, 'TaskDone'),
(205, 91, 18, 'Mannan Rana created the task "come to??" in group "Family".', 0, '2026-12-16 14:08:32.070', 1, 'TaskCreated'),
(206, 91, 19, 'Mannan Rana created the task "come to??" in group "Family".', 0, '2026-12-16 14:08:32.070', 1, 'TaskCreated'),
(207, 91, 20, 'Mannan Rana created the task "come to??" in group "Family".', 0, '2026-12-16 14:08:32.070', 1, 'TaskCreated'),
(208, 91, 1, 'DEMO: Wasiq Rana, MAMA G, Muhammad Mazhar have arrived at home. All required members are here — you can now mark the task Done.', 0, '2026-12-16 14:11:34.740', NULL, 'DemoGroupArrived'),
(209, 91, 1, 'You arrived 0 m from the place saved for "come to??".', 0, '2026-12-16 14:12:32.180', 1, 'GeofenceArrival'),
(210, 91, 18, 'Mannan Rana completed the task "come to??".', 0, '2026-12-16 14:18:05.657', 1, 'TaskDone'),
(211, 91, 19, 'Mannan Rana completed the task "come to??".', 0, '2026-12-16 14:18:05.657', 1, 'TaskDone'),
(212, 91, 20, 'Mannan Rana completed the task "come to??".', 0, '2026-12-16 14:18:05.657', 1, 'TaskDone'),
(213, 92, 18, 'Mannan Rana created the task "Hhh" in group "Family".', 0, '2026-12-16 14:20:52.520', 1, 'TaskCreated'),
(214, 92, 19, 'Mannan Rana created the task "Hhh" in group "Family".', 0, '2026-12-16 14:20:52.520', 1, 'TaskCreated'),
(215, 92, 20, 'Mannan Rana created the task "Hhh" in group "Family".', 0, '2026-12-16 14:20:52.520', 1, 'TaskCreated'),
(216, 92, 1, 'Wasiq Rana picked the task "Hhh".', 0, '2026-12-16 14:21:22.683', 19, 'TaskPicked'),
(217, 92, 18, 'Wasiq Rana picked the task "Hhh".', 0, '2026-12-16 14:21:22.683', 19, 'TaskPicked'),
(218, 92, 20, 'Wasiq Rana picked the task "Hhh".', 0, '2026-12-16 14:21:22.683', 19, 'TaskPicked'),
(219, 92, 1, 'Wasiq Rana completed the task "Hhh".', 0, '2026-12-16 14:23:08.967', 19, 'TaskDone'),
(220, 92, 18, 'Wasiq Rana completed the task "Hhh".', 0, '2026-12-16 14:23:08.967', 19, 'TaskDone'),
(221, 92, 20, 'Wasiq Rana completed the task "Hhh".', 0, '2026-12-16 14:23:08.967', 19, 'TaskDone'),
(222, 93, 19, 'You created the task "Here" for yourself.', 0, '2026-12-16 14:27:06.320', 19, 'TaskCreated'),
(223, 93, 19, 'You arrived 0 m from the place saved for "Here".', 0, '2026-12-16 14:28:32.757', 19, 'GeofenceArrival'),
(224, 93, 19, 'You completed the task "Here".', 0, '2026-12-16 14:28:44.817', 19, 'TaskDone'),
(225, 94, 19, 'You created the task "Bgthj" for yourself.', 0, '2026-12-16 14:29:01.910', 19, 'TaskCreated'),
(226, 94, 19, 'You completed the task "Bgthj".', 0, '2026-12-16 14:29:19.590', 19, 'TaskDone'),
(227, 95, 1, 'Wasiq Rana created the task "Go to uni" in group "Family".', 0, '2026-12-16 14:30:09.910', 19, 'TaskCreated'),
(228, 95, 18, 'Wasiq Rana created the task "Go to uni" in group "Family".', 0, '2026-12-16 14:30:09.913', 19, 'TaskCreated'),
(229, 95, 20, 'Wasiq Rana created the task "Go to uni" in group "Family".', 0, '2026-12-16 14:30:09.913', 19, 'TaskCreated'),
(230, 95, 19, 'You arrived 0 m from the place saved for "Go to uni".', 0, '2026-12-16 14:30:32.600', 19, 'GeofenceArrival'),
(231, 95, 18, 'Mannan Rana picked the task "Go to uni".', 0, '2026-12-16 14:31:09.183', 1, 'TaskPicked'),
(232, 95, 19, 'Mannan Rana picked the task "Go to uni".', 0, '2026-12-16 14:31:09.183', 1, 'TaskPicked'),
(233, 95, 20, 'Mannan Rana picked the task "Go to uni".', 0, '2026-12-16 14:31:09.183', 1, 'TaskPicked'),
(234, 95, 18, 'Mannan Rana completed the task "Go to uni".', 0, '2026-12-16 14:31:19.423', 1, 'TaskDone'),
(235, 95, 19, 'Mannan Rana completed the task "Go to uni".', 0, '2026-12-16 14:31:19.423', 1, 'TaskDone'),
(236, 95, 20, 'Mannan Rana completed the task "Go to uni".', 0, '2026-12-16 14:31:19.423', 1, 'TaskDone'),
(237, 96, 18, 'Mannan Rana created the task "Hhjj" in group "Family".', 0, '2026-12-16 14:33:35.037', 1, 'TaskCreated'),
(238, 96, 19, 'Mannan Rana created the task "Hhjj" in group "Family".', 0, '2026-12-16 14:33:35.037', 1, 'TaskCreated'),
(239, 96, 20, 'Mannan Rana created the task "Hhjj" in group "Family".', 0, '2026-12-16 14:33:35.040', 1, 'TaskCreated'),
(240, 96, 18, 'Mannan Rana mentioned you in task "Hhjj".', 0, '2026-12-16 14:33:35.060', 1, 'Mention'),
(241, 96, 1, 'Muhammad Mazhar completed the task "Hhjj".', 0, '2026-12-16 14:34:02.247', 18, 'TaskDone'),
(242, 96, 19, 'Muhammad Mazhar completed the task "Hhjj".', 0, '2026-12-16 14:34:02.247', 18, 'TaskDone'),
(243, 96, 20, 'Muhammad Mazhar completed the task "Hhjj".', 0, '2026-12-16 14:34:02.247', 18, 'TaskDone'),
(244, 97, 1, 'Muhammad Mazhar created the task "Come to home" in group "Family".', 0, '2026-12-16 14:35:15.487', 18, 'TaskCreated'),
(245, 97, 19, 'Muhammad Mazhar created the task "Come to home" in group "Family".', 0, '2026-12-16 14:35:15.487', 18, 'TaskCreated'),
(246, 97, 20, 'Muhammad Mazhar created the task "Come to home" in group "Family".', 0, '2026-12-16 14:35:15.487', 18, 'TaskCreated'),
(247, 97, 18, 'DEMO: Mannan Rana, Wasiq Rana, MAMA G have arrived at Home??. All required members are here — you can now mark the task Done.', 0, '2026-12-16 14:36:47.460', NULL, 'DemoGroupArrived'),
(248, 97, 18, 'You arrived 0 m from the place saved for "Come to home".', 0, '2026-12-16 14:37:28.457', 18, 'GeofenceArrival'),
(249, 97, 1, 'Muhammad Mazhar completed the task "Come to home".', 0, '2026-12-16 14:41:40.677', 18, 'TaskDone'),
(250, 97, 19, 'Muhammad Mazhar completed the task "Come to home".', 0, '2026-12-16 14:41:40.750', 18, 'TaskDone'),
(251, 97, 20, 'Muhammad Mazhar completed the task "Come to home".', 0, '2026-12-16 14:41:40.750', 18, 'TaskDone'),
(252, 62, 19, 'Mannan Rana completed the task "BRING FATHERS MEDICINE".', 0, '2026-12-16 14:49:14.337', 1, 'TaskDone'),
(253, 98, 18, 'Mannan Rana created the task "go to ??" in group "Family".', 0, '2026-12-16 22:12:17.273', 1, 'TaskCreated'),
(254, 98, 19, 'Mannan Rana created the task "go to ??" in group "Family".', 0, '2026-12-16 22:12:17.413', 1, 'TaskCreated'),
(255, 98, 20, 'Mannan Rana created the task "go to ??" in group "Family".', 0, '2026-12-16 22:12:17.417', 1, 'TaskCreated'),
(256, 98, 19, 'Mannan Rana mentioned you in task "go to ??".', 0, '2026-12-16 22:12:17.487', 1, 'Mention'),
(257, 98, 1, 'Wasiq Rana completed the task "go to ??".', 0, '2026-12-16 22:13:12.173', 19, 'TaskDone'),
(258, 98, 18, 'Wasiq Rana completed the task "go to ??".', 0, '2026-12-16 22:13:12.180', 19, 'TaskDone'),
(259, 98, 20, 'Wasiq Rana completed the task "go to ??".', 0, '2026-12-16 22:13:12.180', 19, 'TaskDone'),
(260, 99, 1, 'Wasiq Rana created the task "come for a meeting in drawing room" in group "Family".', 0, '2026-12-16 22:15:11.723', 19, 'TaskCreated'),
(261, 99, 18, 'Wasiq Rana created the task "come for a meeting in drawing room" in group "Family".', 0, '2026-12-16 22:15:11.723', 19, 'TaskCreated'),
(262, 99, 20, 'Wasiq Rana created the task "come for a meeting in drawing room" in group "Family".', 0, '2026-12-16 22:15:11.723', 19, 'TaskCreated'),
(263, 99, 19, 'DEMO: Muhammad Mazhar, MAMA G, Mannan Rana have arrived at Home????. All required members are here — you can now mark the task Done.', 0, '2026-12-16 22:19:12.690', NULL, 'DemoGroupArrived'),
(264, 99, 1, 'Wasiq Rana completed the task "come for a meeting in drawing room".', 0, '2026-12-16 22:20:35.700', 19, 'TaskDone'),
(265, 99, 18, 'Wasiq Rana completed the task "come for a meeting in drawing room".', 0, '2026-12-16 22:20:35.700', 19, 'TaskDone'),
(266, 99, 20, 'Wasiq Rana completed the task "come for a meeting in drawing room".', 0, '2026-12-16 22:20:35.700', 19, 'TaskDone');

SET IDENTITY_INSERT Notifications OFF;
GO

SELECT * FROM Notifications;


SET IDENTITY_INSERT ForwardedTasks ON;

INSERT INTO ForwardedTasks (Id, OriginalTaskId, ForwardedBy, ForwardedTo, ForwardedAt)
VALUES
(20, 42, 1, 18, '2026-09-27 17:06:28.927'),
(21, 50, 1, 21, '2026-12-01 15:28:01.867'),
(22, 61, 1, 19, '2026-12-04 00:11:20.663'),
(23, 72, 1, 19, '2026-12-04 00:11:20.663'),
(24, 73, 1, 21, '2026-12-04 00:16:45.313'),
(25, 74, 1, 21, '2026-12-04 00:16:45.313'),
(26, 42, 1, 18, '2026-12-06 14:51:31.277'),
(27, 62, 1, 18, '2026-12-14 11:54:10.870'),
(28, 82, 1, 18, '2026-12-14 11:54:10.870'),
(29, 59, 1, 19, '2026-12-15 10:49:42.007'),
(30, 85, 1, 19, '2026-12-15 10:49:42.007');

SET IDENTITY_INSERT ForwardedTasks OFF;
GO

SELECT * FROM ForwardedTasks;


SET IDENTITY_INSERT SnoozeLogs ON;

INSERT INTO SnoozeLogs (Id, TaskId, UserId, SnoozedAt, WakeAt)
VALUES
(12, 42, 19, '2026-09-27 17:06:38.830', '2026-09-27 17:21:38.830'),
(13, 66, 1,  '2026-11-28 19:02:56.580', '2026-11-28 19:07:56.580'),
(14, 71, 1,  '2026-12-01 13:54:51.223', '2026-12-01 13:59:51.223'),
(15, 42, 19, '2026-12-06 14:51:31.290', '2026-12-06 15:06:31.290'),
(16, 73, 1,  '2026-12-06 18:07:22.127', '2026-12-06 18:12:22.127');

SET IDENTITY_INSERT SnoozeLogs OFF;
GO

SELECT * FROM SnoozeLogs;



SET IDENTITY_INSERT PersonalContacts ON;

INSERT INTO PersonalContacts (Id, UserId, Name, Phone, AddedAt, ContactUserId)
VALUES
(1,  1,  'Mesam Sherazi', '03339999999',  '2026-10-10 22:35:41.237', NULL),
(2,  1,  'Zaryab Babar',  '033317147714', '2026-10-10 22:40:32.057', NULL),
(5,  19, 'Mannan Rana',   '0333322344',   '2026-11-28 11:00:21.313', 1),
(6,  1,  'Wasiq Rana',    '03160516963',  '2026-11-28 11:00:21.427', 19),
(7,  1,  'BABA G',        '03334396278',  '2026-11-28 11:11:57.030', 18),
(8,  18, 'Mannan Rana',   '0333322344',   '2026-11-28 11:11:57.037', 1),
(9,  19, 'BABA',          '03334396278',  '2026-11-28 11:11:59.233', 18),
(10, 18, 'Wasiq Rana',    '03160516963',  '2026-11-28 11:11:59.237', 19),
(11, 1,  'Mama G',        '03314411140',  '2026-11-28 11:44:33.467', 20),
(12, 20, 'Mannan Rana',   '0333322344',   '2026-11-28 11:44:33.470', 1),
(13, 20, 'wasiq',         '03160516963',  '2026-11-28 11:59:07.463', 19),
(14, 19, 'MAMA G',        '03314411140',  '2026-11-28 11:59:07.467', 20),
(15, 20, 'husband',       '03334396278',  '2026-11-28 11:59:57.123', 18),
(16, 18, 'MAMA G',        '03314411140',  '2026-11-28 11:59:57.127', 20),
(17, 1,  'Mesam Abbas',   '03331111111',  '2026-12-01 10:12:28.940', 21),
(18, 21, 'Mannan Rana',   '0333322344',   '2026-12-01 10:12:28.957', 1);

SET IDENTITY_INSERT PersonalContacts OFF;
GO

SELECT * FROM PersonalContacts;



SET IDENTITY_INSERT TaskDemoTripMembers ON;

INSERT INTO TaskDemoTripMembers (Id, TaskId, UserId, Latitude, Longitude, DistanceMeters, HasArrived, ArrivedAt, UpdatedAt, IsRunning)
VALUES
(13, 83, 19, 33.6444493, 73.0787686, 93.820475899542,  1, '2026-12-14 11:31:37.4857358', '2026-12-14 11:31:37.4857358', 0),
(14, 83, 20, 33.6445518, 73.0798758, 105.549408833112, 1, '2026-12-14 11:32:17.5052266', '2026-12-14 11:32:17.5052266', 0),
(15, 83, 18, 33.6450986, 73.0803952, 182.611998691768, 1, '2026-12-14 11:33:05.3066888', '2026-12-14 11:33:05.3066888', 0),
(16, 81, 19, 33.6436175, 73.0793561, 93.8207266551688, 1, '2026-12-14 17:45:51.2748522', '2026-12-14 17:45:51.2748522', 0),
(17, 81, 18, 33.6442668, 73.0809827, 182.612540805109, 1, '2026-12-14 17:46:30.8028946', '2026-12-14 17:46:30.8028946', 0),
(18, 81, 20, 33.6437200, 73.0804633, 105.54966736462,  1, '2026-12-14 17:47:16.6352811', '2026-12-14 17:47:16.6352811', 0),
(19, 86, 19, 33.6441926, 73.0785744, 93.8205532850906, 1, '2026-12-15 10:48:43.0230719', '2026-12-15 10:48:43.0230719', 0),
(20, 86, 20, 33.6442951, 73.0796816, 105.54948861723,  1, '2026-12-15 10:49:30.6329083', '2026-12-15 10:49:30.6329083', 0),
(21, 86, 18, 33.6448419, 73.0802010, 182.612165993069, 1, '2026-12-15 10:50:01.9434043', '2026-12-15 10:50:01.9434043', 0),
(22, 87, 19, 33.6440509, 73.0787036, 93.820596002244,  1, '2026-12-15 11:47:03.2308364', '2026-12-15 11:47:03.2308364', 0),
(23, 87, 18, 33.6447002, 73.0803302, 182.612258344095, 1, '2026-12-15 11:47:55.2146610', '2026-12-15 11:47:55.2146610', 0),
(24, 87, 20, 33.6441534, 73.0798108, 105.549532659812, 1, '2026-12-15 11:49:33.7424473', '2026-12-15 11:49:33.7424473', 0),
(25, 88, 19, 33.6442153, 73.0785696, 93.8205464418951, 1, '2026-12-16 06:59:52.9724045', '2026-12-16 06:59:52.9724045', 0),
(26, 88, 18, 33.6448646, 73.0801962, 182.612151198634, 1, '2026-12-16 07:40:25.6307094', '2026-12-16 07:40:25.6307094', 0),
(27, 88, 20, 33.6443178, 73.0796768, 105.549481562493, 1, '2026-12-16 07:41:15.5312507', '2026-12-16 07:41:15.5312507', 0),
(28, 91, 19, 33.6442159, 73.0785771, 93.8205462610176, 1, '2026-12-16 09:09:17.3714414', '2026-12-16 09:09:17.3714414', 0),
(29, 91, 20, 33.6443184, 73.0796843, 105.549481376668, 1, '2026-12-16 09:10:15.0297193', '2026-12-16 09:10:15.0297193', 0),
(30, 91, 18, 33.6448652, 73.0802037, 182.612150807591, 1, '2026-12-16 09:11:34.6392338', '2026-12-16 09:11:34.6392338', 0),
(31, 97, 1,  33.6448701, 73.0801985, 182.612147614078, 1, '2026-12-16 09:35:43.3040269', '2026-12-16 09:35:43.3040269', 0),
(32, 97, 19, 33.6442208, 73.0785719, 93.8205447838517, 1, '2026-12-16 09:36:14.0134215', '2026-12-16 09:36:14.0134215', 0),
(33, 97, 20, 33.6443233, 73.0796791, 105.549479853692, 1, '2026-12-16 09:36:47.4010329', '2026-12-16 09:36:47.4010329', 0),
(34, 99, 18, 33.6073126, 73.1079536, 93.8316675578245, 1, '2026-12-16 17:16:58.4361266', '2026-12-16 17:16:58.4361266', 0),
(35, 99, 20, 33.6074151, 73.1090608, 105.560947629145, 1, '2026-12-16 17:17:58.2109559', '2026-12-16 17:17:58.2109559', 0),
(36, 99, 1,  33.6079619, 73.1095802, 182.636193993882, 1, '2026-12-16 17:19:12.4541389', '2026-12-16 17:19:12.4541389', 0);

SET IDENTITY_INSERT TaskDemoTripMembers OFF;
GO

SELECT * FROM TaskDemoTripMembers;

INSERT INTO TaskDemoTrips (TaskId, IsRunning, ArrivalNotified, StartedAt, CompletedAt)
VALUES
(81, 0, 1, '2026-12-14 10:18:09.6347762', '2026-12-14 17:47:16.6352811'),
(83, 0, 1, '2026-12-14 11:31:32.5548993', '2026-12-14 11:33:05.3066888'),
(86, 0, 1, '2026-12-15 10:48:38.0345452', '2026-12-15 10:50:01.9434043'),
(87, 0, 1, '2026-12-15 11:46:58.5525118', '2026-12-15 11:49:33.7424473'),
(88, 0, 1, '2026-12-16 06:59:47.7429832', '2026-12-16 07:41:15.5312507'),
(91, 0, 1, '2026-12-16 09:09:12.5982643', '2026-12-16 09:11:34.6392338'),
(97, 0, 1, '2026-12-16 09:35:39.9811488', '2026-12-16 09:36:47.4010329'),
(99, 0, 1, '2026-12-16 17:16:53.2310695', '2026-12-16 17:19:12.4541389');
GO

SELECT * FROM TaskDemoTrips;



SET IDENTITY_INSERT TaskMentions ON;

INSERT INTO TaskMentions (Id, TaskId, MentionedUserId, MentionedBy, MentionedAt)
VALUES
(4,  42, 19, 18, '2026-09-27 17:07:22.957'),
(5,  45, 18, 1,  '2026-09-27 17:32:47.650'),
(6,  45, 19, 1,  '2026-09-27 17:32:47.650'),
(7,  46, 18, 1,  '2026-09-27 17:33:51.207'),
(8,  46, 19, 1,  '2026-09-27 17:33:51.207'),
(9,  57, 18, 1,  '2026-11-01 23:11:11.057'),
(10, 58, 1,  18, '2026-11-01 23:34:59.857'),
(11, 64, 1,  18, '2026-11-28 16:17:50.350'),
(12, 64, 19, 18, '2026-11-28 16:17:50.440'),
(13, 67, 1,  18, '2026-11-29 21:02:10.670'),
(15, 79, 19, 1,  '2026-12-06 20:33:40.767'),
(16, 81, 20, 1,  '2026-12-14 11:46:24.133'),
(17, 81, 18, 1,  '2026-12-14 11:46:24.150'),
(18, 81, 19, 1,  '2026-12-14 11:46:24.150'),
(19, 89, 20, 1,  '2026-12-16 13:00:38.150'),
(20, 90, 19, 1,  '2026-12-16 13:25:53.107'),
(21, 96, 18, 1,  '2026-12-16 14:33:35.040'),
(22, 98, 19, 1,  '2026-12-16 22:12:17.420');

SET IDENTITY_INSERT TaskMentions OFF;
GO

SELECT * FROM TaskMentions;

SET IDENTITY_INSERT TaskRequiredMembers ON;

INSERT INTO TaskRequiredMembers (Id, TaskId, UserId, HasArrived, ArrivedAt, LastLatitude, LastLongitude, LastAccuracyMeters, LastLocationAt, LastDistanceMeters, LeftLocation)
VALUES
(1,  81, 20, 1, '2026-12-14 09:30:10.583', 33.643431, 73.079008, 10.960000038147, '2026-12-14 09:30:10.583', 100.700482124621, 0),
(2,  81, 18, 0, NULL, NULL, NULL, NULL, NULL, NULL, 0),
(3,  81, 19, 1, '2026-12-14 09:28:53.570', 33.643447, 73.079045, 100, '2026-12-14 09:28:53.570', 99.0560202945816, 0),
(4,  83, 20, 0, NULL, NULL, NULL, NULL, NULL, NULL, 0),
(5,  83, 18, 0, NULL, NULL, NULL, NULL, NULL, NULL, 0),
(6,  83, 19, 0, NULL, NULL, NULL, NULL, NULL, NULL, 0),
(7,  86, 20, 0, NULL, NULL, NULL, NULL, NULL, NULL, 0),
(8,  86, 18, 0, NULL, NULL, NULL, NULL, NULL, NULL, 0),
(9,  86, 19, 0, NULL, NULL, NULL, NULL, NULL, NULL, 0),
(10, 87, 18, 0, NULL, NULL, NULL, NULL, NULL, NULL, 0),
(11, 87, 20, 0, NULL, NULL, NULL, NULL, NULL, NULL, 0),
(12, 87, 19, 0, NULL, NULL, NULL, NULL, NULL, NULL, 0),
(13, 88, 20, 0, NULL, NULL, NULL, NULL, NULL, NULL, 0),
(14, 88, 18, 0, NULL, NULL, NULL, NULL, NULL, NULL, 0),
(15, 88, 19, 0, NULL, NULL, NULL, NULL, NULL, NULL, 0),
(16, 91, 20, 0, NULL, NULL, NULL, NULL, NULL, NULL, 0),
(17, 91, 18, 0, NULL, NULL, NULL, NULL, NULL, NULL, 0),
(18, 91, 19, 0, NULL, NULL, NULL, NULL, NULL, NULL, 0),
(19, 97, 20, 0, NULL, NULL, NULL, NULL, NULL, NULL, 0),
(20, 97, 1,  0, NULL, NULL, NULL, NULL, NULL, NULL, 0),
(21, 97, 19, 0, NULL, NULL, NULL, NULL, NULL, NULL, 0),
(22, 99, 20, 0, NULL, NULL, NULL, NULL, NULL, NULL, 0),
(23, 99, 1,  0, NULL, NULL, NULL, NULL, NULL, NULL, 0),
(24, 99, 18, 0, NULL, NULL, NULL, NULL, NULL, NULL, 0);

SET IDENTITY_INSERT TaskRequiredMembers OFF;
GO

SELECT * FROM TaskRequiredMembers;
SET IDENTITY_INSERT TaskResponses ON;

INSERT INTO TaskResponses (Id, TaskId, UserId, Response, RespondedAt)
VALUES
(2, 43, 19, 'Picked',  '2026-09-27 17:07:06.120'),
(3, 42, 19, 'Ignored', '2026-09-27 17:07:06.120');

SET IDENTITY_INSERT TaskResponses OFF;
GO

SELECT * FROM TaskResponses;


SET IDENTITY_INSERT UserLocations ON;

INSERT INTO UserLocations (Id, UserId, Latitude, Longitude, Accuracy, UpdatedAt)
VALUES
(1, 1,  33.6799217, 73.0248500, 12.50, '2026-09-27 17:07:29.683'),
(2, 18, 33.6938000, 73.0651000, 8.00,  '2026-09-27 17:07:29.683'),
(3, 19, 33.6844000, 73.0479000, 15.20, '2026-09-27 17:07:29.683');

SET IDENTITY_INSERT UserLocations OFF;
GO

SELECT * FROM UserLocations;





SET IDENTITY_INSERT UserSettings ON;

INSERT INTO UserSettings (Id, UserId, NotificationEnabled, DarkModeEnabled, SnoozeMinutes, UpdatedAt)
VALUES
(21, 1,  1, 0, 5,  '2026-12-15 10:48:27.210'),
(22, 18, 1, 0, 10, '2026-11-01 23:35:37.043'),
(23, 19, 1, 0, 5,  '2026-09-27 17:06:46.637');

SET IDENTITY_INSERT UserSettings OFF;
GO

SELECT * FROM UserSettings;
SELECT * FROM dbo.Users;


SELECT COLUMN_NAME, DATA_TYPE, NUMERIC_PRECISION, NUMERIC_SCALE
FROM INFORMATION_SCHEMA.COLUMNS
WHERE TABLE_NAME = 'Users';

ALTER TABLE dbo.Users ALTER COLUMN LastLatitude  float NULL;
ALTER TABLE dbo.Users ALTER COLUMN LastLongitude float NULL;
SELECT Id, Email, LastLatitude, LastLongitude FROM dbo.Users;









SET NOCOUNT ON;

PRINT '--- before -------------------------------------------------';
SELECT COLUMN_NAME, DATA_TYPE, NUMERIC_PRECISION, NUMERIC_SCALE
FROM INFORMATION_SCHEMA.COLUMNS
WHERE TABLE_NAME = 'Users' AND COLUMN_NAME IN ('LastLatitude', 'LastLongitude');

/* Align both columns with the EF model (decimal(9, 6)).
   Values are only rounded, never lost; NULLs stay NULL. */
ALTER TABLE dbo.Users ALTER COLUMN LastLatitude  decimal(9, 6) NULL;
ALTER TABLE dbo.Users ALTER COLUMN LastLongitude decimal(9, 6) NULL;

PRINT '--- after --------------------------------------------------';
SELECT COLUMN_NAME, DATA_TYPE, NUMERIC_PRECISION, NUMERIC_SCALE
FROM INFORMATION_SCHEMA.COLUMNS
WHERE TABLE_NAME = 'Users' AND COLUMN_NAME IN ('LastLatitude', 'LastLongitude');

SELECT Id, Email, LastLatitude, LastLongitude, LastLocationUpdatedAt FROM dbo.Users ORDER BY Id;





-- 1. The rules (one row per recurring series)
SELECT * FROM TaskRecurrences;

-- 2. Only the active ones
SELECT * FROM TaskRecurrences WHERE IsActive = 1;

-- 3. The stopped ones
SELECT * FROM TaskRecurrences WHERE IsActive = 0;

-- 4. All tasks that belong to a recurring series (the occurrences)
SELECT * FROM Tasks WHERE RecurrenceSeriesId IS NOT NULL;

-- 5. One series and all of its occurrences
SELECT * FROM Tasks WHERE RecurrenceSeriesId = 1;      -- change 1 to your series id

-- 6. Personal recurring tasks only
SELECT * FROM TaskRecurrences WHERE GroupId IS NULL;

-- 7. Group recurring tasks only
SELECT * FROM TaskRecurrences WHERE GroupId IS NOT NULL;

-- 8. Weekly / Monthly rules
SELECT * FROM TaskRecurrences WHERE RecurrenceType = 'Weekly';
SELECT * FROM TaskRecurrences WHERE RecurrenceType = 'Monthly';

-- 9. Notifications created for generated occurrences
SELECT * FROM Notifications
WHERE TaskId IN (SELECT Id FROM Tasks WHERE RecurrenceSeriesId IS NOT NULL);

-- 10. Proof the migration is recorded
SELECT * FROM __EFMigrationsHistory WHERE MigrationId LIKE '%Recurrence%';









CREATE TABLE TaskAttachments (
    Id               int IDENTITY(1,1) PRIMARY KEY,
    TaskId           int NOT NULL,
    UploadedBy       int NOT NULL,
    OriginalFileName nvarchar(255) NOT NULL,
    StoredFileName   varchar(255) NOT NULL UNIQUE,
    FileExtension    varchar(20) NOT NULL,
    ContentType      varchar(100) NOT NULL,
    FileSize         bigint NOT NULL,
    FilePath         nvarchar(500) NOT NULL,
    UploadedAt       datetime NOT NULL DEFAULT GETDATE(),
    FOREIGN KEY (TaskId)     REFERENCES Tasks(Id) ON DELETE CASCADE,
    FOREIGN KEY (UploadedBy) REFERENCES Users(Id)
);
GO

CREATE INDEX IX_TaskAttachments_Task_UploadedAt ON TaskAttachments(TaskId, UploadedAt);
CREATE INDEX IX_TaskAttachments_UploadedBy      ON TaskAttachments(UploadedBy);
GO
select * from TaskAttachments





IF NOT EXISTS (SELECT 1 FROM __EFMigrationsHistory WHERE MigrationId = N'20261220171238_AddTaskAttachments')
INSERT INTO __EFMigrationsHistory (MigrationId, ProductVersion)
VALUES (N'20261220171238_AddTaskAttachments', N'9.0.18');



CREATE TABLE TaskComments (
    Id          int IDENTITY(1,1) PRIMARY KEY,
    TaskId      int NOT NULL,
    UserId      int NOT NULL,
    CommentText nvarchar(2000) NOT NULL,
    CreatedAt   datetime NOT NULL DEFAULT GETDATE(),
    UpdatedAt   datetime NULL,
    FOREIGN KEY (TaskId) REFERENCES Tasks(Id) ON DELETE CASCADE,
    FOREIGN KEY (UserId) REFERENCES Users(Id)
);
GO

CREATE INDEX IX_TaskComments_Task_CreatedAt ON TaskComments(TaskId, CreatedAt);
CREATE INDEX IX_TaskComments_UserId ON TaskComments(UserId);
GO


SELECT COUNT(*) FROM TaskComments;

INSERT INTO __EFMigrationsHistory (MigrationId, ProductVersion)
VALUES ('20261221065201_AddTaskComments', '9.0.0');
SELECT COUNT(*) FROM TaskComment;


IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_TaskComments_Task_CreatedAt' AND object_id = OBJECT_ID('TaskComments'))
    CREATE INDEX IX_TaskComments_Task_CreatedAt ON TaskComments (TaskId, CreatedAt);

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_TaskComments_UserId' AND object_id = OBJECT_ID('TaskComments'))
    CREATE INDEX IX_TaskComments_UserId ON TaskComments (UserId);




    SELECT * FROM Notifications WHERE UserId = 1
    select * from Users















    -- ============================================================================
-- FEATURE 8 — NEAREST MEMBER TASK ASSIGNMENT WITH SEQUENTIAL ACCEPTANCE
-- Complete SQL Server script (schema + verification + demo/monitoring queries)
-- ============================================================================
-- Database: TODO LIST FYPTASKS (same DB your API connection string uses)
--
-- IMPORTANT — READ FIRST:
--   If you already ran `dotnet ef database update` (you did — the PMC log
--   showed "Applying migration '20261224192524_AddTaskAssignmentRequests' ...
--   Done."), the three tables ALREADY EXIST and Section 1 will skip them
--   (every CREATE is guarded with IF NOT EXISTS). The script is SAFE to run
--   either way — it never drops or alters existing data.
--
--   Section 1 = schema (identical to the EF migration, index-for-index)
--   Section 2 = verify the schema matches what the engine expects
--   Section 3 = demo / monitoring queries (great for the viva + debugging)
--   Section 4 = reset helpers (clean slate between test rounds)
--   Section 5 = full uninstall (only if ever needed)
--
-- NOTE ON TIME: the backend stores LOCAL time (DateTime.Now convention used
--   across this app), so ResponseDeadline/StartedAt are LOCAL datetime2.
--   The freshness rule compares Users.LastLocationUpdatedAt against
--   TaskAssignment:LocationMaxAgeMinutes (default 5 min) from appsettings.
-- ============================================================================

USE [TODO LIST FYPTASKS];   -- <<< change to your database name if different
GO;

-- ============================================================================
-- SECTION 1 — SCHEMA (idempotent: creates only what is missing)
-- ============================================================================

-- ----------------------------------------------------------------------------
-- 1.1 TaskAssignmentProcesses — ONE per task while the sequential offer
--     queue is running. Statuses: Pending / Assigned / Exhausted / Cancelled.
--     The UNIQUE filtered index on TaskId (WHERE ProcessStatus='Pending') is
--     the database-level guarantee that a task can never have two active
--     assignment processes at the same time (no duplicate offers, ever).
-- ----------------------------------------------------------------------------
IF OBJECT_ID(N'dbo.TaskAssignmentProcesses', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.TaskAssignmentProcesses (
        Id                     INT IDENTITY(1,1) NOT NULL,
        TaskId                 INT               NOT NULL,
        GroupId                INT               NOT NULL,
        CreatedBy              INT               NOT NULL,
        ProcessStatus          VARCHAR(20)       NOT NULL,  -- Pending|Assigned|Exhausted|Cancelled
        CurrentMemberUserId    INT               NULL,      -- who holds the current offer
        CurrentRequestId       INT               NULL,      -- the current offer row
        ResponseTimeoutMinutes INT               NOT NULL,  -- per-process snapshot of the config
        OffersSent             INT               NOT NULL,  -- how many members have been offered
        StartedAt              DATETIME2         NOT NULL,
        CompletedAt            DATETIME2         NULL,
        CancelReason           NVARCHAR(200)     NULL,
        CONSTRAINT PK_TaskAssignmentProcesses PRIMARY KEY (Id),
        CONSTRAINT FK_TaskAssignmentProcesses_Task
            FOREIGN KEY (TaskId) REFERENCES dbo.Tasks (Id) ON DELETE CASCADE,
        CONSTRAINT FK_TaskAssignmentProcesses_CreatedBy
            FOREIGN KEY (CreatedBy) REFERENCES dbo.Users (Id)  -- NoAction: keep history if user deleted
    );

    CREATE INDEX IX_TaskAssignmentProcesses_CreatedBy
        ON dbo.TaskAssignmentProcesses (CreatedBy);

    CREATE INDEX IX_TaskAssignmentProcesses_Group_Status
        ON dbo.TaskAssignmentProcesses (GroupId, ProcessStatus);

    -- THE concurrency gate: one live process per task.
    CREATE UNIQUE INDEX IX_TaskAssignmentProcesses_TaskId
        ON dbo.TaskAssignmentProcesses (TaskId)
        WHERE [ProcessStatus] = 'Pending';

    PRINT 'Created TaskAssignmentProcesses.';
END
GO

-- ----------------------------------------------------------------------------
-- 1.2 TaskAssignmentRequests — the offer history (one row per member offered).
--     Statuses: Pending / Accepted / Declined / TimedOut / Cancelled.
--     The UNIQUE filtered index on ProcessId (WHERE RequestStatus='Pending')
--     is THE privacy/sequential guarantee: SQL Server itself rejects a second
--     pending offer per process — two members can never hold an offer
--     simultaneously, even under a race.
-- ----------------------------------------------------------------------------
IF OBJECT_ID(N'dbo.TaskAssignmentRequests', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.TaskAssignmentRequests (
        Id                  INT IDENTITY(1,1) NOT NULL,
        ProcessId           INT               NOT NULL,
        TaskId              INT               NOT NULL,   -- denormalised for fast "my offers" lookups
        GroupId             INT               NOT NULL,
        OfferedToUserId     INT               NOT NULL,   -- the ONE recipient (privacy by row)
        DistanceInMeters    FLOAT             NOT NULL,   -- real Haversine distance at offer time
        IsSimulatedLocation BIT               NOT NULL,   -- test-data transparency flag (dev GPS sim)
        SequenceNumber      INT               NOT NULL,   -- 1 = nearest, 2 = next nearest, ...
        RequestStatus       VARCHAR(20)       NOT NULL,
        OfferedAt           DATETIME2         NOT NULL,
        ResponseDeadline    DATETIME2         NOT NULL,   -- persisted deadline: survives backend restarts
        RespondedAt         DATETIME2         NULL,
        CONSTRAINT PK_TaskAssignmentRequests PRIMARY KEY (Id),
        CONSTRAINT FK_TaskAssignmentRequests_Process
            FOREIGN KEY (ProcessId) REFERENCES dbo.TaskAssignmentProcesses (Id) ON DELETE CASCADE,
        CONSTRAINT FK_TaskAssignmentRequests_User
            FOREIGN KEY (OfferedToUserId) REFERENCES dbo.Users (Id)  -- NoAction: keep history if user deleted
    );

    CREATE INDEX IX_TaskAssignmentRequests_Process_Seq
        ON dbo.TaskAssignmentRequests (ProcessId, SequenceNumber);

    CREATE INDEX IX_TaskAssignmentRequests_Recipient_Status
        ON dbo.TaskAssignmentRequests (OfferedToUserId, RequestStatus);

    CREATE INDEX IX_TaskAssignmentRequests_TaskId
        ON dbo.TaskAssignmentRequests (TaskId);

    -- THE sequential-offer gate: only ONE pending offer per process.
    CREATE UNIQUE INDEX UX_TaskAssignmentRequests_ActivePerProcess
        ON dbo.TaskAssignmentRequests (ProcessId)
        WHERE [RequestStatus] = 'Pending';

    PRINT 'Created TaskAssignmentRequests.';
END
GO

-- ----------------------------------------------------------------------------
-- 1.3 DevLocationOverrides — DEVELOPMENT-ONLY simulated GPS (one row per
--     test account). Never touches Users.Last* (real GPS). Ignored entirely
--     when GpsSimulation:Enabled=false (production) — the engine simply never
--     reads it. Refreshed by the simulator screen / auto-fill endpoint.
-- ----------------------------------------------------------------------------
IF OBJECT_ID(N'dbo.DevLocationOverrides', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.DevLocationOverrides (
        UserId    INT           NOT NULL,   -- PK = the test account (1:1 with Users)
        Latitude  DECIMAL(9,6)  NOT NULL,
        Longitude DECIMAL(9,6)  NOT NULL,
        Label     NVARCHAR(100) NULL,       -- e.g. 'auto-fill' or a place name
        UpdatedAt DATETIME2     NOT NULL,
        CONSTRAINT PK_DevLocationOverrides PRIMARY KEY (UserId),
        CONSTRAINT FK_DevLocationOverrides_User
            FOREIGN KEY (UserId) REFERENCES dbo.Users (Id)
    );

    PRINT 'Created DevLocationOverrides.';
END
GO

-- ============================================================================
-- SECTION 2 — VERIFY THE SCHEMA (run after Section 1; expect 3 tables)
-- ============================================================================

SELECT  t.name AS TableName,
        c.column_id AS Col,
        c.name AS ColumnName,
        ty.name AS DataType,
        c.max_length,
        c.is_nullable
FROM sys.tables t
JOIN sys.columns c ON c.object_id = t.object_id
JOIN sys.types ty ON ty.user_type_id = c.user_type_id
WHERE t.name IN ('TaskAssignmentProcesses', 'TaskAssignmentRequests', 'DevLocationOverrides')
ORDER BY t.name, c.column_id;

SELECT  i.name AS IndexName, t.name AS TableName, i.is_unique, i.has_filter, i.filter_definition
FROM sys.indexes i
JOIN sys.tables t ON t.object_id = i.object_id
WHERE i.name IN ('IX_TaskAssignmentProcesses_TaskId',
                 'UX_TaskAssignmentRequests_ActivePerProcess')
ORDER BY i.name;
-- Expect BOTH rows: is_unique = 1
--   IX_TaskAssignmentProcesses_TaskId      filter [ProcessStatus] = 'Pending'
--   UX_TaskAssignmentRequests_ActivePerProcess  filter [RequestStatus] = 'Pending'
GO

-- ============================================================================
-- SECTION 3 — DEMO / MONITORING QUERIES (safe SELECTs; run anytime)
-- ============================================================================

-- 3.1 All assignment processes for the group, newest first (the big picture)
SELECT  p.Id            AS ProcessId,
        t.Title         AS Task,
        g.Name          AS [Group],
        u.FirstName + ' ' + u.LastName AS StartedBy,
        p.ProcessStatus,
        p.OffersSent,
        p.ResponseTimeoutMinutes,
        p.StartedAt,
        p.CompletedAt,
        p.CancelReason
FROM dbo.TaskAssignmentProcesses p
JOIN dbo.Tasks      t ON t.Id = p.TaskId
JOIN dbo.GroupsUser g ON g.Id = p.GroupId
JOIN dbo.Users      u ON u.Id = p.CreatedBy
ORDER BY p.StartedAt DESC;

-- 3.2 WHO holds the live offer right now? (the ONLY member who can see it)
SELECT  r.Id                    AS RequestId,
        t.Title                 AS Task,
        ru.FirstName + ' ' + ru.LastName AS CurrentRecipient,
        r.SequenceNumber        AS OfferNo,
        CAST(r.DistanceInMeters AS INT) AS DistanceMeters,
        r.IsSimulatedLocation   AS Simulated,
        r.OfferedAt,
        r.ResponseDeadline,
        DATEDIFF(SECOND, SYSDATETIME(), r.ResponseDeadline) AS SecondsLeft
FROM dbo.TaskAssignmentRequests r
JOIN dbo.TaskAssignmentProcesses p ON p.Id = r.ProcessId
JOIN dbo.Tasks      t  ON t.Id  = r.TaskId
JOIN dbo.Users      ru ON ru.Id = r.OfferedToUserId
WHERE r.RequestStatus = 'Pending' AND p.ProcessStatus = 'Pending'
ORDER BY r.OfferedAt DESC;

-- 3.3 Full offer history for one task — the exact story the creator's
--     status card shows (set @TaskId to a real task id)
DECLARE @TaskId INT = (SELECT TOP (1) Id FROM dbo.Tasks ORDER BY Id DESC);

SELECT  r.SequenceNumber,
        ru.FirstName + ' ' + ru.LastName AS OfferedTo,
        r.RequestStatus,
        CAST(r.DistanceInMeters AS INT) AS DistanceMeters,
        r.IsSimulatedLocation AS Simulated,
        r.OfferedAt,
        r.ResponseDeadline,
        r.RespondedAt,
        DATEDIFF(SECOND, r.OfferedAt, ISNULL(r.RespondedAt, SYSDATETIME())) AS SecondsToRespond
FROM dbo.TaskAssignmentRequests r
JOIN dbo.Users ru ON ru.Id = r.OfferedToUserId
WHERE r.TaskId = @TaskId
ORDER BY r.SequenceNumber;

-- 3.4 PRIVACY AUDIT — prove "only the current recipient holds a notification".
--     Every row returned here must correspond 1:1 with query 3.2. If the
--     shared activity feed ever leaked, this would show extra rows.
SELECT  n.Id, n.UserId, u.FirstName + ' ' + u.LastName AS Holder,
        n.Type, n.TaskId, n.SentAt
FROM dbo.Notifications n
JOIN dbo.Users u ON u.Id = n.UserId
WHERE n.Type IN ('TaskAssignmentOffer', 'TaskAssignmentExhausted')
ORDER BY n.SentAt DESC;

-- 3.5 How the engine sees each member's location freshness
--     (override wins; real GPS must be within @MaxAge minutes)
DECLARE @MaxAge INT = 5;   -- TaskAssignment:LocationMaxAgeMinutes from appsettings

SELECT  u.Id, u.FirstName + ' ' + u.LastName AS Member,
        CASE WHEN o.UserId IS NOT NULL THEN 'SIMULATED'
             WHEN u.LastLatitude IS NULL THEN 'NO GPS'
             WHEN DATEDIFF(MINUTE, u.LastLocationUpdatedAt, SYSDATETIME()) > @MaxAge
                  THEN 'STALE (excluded)'
             ELSE 'FRESH REAL GPS' END          AS EngineView,
        COALESCE(o.Latitude,  u.LastLatitude)  AS LatUsed,
        COALESCE(o.Longitude, u.LastLongitude) AS LngUsed,
        u.LastLocationUpdatedAt
FROM dbo.Users u
LEFT JOIN dbo.DevLocationOverrides o ON o.UserId = u.Id
WHERE u.IsActive = 1
ORDER BY EngineView, Member;

-- 3.6 Simulated test data currently planted (dev only)
SELECT  o.UserId, u.FirstName + ' ' + u.LastName AS TestAccount,
        o.Latitude, o.Longitude, o.Label, o.UpdatedAt
FROM dbo.DevLocationOverrides o
JOIN dbo.Users u ON u.Id = o.UserId
ORDER BY o.UpdatedAt DESC;

GO

-- ============================================================================
-- SECTION 4 — RESET HELPERS (clean slate between demo/test rounds)
-- ============================================================================

-- 4.1 Wipe all assignment runs but keep tasks (requests cascade automatically)
-- EXEC the block below to clear history:
/*
BEGIN TRY
    DELETE FROM dbo.TaskAssignmentRequests;   -- offer history
    DELETE FROM dbo.TaskAssignmentProcesses;  -- process rows
    PRINT 'Assignment history cleared.';
END TRY
BEGIN CATCH
    PRINT 'Could not clear: ' + ERROR_MESSAGE();
END CATCH;
*/

-- 4.2 Remove ALL simulated GPS (everyone falls back to real GPS immediately)
-- DELETE FROM dbo.DevLocationOverrides;

-- 4.3 Remove offer/exhausted alerts if a test left any behind (privacy sweep)
-- DELETE FROM dbo.Notifications WHERE Type IN ('TaskAssignmentOffer', 'TaskAssignmentExhausted');

GO

-- ============================================================================
-- SECTION 5 — FULL UNINSTALL (mirror of the EF migration Down(); ONLY if you
-- ever need to remove the feature schema completely. Data is lost.)
-- ============================================================================
/*
DROP TABLE IF EXISTS dbo.DevLocationOverrides;
DROP TABLE IF EXISTS dbo.TaskAssignmentRequests;
DROP TABLE IF EXISTS dbo.TaskAssignmentProcesses;
*/
GO







SELECT t.Id, t.Title, t.CreatedBy, t.AssignedTo, t.Status,
       p.ProcessStatus, p.CurrentMemberUserId, p.CurrentRequestId
FROM Tasks t
LEFT JOIN TaskAssignmentProcesses p ON p.TaskId = t.Id
WHERE t.Title = 'go to saddar';










-- ============================================================
-- 1. TaskAssignmentProcesses
--    One row per sequential nearest-member workflow on a task.
-- ============================================================
CREATE TABLE TaskAssignmentProcesses (
    Id INT IDENTITY(1,1) PRIMARY KEY,
    TaskId INT NOT NULL,
    GroupId INT NOT NULL,
    CreatedBy INT NOT NULL,
    ProcessStatus VARCHAR(20) NOT NULL DEFAULT 'Pending',
        -- Allowed: 'Pending', 'Assigned', 'Exhausted', 'Cancelled'
    CurrentMemberUserId INT NULL,       -- Currently selected nearest member
    CurrentRequestId INT NULL,          -- Active TaskAssignmentRequests.Id
    ResponseTimeoutMinutes INT NOT NULL DEFAULT 2,
    OffersSent INT NOT NULL DEFAULT 0,
    StartedAt DATETIME NOT NULL DEFAULT GETDATE(),
    CompletedAt DATETIME NULL,
    CancelReason NVARCHAR(255) NULL,

    CONSTRAINT FK_TaskAssignmentProcesses_Task
        FOREIGN KEY (TaskId) REFERENCES Tasks(Id) ON DELETE CASCADE,
    CONSTRAINT CK_TaskAssignmentProcesses_Status
        CHECK (ProcessStatus IN ('Pending', 'Assigned', 'Exhausted', 'Cancelled'))
);

-- Guarantees only ONE active ('Pending') process per task at a time
CREATE UNIQUE INDEX UX_TaskAssignmentProcesses_ActiveTask
ON TaskAssignmentProcesses (TaskId)
WHERE ProcessStatus = 'Pending';

CREATE INDEX IX_TaskAssignmentProcesses_GroupId
ON TaskAssignmentProcesses (GroupId);


-- ============================================================
-- 2. TaskAssignmentRequests
--    One row per private offer sent to ONE member (full history).
-- ============================================================
CREATE TABLE TaskAssignmentRequests (
    Id INT IDENTITY(1,1) PRIMARY KEY,
    ProcessId INT NOT NULL,
    TaskId INT NOT NULL,
    GroupId INT NOT NULL,
    OfferedToUserId INT NOT NULL,       -- Member who received this offer
    DistanceInMeters FLOAT NOT NULL,
    IsSimulatedLocation BIT NOT NULL DEFAULT 0,
    SequenceNumber INT NOT NULL,        -- 1 = nearest, 2 = next nearest, ...
    RequestStatus VARCHAR(20) NOT NULL DEFAULT 'Pending',
        -- Allowed: 'Pending', 'Accepted', 'Declined', 'TimedOut', 'Cancelled'
    OfferedAt DATETIME NOT NULL DEFAULT GETDATE(),
    ResponseDeadline DATETIME NOT NULL, -- Server-enforced expiry timestamp
    RespondedAt DATETIME NULL,

    CONSTRAINT FK_TaskAssignmentRequests_Process
        FOREIGN KEY (ProcessId) REFERENCES TaskAssignmentProcesses(Id) ON DELETE CASCADE,
    CONSTRAINT CK_TaskAssignmentRequests_Status
        CHECK (RequestStatus IN ('Pending', 'Accepted', 'Declined', 'TimedOut', 'Cancelled'))
);

-- Fast lookup for member's active offers & timeout sweep
CREATE INDEX IX_TaskAssignmentRequests_MemberStatus
ON TaskAssignmentRequests (OfferedToUserId, RequestStatus);

CREATE INDEX IX_TaskAssignmentRequests_PendingDeadline
ON TaskAssignmentRequests (RequestStatus, ResponseDeadline)
WHERE RequestStatus = 'Pending';

CREATE INDEX IX_TaskAssignmentRequests_TaskId
ON TaskAssignmentRequests (TaskId);


SELECT
    t.Id AS TaskId,
    t.Title,
    t.CreatedBy,
    t.AssignedTo,
    t.Status AS TaskStatus,
    p.ProcessStatus,
    p.CurrentMemberUserId,
    p.OffersSent,
    p.ResponseTimeoutMinutes,
    p.StartedAt,
    p.CompletedAt
FROM Tasks t
INNER JOIN TaskAssignmentProcesses p ON p.TaskId = t.Id
ORDER BY p.StartedAt DESC;



SELECT
    r.TaskId,
    r.SequenceNumber AS Attempt,
    r.OfferedToUserId AS MemberId,
    u.FirstName + ' ' + u.LastName AS MemberName,
    ROUND(r.DistanceInMeters, 0) AS DistanceMeters,
    r.IsSimulatedLocation,
    r.RequestStatus,
    r.OfferedAt,
    r.ResponseDeadline,
    r.RespondedAt
FROM TaskAssignmentRequests r
LEFT JOIN Users u ON u.Id = r.OfferedToUserId
WHERE r.TaskId = 118 -- replace with your TaskId
ORDER BY r.SequenceNumber;


SELECT
    t.Id AS TaskId,
    t.Title,
    t.CreatedBy AS CreatorUserId,
    COALESCE(t.AssignedTo, p.CurrentMemberUserId) AS OnlyVisibleMemberUserId
FROM Tasks t
INNER JOIN TaskAssignmentProcesses p ON p.TaskId = t.Id;






SELECT TOP 10 Id, TaskId, UserId, Type, Message, IsRead, SentAt
FROM Notifications
WHERE Type IN ('TaskAssignmentOffer', 'TaskAssignmentExhausted')
ORDER BY SentAt DESC;








CREATE TABLE dbo.TaskPreferences
(
    Id              INT           IDENTITY(1,1) NOT NULL,
    UserId          INT           NOT NULL,
    Priority        NVARCHAR(20)  NOT NULL DEFAULT (N'Medium'),
    ReminderEnabled BIT           NOT NULL DEFAULT (0),
    TaskType        NVARCHAR(20)  NOT NULL DEFAULT (N'Personal'),
    IsActive        BIT           NOT NULL DEFAULT (1),
    CreatedAt       DATETIME2(0)  NOT NULL DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT PK_TaskPreferences PRIMARY KEY CLUSTERED (Id)
);

CREATE INDEX IX_TaskPreferences_UserId_IsActive  ON dbo.TaskPreferences (UserId, IsActive);
CREATE INDEX IX_TaskPreferences_UserId_CreatedAt ON dbo.TaskPreferences (UserId, CreatedAt DESC);


ALTER TABLE Tasks
ADD Priority NVARCHAR(20) NOT NULL DEFAULT 'Medium';
GO


-- 2) sirf Low / Medium / High allow karo
ALTER TABLE Tasks
ADD CONSTRAINT CK_Tasks_Priority
CHECK (Priority IN ('Low', 'Medium', 'High'));
GO

-- 3) sorting ke liye index
CREATE INDEX IX_Tasks_Priority
ON Tasks (GroupId, Priority, DueDate);
GO










USE [TodoListSmartAlertsTask];
GO

IF COL_LENGTH('dbo.Tasks', 'Priority') IS NULL
BEGIN
    ALTER TABLE dbo.Tasks
        ADD Priority NVARCHAR(20) NOT NULL
            CONSTRAINT DF_Tasks_Priority DEFAULT (N'Medium');
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.check_constraints
               WHERE name = 'CK_Tasks_Priority'
                 AND parent_object_id = OBJECT_ID('dbo.Tasks'))
BEGIN
    ALTER TABLE dbo.Tasks
        ADD CONSTRAINT CK_Tasks_Priority
        CHECK (Priority IN (N'Low', N'Medium', N'High'));
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes
               WHERE name = 'IX_Tasks_Priority'
                 AND object_id = OBJECT_ID('dbo.Tasks'))
BEGIN
    CREATE INDEX IX_Tasks_Priority ON dbo.Tasks (GroupId, Priority, DueDate);
END
GO









/* ==========================================
   TASK PRIORITY — BASIC SCRIPT
   Database : TodoListSmartAlertsTask
   SSMS -> New Query -> paste -> F5
   ========================================== */

USE [TodoListSmartAlertsTask];
GO

-- 1) COLUMN (purane tasks khud 'Medium' ban jayenge)
IF COL_LENGTH('dbo.Tasks', 'Priority') IS NULL
    ALTER TABLE dbo.Tasks
    ADD Priority NVARCHAR(20) NOT NULL DEFAULT 'Medium';
GO


-- 2) CHECK (optional)
IF NOT EXISTS (SELECT 1 FROM sys.check_constraints
               WHERE name = 'CK_Tasks_Priority')
    ALTER TABLE dbo.Tasks
    ADD CONSTRAINT CK_Tasks_Priority
    CHECK (Priority IN ('Low', 'Medium', 'High'));
GO


-- 3) INDEX (optional)
IF NOT EXISTS (SELECT 1 FROM sys.indexes
               WHERE name = 'IX_Tasks_Priority'
                 AND object_id = OBJECT_ID('dbo.Tasks'))
    CREATE INDEX IX_Tasks_Priority
    ON dbo.Tasks (GroupId, Priority, DueDate);
GO


-- 4) CHECK RESULT
SELECT TOP 10 Id, Title, Priority, Status
FROM   dbo.Tasks
ORDER BY Id DESC;
GO



ALTER TABLE dbo.Tasks ADD Priority NVARCHAR(20) NOT NULL DEFAULT 'Medium';
GO

SELECT TOP 10 Id, Title, Priority, Status FROM dbo.Tasks ORDER BY Id DESC;
GO


SELECT TOP 10 Id, Title, Priority, Status
FROM dbo.Tasks
ORDER BY Id DESC;
GO

SELECT name, is_nullable
FROM sys.columns
WHERE object_id = OBJECT_ID('dbo.Tasks') AND name = 'Priority';
GO






CREATE TABLE dbo.TaskDependencyLogs
(
    Id                 INT IDENTITY(1,1) PRIMARY KEY,
    TaskId             INT           NOT NULL,
    DependsOnTaskId    INT           NOT NULL,
    PrerequisiteTitle  NVARCHAR(300) NOT NULL,
    PrerequisiteStatus NVARCHAR(20)  NULL,
    Action             VARCHAR(40)   NOT NULL,
    Reason             NVARCHAR(400) NULL,
    CreatedBy          INT           NULL,
    CreatedAt          DATETIME      NOT NULL DEFAULT GETDATE()
);
GO

SELECT TOP 5 * FROM dbo.TaskDependencyLogs;
GO


SELECT Id, Title, Priority, Status, DueDate, CreatedAt
FROM Tasks
WHERE GroupId IS NOT NULL
ORDER BY CreatedAt DESC;



USE TodoListSmartAlertsTask;
GO
--check the task priority of group task--
SELECT Id, Title, Priority, Status, DueDate, CreatedAt
FROM dbo.Tasks
WHERE GroupId IS NOT NULL
ORDER BY CreatedAt DESC;

--check the task priority of group &personal task--

SELECT Id, Title, Priority, Status, DueDate, CreatedAt, GroupId,
       CASE WHEN GroupId IS NULL THEN 'Personal' ELSE 'Group' END AS TaskType
FROM dbo.Tasks
ORDER BY CreatedAt DESC;
select *from ContactRequests
select * from PersonalContacts where UserId =1;







SELECT Id, GroupId, Name, Phone, Role, IsTemporary, AddedAt
FROM dbo.GroupMembers
WHERE UserId IS NULL
ORDER BY AddedAt DESC;



UPDATE dbo.GroupMembers
SET IsTemporary = 0,
    Role = 'Member',
    ExpiresAtUtc = NULL
WHERE Id = 63;


SELECT Id, Name, Phone, Role, IsTemporary, ExpiresAtUtc
FROM dbo.GroupMembers
WHERE Id = 63;


SELECT DATEADD(HOUR, 5, SYSUTCDATETIME()) AS PakistanTime;

SELECT Id, FirstName, LastName, Email, PhoneNumber
FROM dbo.Users
WHERE PhoneNumber = '03331111111';


UPDATE dbo.GroupMembers
SET UserId = 21
WHERE Id = 63;


SELECT Id, Name, Phone, UserId, Role, IsTemporary, ExpiresAtUtc
FROM dbo.GroupMembers
WHERE Id = 63;