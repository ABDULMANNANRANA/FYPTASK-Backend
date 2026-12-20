using System;
using System.Collections.Generic;

namespace TODOLISTAPI.Models;

public partial class User
{
    public int Id { get; set; }

    public string FirstName { get; set; } = null!;

    public string LastName { get; set; } = null!;

    public string Email { get; set; } = null!;

    public string? PhoneNumber { get; set; }

    public string Password { get; set; } = null!;

    public DateTime? CreatedAt { get; set; }

    public bool? IsActive { get; set; }

    // These two columns are decimal in SQL Server, so the CLR type must be
    // decimal as well. Mapping them as double made EF read the column with
    // GetDouble() and throw InvalidCastException (Decimal -> Double) as soon as
    // any user had a non-null last known location.
    public decimal? LastLatitude { get; set; }

    public decimal? LastLongitude { get; set; }

    public DateTime? LastLocationUpdatedAt { get; set; }

    public virtual ICollection<ForwardedTask> ForwardedTaskForwardedByNavigations { get; set; } = new List<ForwardedTask>();

    public virtual ICollection<ForwardedTask> ForwardedTaskForwardedToNavigations { get; set; } = new List<ForwardedTask>();

    public virtual ICollection<GroupMember> GroupMembers { get; set; } = new List<GroupMember>();

    public virtual ICollection<GroupsUser> GroupsUsers { get; set; } = new List<GroupsUser>();

    public virtual ICollection<Notification> NotificationSenders { get; set; } = new List<Notification>();

    public virtual ICollection<Notification> NotificationUsers { get; set; } = new List<Notification>();

    public virtual ICollection<PersonalContact> PersonalContacts { get; set; } = new List<PersonalContact>();

    public virtual ICollection<SnoozeLog> SnoozeLogs { get; set; } = new List<SnoozeLog>();

    public virtual ICollection<Task> TaskAssignedToNavigations { get; set; } = new List<Task>();

    public virtual ICollection<Task> TaskCreatedByNavigations { get; set; } = new List<Task>();

    public virtual ICollection<TaskMention> TaskMentionMentionedByNavigations { get; set; } = new List<TaskMention>();

    public virtual ICollection<TaskMention> TaskMentionMentionedUsers { get; set; } = new List<TaskMention>();

    public virtual ICollection<TaskResponse> TaskResponses { get; set; } = new List<TaskResponse>();

    public virtual UserLocation? UserLocation { get; set; }

    public virtual UserSetting? UserSetting { get; set; }
}