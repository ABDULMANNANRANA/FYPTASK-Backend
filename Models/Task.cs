using System;
using System.Collections.Generic;

namespace TODOLISTAPI.Models;

public partial class Task
{
    public int Id { get; set; }

    public string Title { get; set; } = null!;

    public string? Description { get; set; }

    public bool IsTimeBased { get; set; }

    public DateOnly? DueDate { get; set; }

    public TimeOnly? DueTime { get; set; }

    public int? GroupId { get; set; }

    public int CreatedBy { get; set; }

    public int? AssignedTo { get; set; }

    public string Status { get; set; } = null!;

    public DateTime CreatedAt { get; set; }

    public DateTime UpdatedAt { get; set; }

    public decimal? Latitude { get; set; }

    public decimal? Longitude { get; set; }

    public int GeofenceRadiusMeters { get; set; }

    public bool GeofenceEnabled { get; set; }

    // ============================================================
    // GROUP ARRIVAL  (location-based group tasks that alert the
    // creator once every required member has physically arrived)
    //
    // Used by Controllers/GroupArrivalController.cs and
    // Services/GroupArrivalService.cs. Every column is nullable or
    // defaulted, so ordinary tasks are completely unaffected.
    //
    // GroupArrivalStatus is a string (not an enum) because it stores
    // the constants in Services/GroupArrival.cs:
    //   WaitingForMembers / AllArrived / Cancelled
    // NULL is treated as "Waiting" everywhere.
    //
    // ArrivalNotified / ArrivalNotifiedAt are the anti-double-alert
    // guard: the service flips ArrivalNotified with a conditional
    // UPDATE, so exactly one member's request can send the final
    // notification. ArrivalNotifiedAt is always UTC.
    // ============================================================
    public bool IsGroupArrival { get; set; }

    public string? GroupArrivalStatus { get; set; }

    public string? DestinationName { get; set; }

    public string? DestinationAddress { get; set; }

    public bool ArrivalNotified { get; set; }

    public DateTime? ArrivalNotifiedAt { get; set; }

    // ============================================================
    // RECURRING TASKS
    //
    // Both columns are NULL for every task that does not repeat, so the
    // whole existing schema and every existing query behave exactly as
    // before. A generated occurrence is an ordinary Tasks row that simply
    // also carries:
    //
    //   RecurrenceSeriesId -> the rule it came from (Models/TaskRecurrence)
    //   OccurrenceDate     -> the calendar date this occurrence represents
    //                         (DueDate can be edited by the user, this one
    //                         is the schedule's own identity for the row and
    //                         backs the unique index that makes duplicate
    //                         generation impossible)
    //
    // Generation itself lives in Services/TaskRecurrenceService.cs and is
    // called from POST api/Task/{id}/done.
    // ============================================================
    public int? RecurrenceSeriesId { get; set; }

    public DateOnly? OccurrenceDate { get; set; }

    public virtual TaskRecurrence? RecurrenceSeries { get; set; }

    public virtual User? AssignedToNavigation { get; set; }

    public virtual User CreatedByNavigation { get; set; } = null!;

    public virtual ICollection<ForwardedTask> ForwardedTasks { get; set; } = new List<ForwardedTask>();

    public virtual GroupsUser? Group { get; set; }

    public virtual ICollection<Notification> Notifications { get; set; } = new List<Notification>();

    // One row per member who must physically arrive before the creator
    // is alerted. Scaffolded config points here when it calls
    // WithMany(p => p.RequiredMembers) in TodoSmartAlertsContext —
    // without this collection the DbContext will not compile.
    public virtual ICollection<TaskRequiredMember> RequiredMembers { get; set; } = new List<TaskRequiredMember>();

    public virtual ICollection<SnoozeLog> SnoozeLogs { get; set; } = new List<SnoozeLog>();

    public virtual ICollection<TaskMention> TaskMentions { get; set; } = new List<TaskMention>();

    public virtual ICollection<TaskResponse> TaskResponses { get; set; } = new List<TaskResponse>();
}
