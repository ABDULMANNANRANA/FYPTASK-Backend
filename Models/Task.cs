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

    public bool IsGroupArrival { get; set; }

    public string? GroupArrivalStatus { get; set; }

    public string? DestinationName { get; set; }

    public string? DestinationAddress { get; set; }

    public bool ArrivalNotified { get; set; }

    public DateTime? ArrivalNotifiedAt { get; set; }

    public int? RecurrenceSeriesId { get; set; }

    public DateOnly? OccurrenceDate { get; set; }

    public virtual TaskRecurrence? RecurrenceSeries { get; set; }

    // Images and PDFs attached to this task (personal or group — the
    // task's GroupId decides which). One shared table, see
    // Models/TaskAttachment.cs.
    public virtual ICollection<TaskAttachment> Attachments { get; set; } = new List<TaskAttachment>();

    public virtual User? AssignedToNavigation { get; set; }

    public virtual User CreatedByNavigation { get; set; } = null!;


    public virtual ICollection<ForwardedTask> ForwardedTasks { get; set; } = new List<ForwardedTask>();
    public virtual ICollection<TaskComment> Comments { get; set; } = new List<TaskComment>();
    public virtual GroupsUser? Group { get; set; }

    public virtual ICollection<Notification> Notifications { get; set; } = new List<Notification>();

    public virtual ICollection<TaskRequiredMember> RequiredMembers { get; set; } = new List<TaskRequiredMember>();

    public virtual ICollection<SnoozeLog> SnoozeLogs { get; set; } = new List<SnoozeLog>();

    public virtual ICollection<TaskMention> TaskMentions { get; set; } = new List<TaskMention>();

    public virtual ICollection<TaskResponse> TaskResponses { get; set; } = new List<TaskResponse>();

    // Task 4: prerequisite edges where THIS task is the dependent
    // (the waiting task). The reverse edges (tasks waiting for
    // this one) are reached through TaskDependencies.DependsOnTaskId.
    // "Blocked" is never stored on the task — it is calculated
    // from these rows by TaskDependencyService.
    public virtual ICollection<TaskDependency> Dependencies { get; set; } = new List<TaskDependency>();
}