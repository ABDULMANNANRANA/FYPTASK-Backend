using System;
using System.Collections.Generic;
using Microsoft.EntityFrameworkCore;
using TODOLISTAPI.Services;

namespace TODOLISTAPI.Models;

public partial class TodoSmartAlertsContext : DbContext
{
    public TodoSmartAlertsContext()
    {
    }

    public TodoSmartAlertsContext(DbContextOptions<TodoSmartAlertsContext> options)
        : base(options)
    {
    }

    public virtual DbSet<ForwardedTask> ForwardedTasks { get; set; }

    public virtual DbSet<GroupMember> GroupMembers { get; set; }

    public virtual DbSet<GroupsUser> GroupsUsers { get; set; }

    public virtual DbSet<Notification> Notifications { get; set; }

    public virtual DbSet<ContactRequest> ContactRequests { get; set; }

    public virtual DbSet<PersonalContact> PersonalContacts { get; set; }

    // VIP Persons Management — a user's own private saved-people list.
    // See Models/VipPerson.cs and Controllers/VipPersonController.cs.
    public virtual DbSet<VipPerson> VipPersons { get; set; }

    public virtual DbSet<SnoozeLog> SnoozeLogs { get; set; }

    public virtual DbSet<Task> Tasks { get; set; }

    // Task Attachments (images / PDFs on personal and group tasks).
    public virtual DbSet<TaskAttachment> TaskAttachments { get; set; }

    // Task Comments (discussion on personal and group tasks).
    public virtual DbSet<TaskComment> TaskComments { get; set; }

    public virtual DbSet<TaskMention> TaskMentions { get; set; }

    // Custom Task Privacy & Visibility Management — the "Selected
    // People" audience list. See Models/TaskVisibilityUser.cs and
    // Services/TaskVisibilityAccess.cs.
    public virtual DbSet<TaskVisibilityUser> TaskVisibilityUsers { get; set; }

    public virtual DbSet<TaskRecurrence> TaskRecurrences { get; set; }

    public virtual DbSet<TaskRequiredMember> TaskRequiredMembers { get; set; }

    public virtual DbSet<TaskDemoTrip> TaskDemoTrips { get; set; }

    public virtual DbSet<TaskDemoTripMember> TaskDemoTripMembers { get; set; }

    public virtual DbSet<TaskResponse> TaskResponses { get; set; }

    // Task Dependencies (Task 4) — one common table for personal
    // and group task prerequisites. See Models/TaskDependency.cs.
    public virtual DbSet<TaskDependency> TaskDependencies { get; set; }

    /// <summary>History of dependency links removed automatically (see TaskDependencyLog).</summary>
    public virtual DbSet<TaskDependencyLog> TaskDependencyLogs { get; set; }

    // Group Attendance — sessions + per-member records. See
    // Models/AttendanceSession.cs / AttendanceRecord.cs.
    public virtual DbSet<AttendanceSession> AttendanceSessions { get; set; }

    public virtual DbSet<AttendanceRecord> AttendanceRecords { get; set; }

    public virtual DbSet<User> Users { get; set; }

    public virtual DbSet<UserLocation> UserLocations { get; set; }

    public virtual DbSet<UserSetting> UserSettings { get; set; }

    // Task Preferences (Settings -> Preferences -> Task Preferences).
    // Per-user default priority / reminder / task type. See
    // Models/TaskPreference.cs and Controllers/TaskPreferenceController.cs.
    public virtual DbSet<TaskPreference> TaskPreferences { get; set; }

    // Nearest-member assignment (Feature 8) — sequential offer queue
    // for group tasks. See Models/TaskAssignmentProcess.cs /
    // TaskAssignmentRequest.cs and Services/TaskAssignmentService.cs.
    public virtual DbSet<TaskAssignmentProcess> TaskAssignmentProcesses { get; set; }

    public virtual DbSet<TaskAssignmentRequest> TaskAssignmentRequests { get; set; }

    // Development-only GPS simulation overrides (Feature 8 test aid).
    // Never replaces real GPS; only read while GpsSimulation:Enabled.
    public virtual DbSet<DevLocationOverride> DevLocationOverrides { get; set; }

    // Firebase Cloud Messaging device tokens (one row per user+device).
    // See Models/DeviceToken.cs and Services/Push/PushNotificationService.cs.
    public virtual DbSet<DeviceToken> DeviceTokens { get; set; }

    protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
    {
        if (optionsBuilder.IsConfigured)
        {
            return;
        }

        var connectionString = Environment.GetEnvironmentVariable(
            "ConnectionStrings__DefaultConnection");

        if (!string.IsNullOrWhiteSpace(connectionString))
        {
            optionsBuilder.UseSqlServer(connectionString);
        }
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<ForwardedTask>(entity =>
        {
            entity.HasKey(e => e.Id).HasName("PK__Forwarde__3214EC075A61EDB1");

            entity.Property(e => e.ForwardedAt)
                .HasDefaultValueSql("(DATEADD(HOUR, 5, GETUTCDATE()))")
                .HasColumnType("datetime");

            entity.HasOne(d => d.ForwardedByNavigation).WithMany(p => p.ForwardedTaskForwardedByNavigations)
                .HasForeignKey(d => d.ForwardedBy)
                .OnDelete(DeleteBehavior.ClientSetNull)
                .HasConstraintName("FK_Forwarded_By");

            entity.HasOne(d => d.ForwardedToNavigation).WithMany(p => p.ForwardedTaskForwardedToNavigations)
                .HasForeignKey(d => d.ForwardedTo)
                .OnDelete(DeleteBehavior.ClientSetNull)
                .HasConstraintName("FK_Forwarded_To");

            entity.HasOne(d => d.OriginalTask).WithMany(p => p.ForwardedTasks)
                .HasForeignKey(d => d.OriginalTaskId)
                .HasConstraintName("FK_Forwarded_Task");
        });


        //modelBuilder.Entity<GroupMember>(entity =>
        //{
        //    entity.HasKey(e => e.Id).HasName("PK__GroupMem__3214EC0784E9E556");

        //    entity.Property(e => e.AddedAt)
        //        .HasDefaultValueSql("(DATEADD(HOUR, 5, GETUTCDATE()))")
        //        .HasColumnType("datetime");
        //    entity.Property(e => e.Name)
        //        .HasMaxLength(150)
        //        .IsUnicode(false);
        //    entity.Property(e => e.Phone)
        //        .HasMaxLength(20)
        //        .IsUnicode(false);
        //    entity.Property(e => e.Role)
        //        .HasMaxLength(10)
        //        .IsUnicode(false)
        //        .HasDefaultValue("Member");

        //    entity.HasOne(d => d.Group).WithMany(p => p.GroupMembers)
        //        .HasForeignKey(d => d.GroupId)
        //        .HasConstraintName("FK_GroupMembers_Group");

        //    entity.HasOne(d => d.User).WithMany(p => p.GroupMembers)
        //        .HasForeignKey(d => d.UserId)
        //        .HasConstraintName("FK_GroupMembers_User");
        //});

        modelBuilder.Entity<GroupMember>(entity =>
        {
            entity.HasKey(e => e.Id).HasName("PK__GroupMem__3214EC0784E9E556");

            entity.Property(e => e.AddedAt)
                .HasDefaultValueSql("(DATEADD(HOUR, 5, GETUTCDATE()))")
                .HasColumnType("datetime");
            entity.Property(e => e.Name)
                .HasMaxLength(150)
                .IsUnicode(false);
            entity.Property(e => e.Phone)
                .HasMaxLength(20)
                .IsUnicode(false);
            entity.Property(e => e.Role)
                .HasMaxLength(10)
                .IsUnicode(false)
                .HasDefaultValue("Member");


            // -------- TEMPORARY MEMBERSHIP --------
            // Default 0 keeps every pre-existing row permanent without a
            // data update; the DB default also protects inserts that do
            // not set the column (e.g. the old AddMember path).
            entity.Property(e => e.IsTemporary)
                .HasDefaultValue(false);

            // Nullable on purpose: NULL == "never expires".
            // Matches the datetime type used by AddedAt so SQL Server does
            // not have to implicitly convert on comparison.
            entity.Property(e => e.ExpiresAtUtc)
                .HasColumnType("datetime");

            entity.Property(e => e.AddedBy);

            // Sweeper probe: only rows that actually have an expiry.
            entity.HasIndex(e => new { e.ExpiresAtUtc })
                .HasDatabaseName("IX_GroupMembers_ExpiresAtUtc")
                .HasFilter("[ExpiresAtUtc] IS NOT NULL");


            entity.HasOne(d => d.Group).WithMany(p => p.GroupMembers)
                .HasForeignKey(d => d.GroupId)
                .HasConstraintName("FK_GroupMembers_Group");

            entity.HasOne(d => d.User).WithMany(p => p.GroupMembers)
                .HasForeignKey(d => d.UserId)
                .HasConstraintName("FK_GroupMembers_User");
        });

        modelBuilder.Entity<GroupsUser>(entity =>
        {
            entity.HasKey(e => e.Id).HasName("PK__GroupsUs__3214EC0767F16719");

            entity.ToTable("GroupsUser");

            entity.Property(e => e.CreatedAt)
                .HasDefaultValueSql("(DATEADD(HOUR, 5, GETUTCDATE()))")
                .HasColumnType("datetime");
            entity.Property(e => e.Name)
                .HasMaxLength(150)
                .IsUnicode(false);

            entity.HasOne(d => d.CreatedByNavigation).WithMany(p => p.GroupsUsers)
                .HasForeignKey(d => d.CreatedBy)
                .OnDelete(DeleteBehavior.ClientSetNull)
                .HasConstraintName("FK_GroupsUser_CreatedBy");
        });

        modelBuilder.Entity<Notification>(entity =>
        {
            entity.HasKey(e => e.Id).HasName("PK__Notifica__3214EC07EB8250D3");

            entity.Property(e => e.Message).IsUnicode(false);
            entity.Property(e => e.SentAt)
                .HasDefaultValueSql("(DATEADD(HOUR, 5, GETUTCDATE()))")
                .HasColumnType("datetime");
            entity.Property(e => e.Type)
                .HasMaxLength(30)
                .IsUnicode(false);

            entity.HasOne(d => d.Sender).WithMany(p => p.NotificationSenders)
                .HasForeignKey(d => d.SenderId)
                .HasConstraintName("FK_Notifications_Sender");

            // TaskId is nullable since group attendance (attendance
            // notifications carry AttendanceSessionId instead). The FK
            // keeps CASCADE — exactly as it was when the column was
            // required — so deleting a task still removes its
            // notifications at the database level; attendance rows
            // (TaskId NULL) are simply unaffected by it.
            entity.HasOne(d => d.Task).WithMany(p => p.Notifications)
                .HasForeignKey(d => d.TaskId)
                .OnDelete(DeleteBehavior.Cascade)
                .HasConstraintName("FK_Notifications_Task");

            entity.HasOne(d => d.AttendanceSession).WithMany(p => p.Notifications)
                .HasForeignKey(d => d.AttendanceSessionId)
                .OnDelete(DeleteBehavior.Cascade)
                .HasConstraintName("FK_Notifications_AttendanceSession");

            entity.HasIndex(e => e.AttendanceSessionId)
                .HasDatabaseName("IX_Notifications_AttendanceSessionId");

            entity.HasOne(d => d.User).WithMany(p => p.NotificationUsers)
                .HasForeignKey(d => d.UserId)
                .OnDelete(DeleteBehavior.ClientSetNull)
                .HasConstraintName("FK_Notifications_User");
        });

        // ---- Task dependency history (auto-removed links) ----
        // Simple standalone table: no navigation properties on purpose,
        // so history rows survive a task being deleted later.
        modelBuilder.Entity<TaskDependencyLog>(entity =>
        {
            entity.HasKey(e => e.Id);

            entity.Property(e => e.Action)
                .HasMaxLength(40)
                .IsUnicode(false);
            entity.Property(e => e.PrerequisiteStatus)
                .HasMaxLength(20)
                .IsUnicode(false);
            entity.Property(e => e.PrerequisiteTitle)
                .HasMaxLength(300)
                .IsUnicode(false);
            entity.Property(e => e.Reason)
                .HasMaxLength(400)
                .IsUnicode(false);
            entity.Property(e => e.CreatedAt)
                .HasDefaultValueSql("(DATEADD(HOUR, 5, GETUTCDATE()))")
                .HasColumnType("datetime");

            entity.HasIndex(e => e.TaskId);
        });

        modelBuilder.Entity<SnoozeLog>(entity =>
        {
            entity.HasKey(e => e.Id).HasName("PK__SnoozeLo__3214EC07D8C584B4");

            entity.Property(e => e.SnoozedAt)
                .HasDefaultValueSql("(DATEADD(HOUR, 5, GETUTCDATE()))")
                .HasColumnType("datetime");
            entity.Property(e => e.WakeAt).HasColumnType("datetime");

            entity.HasOne(d => d.Task).WithMany(p => p.SnoozeLogs)
                .HasForeignKey(d => d.TaskId)
                .HasConstraintName("FK_Snooze_Task");

            entity.HasOne(d => d.User).WithMany(p => p.SnoozeLogs)
                .HasForeignKey(d => d.UserId)
                .OnDelete(DeleteBehavior.ClientSetNull)
                .HasConstraintName("FK_Snooze_User");
        });

        modelBuilder.Entity<Task>(entity =>
        {
            entity.HasKey(e => e.Id).HasName("PK__Tasks__3214EC07FA8CA435");

            entity.ToTable(tb => tb.HasTrigger("trg_Tasks_UpdatedAt"));

            entity.Property(e => e.CreatedAt)
                .HasDefaultValueSql("(DATEADD(HOUR, 5, GETUTCDATE()))")
                .HasColumnType("datetime");
            entity.Property(e => e.Description).IsUnicode(false);
            entity.Property(e => e.GeofenceEnabled).HasDefaultValue(true);
            entity.Property(e => e.GeofenceRadiusMeters).HasDefaultValue(200);
            entity.Property(e => e.IsGroupArrival).HasDefaultValue(false);
            entity.Property(e => e.GroupArrivalStatus).HasMaxLength(30);
            entity.Property(e => e.DestinationName).HasMaxLength(300);
            entity.Property(e => e.DestinationAddress).HasMaxLength(500);
            entity.Property(e => e.ArrivalNotified).HasDefaultValue(false);
            entity.Property(e => e.IsTimeBased).HasDefaultValue(true);
            entity.Property(e => e.Latitude).HasColumnType("decimal(10, 7)");
            entity.Property(e => e.Longitude).HasColumnType("decimal(10, 7)");

            // -------- GROUP ARRIVAL — building / floor / destination stages --------
            // Independent of the monitoring-radius columns above. Null
            // Building/Destination coordinates mean "not configured" —
            // every pre-existing arrival task has null here and stages
            // 2-4 are simply inert for it.
            entity.Property(e => e.BuildingLatitude).HasColumnType("decimal(10, 7)");
            entity.Property(e => e.BuildingLongitude).HasColumnType("decimal(10, 7)");
            entity.Property(e => e.BuildingGeofenceRadiusMeters).HasDefaultValue(50);
            entity.Property(e => e.BuildingAltitudeMeters).HasColumnType("decimal(7, 2)");
            entity.Property(e => e.DestinationLatitude).HasColumnType("decimal(10, 7)");
            entity.Property(e => e.DestinationLongitude).HasColumnType("decimal(10, 7)");
            entity.Property(e => e.DestinationGeofenceRadiusMeters).HasDefaultValue(25);
            entity.Property(e => e.DestinationArrivalNotified).HasDefaultValue(false);
            entity.Property(e => e.FloorLabel).HasMaxLength(100);

            entity.Property(e => e.Status)
                .HasMaxLength(20)
                .IsUnicode(false)
                .HasDefaultValue("Pending");
            entity.Property(e => e.Title)
                .HasMaxLength(300)
                .IsUnicode(false);
            entity.Property(e => e.UpdatedAt)
                .HasDefaultValueSql("(DATEADD(HOUR, 5, GETUTCDATE()))")
                .HasColumnType("datetime");

            // -------- TASK PRIORITY (personal AND group tasks) --------
            // Low / Medium / High, default Medium so every pre-existing
            // row keeps its old behaviour. Column added by
            // database/TaskPriority.sql (no EF migration).
            entity.Property(e => e.Priority)
                .HasMaxLength(20)
                .IsUnicode(false)
                .IsRequired()
                .HasDefaultValue(TaskPriorityOptions.Medium);

            // -------- TASK VISIBILITY (personal AND group tasks) --------
            // Everyone / MyGroups / Selected, default Selected (= today's
            // behaviour, zero widening) so every pre-existing row keeps
            // its old behaviour. Unlike Priority's check constraint (a
            // raw, untracked SQL script), this one is also declared here
            // so the EF model and the database can never drift apart.
            entity.Property(e => e.Visibility)
                .HasMaxLength(20)
                .IsUnicode(false)
                .IsRequired()
                .HasDefaultValue(TaskVisibilityOptions.Selected);

            entity.ToTable(tb => tb.HasCheckConstraint(
                "CK_Tasks_Visibility",
                "[Visibility] IN ('Everyone','MyGroups','Selected')"));

            entity.HasOne(d => d.AssignedToNavigation).WithMany(p => p.TaskAssignedToNavigations)
                .HasForeignKey(d => d.AssignedTo)
                .HasConstraintName("FK_Tasks_AssignedTo");

            entity.HasOne(d => d.CreatedByNavigation).WithMany(p => p.TaskCreatedByNavigations)
                .HasForeignKey(d => d.CreatedBy)
                .OnDelete(DeleteBehavior.ClientSetNull)
                .HasConstraintName("FK_Tasks_CreatedBy");

            entity.HasOne(d => d.Group).WithMany(p => p.Tasks)
                .HasForeignKey(d => d.GroupId)
                .OnDelete(DeleteBehavior.SetNull)
                .HasConstraintName("FK_Tasks_Group");

            // -------- RECURRING TASKS --------
            // Both columns are nullable, so no existing row changes.
            entity.HasIndex(e => new { e.RecurrenceSeriesId, e.OccurrenceDate })
                .IsUnique()
                .HasDatabaseName("UX_Tasks_Recurrence_Occurrence")
                .HasFilter("[RecurrenceSeriesId] IS NOT NULL AND [OccurrenceDate] IS NOT NULL");

            entity.HasIndex(e => e.RecurrenceSeriesId)
                .HasDatabaseName("IX_Tasks_RecurrenceSeriesId");

            entity.HasOne(d => d.RecurrenceSeries).WithMany(p => p.Tasks)
                .HasForeignKey(d => d.RecurrenceSeriesId)
                .OnDelete(DeleteBehavior.SetNull)
                .HasConstraintName("FK_Tasks_RecurrenceSeries");
        });

        modelBuilder.Entity<TaskRecurrence>(entity =>
        {
            entity.HasKey(e => e.Id).HasName("PK_TaskRecurrences");

            entity.ToTable("TaskRecurrences");

            entity.Property(e => e.RecurrenceType)
                .HasMaxLength(20)
                .IsUnicode(false)
                .IsRequired();

            entity.Property(e => e.DaysOfWeek)
                .HasMaxLength(20)
                .IsUnicode(false);

            entity.Property(e => e.Title)
                .HasMaxLength(300)
                .IsUnicode(false)
                .IsRequired();

            entity.Property(e => e.Description).IsUnicode(false);

            entity.Property(e => e.Latitude).HasColumnType("decimal(10, 7)");
            entity.Property(e => e.Longitude).HasColumnType("decimal(10, 7)");
            entity.Property(e => e.GeofenceRadiusMeters).HasDefaultValue(200);
            entity.Property(e => e.GeofenceEnabled).HasDefaultValue(true);
            entity.Property(e => e.IsTimeBased).HasDefaultValue(true);
            entity.Property(e => e.IsActive).HasDefaultValue(true);

            entity.Property(e => e.CreatedAt)
                .HasDefaultValueSql("(DATEADD(HOUR, 5, GETUTCDATE()))")
                .HasColumnType("datetime");
            entity.Property(e => e.UpdatedAt)
                .HasDefaultValueSql("(DATEADD(HOUR, 5, GETUTCDATE()))")
                .HasColumnType("datetime");
            entity.Property(e => e.StoppedAt).HasColumnType("datetime");

            // One rule per series owner: keeps "stop"/"resume" fast without
            // constraining how a series may evolve.
            entity.HasIndex(e => new { e.GroupId, e.IsActive })
                .HasDatabaseName("IX_TaskRecurrences_Group_Active");

            entity.HasIndex(e => new { e.CreatedBy, e.AssignedTo })
                .HasDatabaseName("IX_TaskRecurrences_Owner");

            entity.HasOne(d => d.Group)
                .WithMany()
                .HasForeignKey(d => d.GroupId)
                .OnDelete(DeleteBehavior.SetNull)
                .HasConstraintName("FK_TaskRecurrences_Group");

            entity.HasOne(d => d.CreatedByNavigation)
                .WithMany()
                .HasForeignKey(d => d.CreatedBy)
                .OnDelete(DeleteBehavior.ClientSetNull)
                .HasConstraintName("FK_TaskRecurrences_CreatedBy");
        });

        modelBuilder.Entity<TaskMention>(entity =>
        {
            entity.HasKey(e => e.Id).HasName("PK__TaskMent__3214EC0723C30B6C");

            entity.HasIndex(e => new { e.TaskId, e.MentionedUserId }, "UQ_TaskMention").IsUnique();

            entity.Property(e => e.MentionedAt)
                .HasDefaultValueSql("(DATEADD(HOUR, 5, GETUTCDATE()))")
                .HasColumnType("datetime");

            entity.HasOne(d => d.MentionedByNavigation).WithMany(p => p.TaskMentionMentionedByNavigations)
                .HasForeignKey(d => d.MentionedBy)
                .OnDelete(DeleteBehavior.ClientSetNull)
                .HasConstraintName("FK_TaskMentions_MentionedBy");

            entity.HasOne(d => d.MentionedUser).WithMany(p => p.TaskMentionMentionedUsers)
                .HasForeignKey(d => d.MentionedUserId)
                .OnDelete(DeleteBehavior.ClientSetNull)
                .HasConstraintName("FK_TaskMentions_MentionedUser");

            entity.HasOne(d => d.Task).WithMany(p => p.TaskMentions)
                .HasForeignKey(d => d.TaskId)
                .HasConstraintName("FK_TaskMentions_Task");
        });

        // ============================================================
        // TASK VISIBILITY USERS (Custom Task Privacy & Visibility Mgmt)
        // ============================================================
        // The "Selected People" audience list. One table for both
        // personal and group tasks — same shape as TaskMention, but kept
        // separate rather than reused: TaskMention is tied to mention
        // notifications and is group-only, and conflating the two would
        // entangle unrelated features.
        //
        //   TaskId         -> Tasks : CASCADE (a deleted task's audience
        //                 rows go with it)
        //   SelectedUserId -> Users : NO ACTION (users are deactivated,
        //                 not deleted, in this schema; NO ACTION also
        //                 avoids multiple cascade paths in SQL Server —
        //                 the same choice as TaskAttachments/TaskComments)
        //
        // The unique composite index matches the one real query shape:
        // "the audience of one task", and also prevents duplicate grants.
        // There is deliberately no reverse "all tasks shared with me"
        // index — that lookup does not exist anywhere in this feature
        // (direct-access only, confirmed scope).
        // ============================================================
        modelBuilder.Entity<TaskVisibilityUser>(entity =>
        {
            entity.HasKey(e => e.Id).HasName("PK_TaskVisibilityUsers");

            entity.ToTable("TaskVisibilityUsers");

            entity.HasIndex(e => new { e.TaskId, e.SelectedUserId },
                "UX_TaskVisibilityUsers_Task_SelectedUser").IsUnique();

            entity.Property(e => e.AddedAt)
                .HasDefaultValueSql("(DATEADD(HOUR, 5, GETUTCDATE()))")
                .HasColumnType("datetime");

            entity.HasOne(d => d.Task).WithMany(p => p.VisibilityUsers)
                .HasForeignKey(d => d.TaskId)
                .OnDelete(DeleteBehavior.Cascade)
                .HasConstraintName("FK_TaskVisibilityUsers_Task");

            entity.HasOne(d => d.SelectedUser).WithMany()
                .HasForeignKey(d => d.SelectedUserId)
                .OnDelete(DeleteBehavior.ClientSetNull)
                .HasConstraintName("FK_TaskVisibilityUsers_SelectedUser");
        });

        modelBuilder.Entity<TaskResponse>(entity =>
        {
            entity.HasKey(e => e.Id).HasName("PK__TaskResp__3214EC0715247833");

            entity.HasIndex(e => new { e.TaskId, e.UserId }, "UQ_TaskResponses").IsUnique();

            entity.Property(e => e.RespondedAt)
                .HasDefaultValueSql("(DATEADD(HOUR, 5, GETUTCDATE()))")
                .HasColumnType("datetime");
            entity.Property(e => e.Response)
                .HasMaxLength(20)
                .IsUnicode(false);

            entity.HasOne(d => d.Task).WithMany(p => p.TaskResponses)
                .HasForeignKey(d => d.TaskId)
                .HasConstraintName("FK_TaskResponses_Task");

            entity.HasOne(d => d.User).WithMany(p => p.TaskResponses)
                .HasForeignKey(d => d.UserId)
                .OnDelete(DeleteBehavior.ClientSetNull)
                .HasConstraintName("FK_TaskResponses_User");
        });

        modelBuilder.Entity<User>(entity =>
        {
            entity.HasKey(e => e.Id).HasName("PK__Users__3214EC070A53C32D");

            entity.HasIndex(e => e.Email, "UQ__Users__A9D10534AF9C5684").IsUnique();

            entity.Property(e => e.CreatedAt)
                .HasDefaultValueSql("(DATEADD(HOUR, 5, GETUTCDATE()))")
                .HasColumnType("datetime");
            entity.Property(e => e.Email)
                .HasMaxLength(200)
                .IsUnicode(false);
            entity.Property(e => e.FirstName)
                .HasMaxLength(100)
                .IsUnicode(false);
            entity.Property(e => e.IsActive).HasDefaultValue(true);
            entity.Property(e => e.LastLocationUpdatedAt).HasColumnType("datetime");

            // Users.LastLatitude / LastLongitude are decimal columns. Declaring the
            // type keeps the generated SQL parameter at the stored precision; the
            // CLR type on User is decimal as well so EF reads the column with
            // GetDecimal() instead of GetDouble().
            entity.Property(e => e.LastLatitude).HasColumnType("decimal(9, 6)");
            entity.Property(e => e.LastLongitude).HasColumnType("decimal(9, 6)");

            entity.Property(e => e.LastName)
                .HasMaxLength(100)
                .IsUnicode(false);
            entity.Property(e => e.Password)
                .HasMaxLength(255)
                .IsUnicode(false);
            entity.Property(e => e.PhoneNumber)
                .HasMaxLength(20)
                .IsUnicode(false);
        });

        modelBuilder.Entity<ContactRequest>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.ToTable("ContactRequests", table => {
                table.HasCheckConstraint("CK_ContactRequests_Pair", "[LowerUserId] < [UpperUserId] AND (([SenderUserId] = [LowerUserId] AND [RecipientUserId] = [UpperUserId]) OR ([SenderUserId] = [UpperUserId] AND [RecipientUserId] = [LowerUserId]))");
                table.HasCheckConstraint("CK_ContactRequests_Status", "[Status] IN ('Pending','Accepted','Rejected','Cancelled','Removed')");
            });
            entity.HasIndex(e => new { e.LowerUserId, e.UpperUserId }).IsUnique();
            entity.HasIndex(e => new { e.RecipientUserId, e.Status });
            entity.HasIndex(e => new { e.SenderUserId, e.Status });
            entity.Property(e => e.Status).HasMaxLength(16);
            entity.Property(e => e.SenderAlias).HasMaxLength(150);
            entity.Property(e => e.Version).IsConcurrencyToken();
            entity.HasOne<User>().WithMany().HasForeignKey(e => e.SenderUserId).OnDelete(DeleteBehavior.NoAction);
            entity.HasOne<User>().WithMany().HasForeignKey(e => e.RecipientUserId).OnDelete(DeleteBehavior.NoAction);
            entity.HasOne<User>().WithMany().HasForeignKey(e => e.LowerUserId).OnDelete(DeleteBehavior.NoAction);
            entity.HasOne<User>().WithMany().HasForeignKey(e => e.UpperUserId).OnDelete(DeleteBehavior.NoAction);
        });

        modelBuilder.Entity<PersonalContact>(entity =>
        {
            entity.HasKey(e => e.Id)
                .HasName("PK_PersonalContacts");

            entity.ToTable("PersonalContacts");

            entity.HasIndex(e => new { e.UserId, e.ContactUserId }).IsUnique()
                .HasFilter("[ContactUserId] IS NOT NULL");
            entity.HasOne<User>().WithMany().HasForeignKey(e => e.ContactUserId).OnDelete(DeleteBehavior.NoAction);

            entity.HasIndex(e => new { e.UserId, e.Phone })
                .IsUnique()
                .HasDatabaseName("UX_PersonalContacts_UserId_Phone");

            entity.Property(e => e.AddedAt)
                .HasDefaultValueSql("(DATEADD(HOUR, 5, GETUTCDATE()))")
                .HasColumnType("datetime");

            entity.Property(e => e.Name)
                .HasMaxLength(150)
                .IsUnicode(false);

            entity.Property(e => e.Phone)
                .HasMaxLength(20)
                .IsUnicode(false);

            entity.HasOne(d => d.User)
                .WithMany(p => p.PersonalContacts)
                .HasForeignKey(d => d.UserId)
                .OnDelete(DeleteBehavior.Cascade)
                .HasConstraintName("FK_PersonalContacts_User");
        });

        modelBuilder.Entity<VipPerson>(entity =>
        {
            entity.HasKey(e => e.Id)
                .HasName("PK_VipPersons");

            entity.ToTable("VipPersons");

            entity.HasIndex(e => e.UserId)
                .HasDatabaseName("IX_VipPersons_UserId");

            entity.Property(e => e.PersonName)
                .HasMaxLength(150)
                .IsUnicode(false);

            entity.Property(e => e.Relationship)
                .HasMaxLength(150)
                .IsUnicode(false);

            entity.Property(e => e.CustomRelationship)
                .HasMaxLength(150)
                .IsUnicode(false);

            entity.Property(e => e.PhoneNumber)
                .HasMaxLength(20)
                .IsUnicode(false);

            entity.Property(e => e.Notes)
                .HasMaxLength(1000);

            entity.Property(e => e.CreatedAt)
                .HasDefaultValueSql("(DATEADD(HOUR, 5, GETUTCDATE()))")
                .HasColumnType("datetime");

            entity.HasOne(d => d.User)
                .WithMany(p => p.VipPersons)
                .HasForeignKey(d => d.UserId)
                .OnDelete(DeleteBehavior.Cascade)
                .HasConstraintName("FK_VipPersons_User");
        });

        modelBuilder.Entity<UserLocation>(entity =>
        {
            entity.HasKey(e => e.Id).HasName("PK__UserLoca__3214EC0747FDD528");

            entity.HasIndex(e => e.UserId, "UQ__UserLoca__1788CC4D56EC433A").IsUnique();

            entity.Property(e => e.Accuracy).HasColumnType("decimal(10, 2)");
            entity.Property(e => e.Latitude).HasColumnType("decimal(10, 7)");
            entity.Property(e => e.Longitude).HasColumnType("decimal(10, 7)");
            entity.Property(e => e.UpdatedAt)
                .HasDefaultValueSql("(DATEADD(HOUR, 5, GETUTCDATE()))")
                .HasColumnType("datetime");

            entity.HasOne(d => d.User).WithOne(p => p.UserLocation)
                .HasForeignKey<UserLocation>(d => d.UserId)
                .HasConstraintName("FK_UserLocations_User");
        });

        modelBuilder.Entity<UserSetting>(entity =>
        {
            entity.HasKey(e => e.Id).HasName("PK__UserSett__3214EC070E164229");

            entity.HasIndex(e => e.UserId, "UQ__UserSett__1788CC4D7B6F48F8").IsUnique();

            entity.Property(e => e.NotificationEnabled).HasDefaultValue(true);
            entity.Property(e => e.SnoozeMinutes).HasDefaultValue(5);
            entity.Property(e => e.UpdatedAt)
                .HasDefaultValueSql("(DATEADD(HOUR, 5, GETUTCDATE()))")
                .HasColumnType("datetime");

            entity.HasOne(d => d.User).WithOne(p => p.UserSetting)
                .HasForeignKey<UserSetting>(d => d.UserId)
                .HasConstraintName("FK_UserSettings_User");
        });


        modelBuilder.Entity<TaskRequiredMember>(entity =>
        {
            entity.HasKey(e => e.Id).HasName("PK_TaskRequiredMembers");

            entity.ToTable("TaskRequiredMembers");

            entity.Property(e => e.LastLatitude).HasColumnType("decimal(9, 6)");
            entity.Property(e => e.LastLongitude).HasColumnType("decimal(9, 6)");
            entity.Property(e => e.LastAccuracyMeters).HasColumnType("float");
            entity.Property(e => e.ArrivedAt).HasColumnType("datetime");
            entity.Property(e => e.LastLocationAt).HasColumnType("datetime");
            entity.Property(e => e.HasArrived).HasDefaultValue(false);
            entity.Property(e => e.LeftLocation).HasDefaultValue(false);

            // -------- GROUP ARRIVAL — building / floor / destination stages --------
            entity.Property(e => e.HasReachedBuilding).HasDefaultValue(false);
            entity.Property(e => e.BuildingReachedAt).HasColumnType("datetime");
            entity.Property(e => e.HasReachedDestination).HasDefaultValue(false);
            entity.Property(e => e.DestinationArrivedAt).HasColumnType("datetime");
            entity.Property(e => e.DestinationConsecutiveInsideCount).HasDefaultValue(0);
            entity.Property(e => e.LastAltitudeMeters).HasColumnType("float");
            entity.Property(e => e.LastAltitudeAccuracyMeters).HasColumnType("float");

            // One row per member per task. Enforced in the DATABASE, not just
            // in the controller, so a retried POST cannot create a duplicate
            // required member and quietly break the "all arrived" maths.
            entity.HasIndex(e => new { e.TaskId, e.UserId })
                .IsUnique()
                .HasDatabaseName("UX_TaskRequiredMembers_Task_User");

            entity.HasIndex(e => new { e.TaskId, e.HasArrived })
                .HasDatabaseName("IX_TaskRequiredMembers_Task_Arrived");

            entity.HasIndex(e => e.UserId)
                .HasDatabaseName("IX_TaskRequiredMembers_User");

            entity.HasOne(d => d.Task)
                .WithMany(p => p.RequiredMembers)
                .HasForeignKey(d => d.TaskId)
                .OnDelete(DeleteBehavior.Cascade)
                .HasConstraintName("FK_TaskRequiredMembers_Task");

            entity.HasOne(d => d.User)
                .WithMany()
                .HasForeignKey(d => d.UserId)
                .OnDelete(DeleteBehavior.NoAction)
                .HasConstraintName("FK_TaskRequiredMembers_User");
        });

        modelBuilder.Entity<TaskDemoTrip>(entity =>
        {
            entity.HasKey(e => e.TaskId);
            entity.ToTable("TaskDemoTrips");
            entity.Property(e => e.TaskId).ValueGeneratedNever();
            entity.Property(e => e.IsRunning).HasDefaultValue(false);
            entity.Property(e => e.ArrivalNotified).HasDefaultValue(false);
            entity.Property(e => e.DestinationArrivalNotified).HasDefaultValue(false);
            entity.Property(e => e.StartedAt).HasColumnType("datetime2");
            entity.Property(e => e.CompletedAt).HasColumnType("datetime2");
            entity.HasOne(e => e.Task).WithOne().HasForeignKey<TaskDemoTrip>(e => e.TaskId)
                .OnDelete(DeleteBehavior.Cascade).HasConstraintName("FK_TaskDemoTrips_Task");
        });

        modelBuilder.Entity<TaskDemoTripMember>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.ToTable("TaskDemoTripMembers");
            entity.Property(e => e.Latitude).HasColumnType("decimal(10, 7)");
            entity.Property(e => e.Longitude).HasColumnType("decimal(10, 7)");
            entity.Property(e => e.DistanceMeters).HasColumnType("float");
            entity.Property(e => e.IsRunning).HasDefaultValue(false);
            entity.Property(e => e.UpdatedAt).HasColumnType("datetime2");
            entity.Property(e => e.ArrivedAt).HasColumnType("datetime2");
            entity.Property(e => e.HasReachedBuilding).HasDefaultValue(false);
            entity.Property(e => e.BuildingReachedAt).HasColumnType("datetime2");
            entity.Property(e => e.HasReachedDestination).HasDefaultValue(false);
            entity.Property(e => e.DestinationArrivedAt).HasColumnType("datetime2");
            entity.Property(e => e.DestinationConsecutiveInsideCount).HasDefaultValue(0);
            entity.HasIndex(e => new { e.TaskId, e.UserId }).IsUnique()
                .HasDatabaseName("UX_TaskDemoTripMembers_Task_User");
            entity.HasOne(e => e.Trip).WithMany(e => e.Members).HasForeignKey(e => e.TaskId)
                .OnDelete(DeleteBehavior.Cascade).HasConstraintName("FK_TaskDemoTripMembers_Trip");
            entity.HasOne(e => e.User).WithMany().HasForeignKey(e => e.UserId)
                .OnDelete(DeleteBehavior.NoAction).HasConstraintName("FK_TaskDemoTripMembers_User");
        });



        // ============================================================
        // TASK ATTACHMENTS
        // ============================================================
        // One table for both personal and group tasks; the task's
        // GroupId decides which, so nothing about the task is copied.
        //
        //   TaskId     -> Tasks  : CASCADE (a deleted task's rows go
        //               with it; TaskController.DeleteTask removes
        //               the physical files before the row delete)
        //   UploadedBy -> Users  : NO ACTION (users are deactivated,
        //               not deleted, in this schema; NO ACTION also
        //               avoids multiple cascade paths in SQL Server)
        //
        // The indexes match the two real query shapes: "all
        // attachments of one task" and "everything uploaded by
        // one user".
        // ============================================================
        modelBuilder.Entity<TaskAttachment>(entity =>
        {
            entity.HasKey(e => e.Id).HasName("PK_TaskAttachments");

            entity.ToTable("TaskAttachments");

            entity.Property(e => e.OriginalFileName)
                .HasMaxLength(255)
                .IsUnicode(true);

            entity.Property(e => e.StoredFileName)
                .HasMaxLength(255)
                .IsUnicode(false);

            entity.Property(e => e.FileExtension)
                .HasMaxLength(20)
                .IsUnicode(false);

            entity.Property(e => e.ContentType)
                .HasMaxLength(100)
                .IsUnicode(false);

            entity.Property(e => e.FilePath)
                .HasMaxLength(500)
                .IsUnicode(true);

            entity.Property(e => e.UploadedAt)
                .HasColumnType("datetime")
                .HasDefaultValueSql("(DATEADD(HOUR, 5, GETUTCDATE()))");

            entity.HasIndex(e => new { e.TaskId, e.UploadedAt })
                .HasDatabaseName("IX_TaskAttachments_Task_UploadedAt");

            entity.HasIndex(e => e.UploadedBy)
                .HasDatabaseName("IX_TaskAttachments_UploadedBy");

            entity.HasIndex(e => e.StoredFileName)
                .IsUnique()
                .HasDatabaseName("UX_TaskAttachments_StoredFileName");

            entity.HasOne(d => d.Task)
                .WithMany(p => p.Attachments)
                .HasForeignKey(d => d.TaskId)
                .OnDelete(DeleteBehavior.Cascade)
                .HasConstraintName("FK_TaskAttachments_Task");

            entity.HasOne(d => d.UploadedByNavigation)
                .WithMany(p => p.TaskAttachments)
                .HasForeignKey(d => d.UploadedBy)
                .OnDelete(DeleteBehavior.NoAction)
                .HasConstraintName("FK_TaskAttachments_UploadedBy");
        });

        // ============================================================
        // TASK COMMENTS
        // ============================================================
        // One table for both personal and group tasks; the task's
        // GroupId decides which, so nothing about the task is copied.
        //
        //   TaskId -> Tasks : CASCADE (a deleted task's comments go
        //             with it)
        //   UserId -> Users : NO ACTION (users are deactivated, not
        //             deleted, in this schema; NO ACTION also avoids
        //             multiple cascade paths in SQL Server — the same
        //             choice as TaskAttachments above)
        //
        // The composite index matches the one real query shape:
        // "all comments of one task, oldest first".
        //
        // CreatedAt uses the schema-wide datetime + (getdate())
        // convention (see Tasks.CreatedAt). UpdatedAt is nullable
        // with no default: NULL means "never edited".
        // ============================================================
        modelBuilder.Entity<TaskComment>(entity =>
        {
            entity.HasKey(e => e.Id).HasName("PK_TaskComments");

            entity.ToTable("TaskComments");

            entity.Property(e => e.CommentText)
                .HasMaxLength(2000)
                .IsUnicode(true);

            entity.Property(e => e.CreatedAt)
                .HasColumnType("datetime")
                .HasDefaultValueSql("(DATEADD(HOUR, 5, GETUTCDATE()))");

            entity.Property(e => e.UpdatedAt)
                .HasColumnType("datetime");

            entity.HasIndex(e => new { e.TaskId, e.CreatedAt })
                .HasDatabaseName("IX_TaskComments_Task_CreatedAt");

            entity.HasOne(d => d.Task)
                .WithMany(p => p.Comments)
                .HasForeignKey(d => d.TaskId)
                .OnDelete(DeleteBehavior.Cascade)
                .HasConstraintName("FK_TaskComments_Task");

            entity.HasOne(d => d.User)
                .WithMany(p => p.TaskComments)
                .HasForeignKey(d => d.UserId)
                .OnDelete(DeleteBehavior.NoAction)
                .HasConstraintName("FK_TaskComments_User");
        });

        // TASK DEPENDENCIES (Task 4): one table for personal and group prerequisites.
        modelBuilder.Entity<TaskDependency>(entity =>
        {
            entity.HasKey(e => e.Id).HasName("PK_TaskDependencies");

            entity.ToTable("TaskDependencies", t =>
                t.HasCheckConstraint("CK_TaskDependencies_NotSelf", "[TaskId] <> [DependsOnTaskId]"));

            entity.Property(e => e.CreatedAt).HasColumnType("datetime2");

            entity.HasIndex(e => new { e.TaskId, e.DependsOnTaskId })
                .IsUnique()
                .HasDatabaseName("UX_TaskDependencies_Task_DependsOn");

            entity.HasIndex(e => e.DependsOnTaskId)
                .HasDatabaseName("IX_TaskDependencies_DependsOnTaskId");

            entity.HasIndex(e => e.CreatedBy)
                .HasDatabaseName("IX_TaskDependencies_CreatedBy");

            entity.HasOne(d => d.Task)
                .WithMany(p => p.Dependencies)
                .HasForeignKey(d => d.TaskId)
                .OnDelete(DeleteBehavior.Cascade)
                .HasConstraintName("FK_TaskDependencies_Task");

            entity.HasOne(d => d.PrerequisiteTask)
                .WithMany()
                .HasForeignKey(d => d.DependsOnTaskId)
                .OnDelete(DeleteBehavior.Restrict)
                .HasConstraintName("FK_TaskDependencies_PrerequisiteTask");

            entity.HasOne(d => d.CreatedByNavigation)
                .WithMany()
                .HasForeignKey(d => d.CreatedBy)
                .OnDelete(DeleteBehavior.NoAction)
                .HasConstraintName("FK_TaskDependencies_CreatedBy");
        });

        // GROUP ATTENDANCE SESSION: one row per scheduled session in an
        // existing group. Schedule is stored twice on purpose — wall-clock
        // (AttendanceDate/StartTime/EndTime, displayed verbatim like
        // Tasks) and the UTC window (StartAtUtc/EndAtUtc, used for every
        // server comparison). See Models/AttendanceSession.cs.
        modelBuilder.Entity<AttendanceSession>(entity =>
        {
            entity.HasKey(e => e.Id).HasName("PK_AttendanceSessions");

            entity.ToTable("AttendanceSessions", t =>
            {
                t.HasCheckConstraint("CK_AttendanceSessions_Radius", "[RadiusMeters] IN (100, 200, 300, 500)");
                t.HasCheckConstraint("CK_AttendanceSessions_Window", "[EndAtUtc] > [StartAtUtc]");
            });

            entity.Property(e => e.Title).HasMaxLength(AttendanceRules.MaxTitleLength);
            entity.Property(e => e.LocationName).HasMaxLength(AttendanceRules.MaxLocationNameLength);
            entity.Property(e => e.Latitude).HasColumnType("decimal(9,6)");
            entity.Property(e => e.Longitude).HasColumnType("decimal(9,6)");
            entity.Property(e => e.AttendanceDate).HasColumnType("date");
            entity.Property(e => e.StartAtUtc).HasColumnType("datetime2");
            entity.Property(e => e.EndAtUtc).HasColumnType("datetime2");
            entity.Property(e => e.StartNotifiedAt).HasColumnType("datetime2");
            entity.Property(e => e.Status).HasMaxLength(20).IsUnicode(false);
            entity.Property(e => e.CreatedAt).HasColumnType("datetime2");
            entity.Property(e => e.UpdatedAt).HasColumnType("datetime2");

            entity.HasIndex(e => new { e.GroupId, e.AttendanceDate })
                .HasDatabaseName("IX_AttendanceSessions_Group_Date");

            entity.HasIndex(e => e.StartAtUtc)
                .HasDatabaseName("IX_AttendanceSessions_StartAtUtc");

            entity.HasOne(d => d.Group)
                .WithMany(p => p.AttendanceSessions)
                .HasForeignKey(d => d.GroupId)
                .OnDelete(DeleteBehavior.Cascade)
                .HasConstraintName("FK_AttendanceSessions_Group");

            entity.HasOne(d => d.CreatedByNavigation)
                .WithMany(p => p.CreatedAttendanceSessions)
                .HasForeignKey(d => d.CreatedBy)
                .OnDelete(DeleteBehavior.NoAction)
                .HasConstraintName("FK_AttendanceSessions_CreatedBy");
        });

        // GROUP ATTENDANCE RECORD: the per-member snapshot row created
        // with the session. The unique (Session, User) index is what
        // makes duplicate check-ins structurally impossible. Timestamps
        // are UTC instants (datetime2) per the attendance UTC strategy.
        modelBuilder.Entity<AttendanceRecord>(entity =>
        {
            entity.HasKey(e => e.Id).HasName("PK_AttendanceRecords");

            entity.ToTable("AttendanceRecords");

            entity.Property(e => e.CheckInTime).HasColumnType("datetime2");
            entity.Property(e => e.CheckOutTime).HasColumnType("datetime2");
            entity.Property(e => e.CheckInLatitude).HasColumnType("decimal(9,6)");
            entity.Property(e => e.CheckInLongitude).HasColumnType("decimal(9,6)");
            entity.Property(e => e.CheckOutLatitude).HasColumnType("decimal(9,6)");
            entity.Property(e => e.CheckOutLongitude).HasColumnType("decimal(9,6)");
            entity.Property(e => e.LastLatitude).HasColumnType("decimal(9,6)");
            entity.Property(e => e.LastLongitude).HasColumnType("decimal(9,6)");
            entity.Property(e => e.FirstOutsideLatitude).HasColumnType("decimal(9,6)");
            entity.Property(e => e.FirstOutsideLongitude).HasColumnType("decimal(9,6)");
            entity.Property(e => e.LastLocationAt).HasColumnType("datetime2");
            entity.Property(e => e.FirstOutsideAtUtc).HasColumnType("datetime2");
            entity.Property(e => e.ResolvedAt).HasColumnType("datetime2");
            entity.Property(e => e.AttendanceStatus).HasMaxLength(20).IsUnicode(false);
            entity.Property(e => e.CheckOutSource).HasMaxLength(10).IsUnicode(false);
            entity.Property(e => e.CreatedAt).HasColumnType("datetime2");
            entity.Property(e => e.UpdatedAt).HasColumnType("datetime2");

            entity.HasIndex(e => new { e.AttendanceSessionId, e.UserId })
                .IsUnique()
                .HasDatabaseName("UX_AttendanceRecords_Session_User");

            entity.HasIndex(e => e.UserId)
                .HasDatabaseName("IX_AttendanceRecords_UserId");

            entity.HasIndex(e => new { e.UserId, e.AttendanceStatus })
                .HasDatabaseName("IX_AttendanceRecords_User_Status");

            entity.HasOne(d => d.Session)
                .WithMany(p => p.Records)
                .HasForeignKey(d => d.AttendanceSessionId)
                .OnDelete(DeleteBehavior.Cascade)
                .HasConstraintName("FK_AttendanceRecords_Session");

            entity.HasOne(d => d.User)
                .WithMany(p => p.AttendanceRecords)
                .HasForeignKey(d => d.UserId)
                .OnDelete(DeleteBehavior.NoAction)
                .HasConstraintName("FK_AttendanceRecords_User");

            entity.HasOne(d => d.ResolvedByNavigation)
                .WithMany(p => p.ResolvedAttendanceRecords)
                .HasForeignKey(d => d.ResolvedBy)
                .OnDelete(DeleteBehavior.NoAction)
                .HasConstraintName("FK_AttendanceRecords_ResolvedBy");
        });

        // ============================================================
        // NEAREST-MEMBER TASK ASSIGNMENT (Feature 8)
        // ============================================================
        modelBuilder.Entity<TaskAssignmentProcess>(entity =>
        {
            entity.HasKey(e => e.Id).HasName("PK_TaskAssignmentProcesses");

            entity.ToTable("TaskAssignmentProcesses");

            entity.Property(e => e.ProcessStatus)
                .IsRequired()
                .HasMaxLength(20)
                .IsUnicode(false);

            entity.Property(e => e.CancelReason)
                .HasMaxLength(200);

            entity.Property(e => e.StartedAt).HasColumnType("datetime2");
            entity.Property(e => e.CompletedAt).HasColumnType("datetime2");

            // HARD RULE: at most ONE active (Pending) process per task —
            // enforced by the database, not only by the service. The
            // filtered predicate avoids N'..' so SQLite test harnesses
            // can build the same schema.
            entity.HasIndex(e => e.TaskId)
                .IsUnique()
                .HasFilter("[ProcessStatus] = 'Pending'")
                .HasDatabaseName("UX_TaskAssignmentProcesses_ActiveTask");

            entity.HasIndex(e => e.TaskId)
                .HasDatabaseName("IX_TaskAssignmentProcesses_TaskId");

            entity.HasIndex(e => new { e.GroupId, e.ProcessStatus })
                .HasDatabaseName("IX_TaskAssignmentProcesses_Group_Status");

            entity.HasOne(d => d.Task)
                .WithMany()
                .HasForeignKey(d => d.TaskId)
                .OnDelete(DeleteBehavior.Cascade)
                .HasConstraintName("FK_TaskAssignmentProcesses_Task");

            entity.HasOne<User>()
                .WithMany()
                .HasForeignKey(d => d.CreatedBy)
                .OnDelete(DeleteBehavior.NoAction)
                .HasConstraintName("FK_TaskAssignmentProcesses_CreatedBy");
        });

        modelBuilder.Entity<TaskAssignmentRequest>(entity =>
        {
            entity.HasKey(e => e.Id).HasName("PK_TaskAssignmentRequests");

            entity.ToTable("TaskAssignmentRequests");

            entity.Property(e => e.RequestStatus)
                .IsRequired()
                .HasMaxLength(20)
                .IsUnicode(false);

            entity.Property(e => e.DistanceInMeters)
                .HasColumnType("float");

            entity.Property(e => e.OfferedAt).HasColumnType("datetime2");
            entity.Property(e => e.ResponseDeadline).HasColumnType("datetime2");
            entity.Property(e => e.RespondedAt).HasColumnType("datetime2");

            // At most ONE pending offer per process (one recipient at a time).
            entity.HasIndex(e => e.ProcessId)
                .IsUnique()
                .HasFilter("[RequestStatus] = 'Pending'")
                .HasDatabaseName("UX_TaskAssignmentRequests_ActivePerProcess");

            entity.HasIndex(e => new { e.ProcessId, e.SequenceNumber })
                .HasDatabaseName("IX_TaskAssignmentRequests_Process_Seq");

            entity.HasIndex(e => new { e.OfferedToUserId, e.RequestStatus })
                .HasDatabaseName("IX_TaskAssignmentRequests_Recipient_Status");

            entity.HasIndex(e => e.TaskId)
                .HasDatabaseName("IX_TaskAssignmentRequests_TaskId");

            entity.HasOne(d => d.Process)
                .WithMany(p => p.Requests)
                .HasForeignKey(d => d.ProcessId)
                .OnDelete(DeleteBehavior.Cascade)
                .HasConstraintName("FK_TaskAssignmentRequests_Process");

            entity.HasOne<User>()
                .WithMany()
                .HasForeignKey(d => d.OfferedToUserId)
                .OnDelete(DeleteBehavior.NoAction)
                .HasConstraintName("FK_TaskAssignmentRequests_User");
        });

        modelBuilder.Entity<DevLocationOverride>(entity =>
        {
            entity.HasKey(e => e.UserId).HasName("PK_DevLocationOverrides");

            entity.ToTable("DevLocationOverrides");

            entity.Property(e => e.Latitude)
                .HasColumnType("decimal(9,6)");

            entity.Property(e => e.Longitude)
                .HasColumnType("decimal(9,6)");

            entity.Property(e => e.Label)
                .HasMaxLength(100);

            entity.Property(e => e.UpdatedAt)
                .HasColumnType("datetime2");

            entity.HasOne(d => d.User)
                .WithMany()
                .HasForeignKey(d => d.UserId)
                .OnDelete(DeleteBehavior.NoAction)
                .HasConstraintName("FK_DevLocationOverrides_User");
        });
        modelBuilder.Entity<DeviceToken>(entity =>
        {
            entity.HasKey(e => e.Id).HasName("PK_DeviceTokens");

            entity.ToTable("DeviceTokens");

            entity.Property(e => e.Token)
                .HasMaxLength(255)
                .IsUnicode(false)
                .IsRequired();

            entity.Property(e => e.Platform)
                .HasMaxLength(20)
                .IsUnicode(false)
                .IsRequired();

            entity.Property(e => e.DeviceId).HasMaxLength(128);

            entity.Property(e => e.AppVersion).HasMaxLength(64);

            entity.Property(e => e.LastError).HasMaxLength(300);

            entity.Property(e => e.CreatedAtUtc).HasColumnType("datetime2");
            entity.Property(e => e.UpdatedAtUtc).HasColumnType("datetime2");
            entity.Property(e => e.LastSeenAtUtc).HasColumnType("datetime2");

            entity.Property(e => e.IsActive).HasDefaultValue(true);
            entity.Property(e => e.FailureCount).HasDefaultValue(0);

            // One row per app install: FCM tokens are globally unique.
            // Also the lookup key for every delivery, so it must be indexed.
            entity.HasIndex(e => e.Token)
                .IsUnique()
                .HasDatabaseName("UX_DeviceTokens_Token");

            // Hot path: "all active devices for this user".
            entity.HasIndex(e => new { e.UserId, e.IsActive })
                .HasDatabaseName("IX_DeviceTokens_UserId_IsActive");

            entity.HasOne(d => d.User)
                .WithMany(p => p.DeviceTokens)
                .HasForeignKey(d => d.UserId)
                .OnDelete(DeleteBehavior.Cascade)
                .HasConstraintName("FK_DeviceTokens_Users");
        });

        // ============================================================
        // Task Preferences (Settings -> Preferences -> Task Preferences)
        // ------------------------------------------------------------
        // Per-user default task settings, saved with a basic SQL script
        // (database/TaskPreferences.sql) instead of an EF migration.
        // The model still has to match that script exactly, otherwise
        // EF would try to query columns that do not exist.
        // ============================================================
        modelBuilder.Entity<TaskPreference>(entity =>
        {
            entity.HasKey(e => e.Id).HasName("PK_TaskPreferences");

            entity.ToTable("TaskPreferences");

            entity.Property(e => e.Priority)
                .HasMaxLength(20)
                .IsUnicode(false)
                .IsRequired()
                .HasDefaultValue(TaskPreferenceOptions.Medium);

            entity.Property(e => e.TaskType)
                .HasMaxLength(20)
                .IsUnicode(false)
                .IsRequired()
                .HasDefaultValue(TaskPreferenceOptions.Personal);

            entity.Property(e => e.ReminderEnabled)
                .HasDefaultValue(false);

            entity.Property(e => e.IsActive)
                .HasDefaultValue(true);

            entity.Property(e => e.CreatedAt)
                .HasColumnType("datetime2")
                .IsRequired();

            // Hot path: "this user's preferences, newest first" plus the
            // lookup of the single active row.
            entity.HasIndex(e => new { e.UserId, e.IsActive })
                .HasDatabaseName("IX_TaskPreferences_UserId_IsActive");

            entity.HasIndex(e => new { e.UserId, e.CreatedAt })
                .HasDatabaseName("IX_TaskPreferences_UserId_CreatedAt");

            // Preferences are owned by the user and must never outlive
            // the account. No collections are added on User, so this
            // navigation stays inside this feature.
            entity.HasOne(d => d.User)
                .WithMany()
                .HasForeignKey(d => d.UserId)
                .OnDelete(DeleteBehavior.Cascade)
                .HasConstraintName("FK_TaskPreferences_Users");
        });

        OnModelCreatingPartial(modelBuilder);
    }

    partial void OnModelCreatingPartial(ModelBuilder modelBuilder);
}