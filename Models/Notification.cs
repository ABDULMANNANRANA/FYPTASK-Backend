using System;
using System.Collections.Generic;

namespace TODOLISTAPI.Models;

public partial class Notification
{
    public int Id { get; set; }

    /// <summary>
    /// FK -> Tasks. NULL for attendance notifications (see
    /// AttendanceSessionId below): an attendance session is not a task
    /// and deliberately has no Tasks row, so this column had to become
    /// nullable for attendance to reuse this table instead of building
    /// a second notification system. Existing task notifications are
    /// unaffected — they still always carry a TaskId.
    /// </summary>
    public int? TaskId { get; set; }

    /// <summary>FK -> AttendanceSessions. Set only for attendance notifications.</summary>
    public int? AttendanceSessionId { get; set; }

    public int UserId { get; set; }

    public string? Message { get; set; }

    public bool IsRead { get; set; }

    public DateTime SentAt { get; set; }

    public int? SenderId { get; set; }

    public string? Type { get; set; }

    public virtual User? Sender { get; set; }

    public virtual Task? Task { get; set; }

    public virtual AttendanceSession? AttendanceSession { get; set; }

    public virtual User User { get; set; } = null!;
}
