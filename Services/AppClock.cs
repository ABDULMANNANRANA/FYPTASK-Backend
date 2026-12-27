using System;
using System.Globalization;

namespace TODOLISTAPI.Services;

/// <summary>
/// ============================================================
/// APP CLOCK — the single time authority for the whole backend
/// ============================================================
///
/// WHY THIS EXISTS
///   Before this class the API used DateTime.Now in 126 places and
///   DateTime.UtcNow in 40, mixed across the same database. That was
///   invisible on a laptop in Pakistan (server local time == user local
///   time) and wrong the moment the API runs on a UTC cloud host or in
///   any region that observes DST. Every deadline comparison in the
///   system (assignment timeouts, attendance windows, temporary-member
///   expiry, task due checks) compares a STORED value against NOW, so a
///   clock mismatch silently shifts all of them.
///
/// THE TWO KINDS OF TIME — read this before changing anything
///   The schema legitimately contains two different things, and treating
///   them the same is what breaks a system:
///
///   1. INSTANTS — a moment that happened. Users.CreatedAt,
///      Tasks.UpdatedAt, Notifications.SentAt, attendance check-in times,
///      TaskAssignmentRequests.ResponseDeadline, GroupMembers.ExpiresAtUtc,
///      and so on.
///      RULE: stored in UTC. Always written and compared with
///      AppClock.UtcNow. Converted for a human only when displayed.
///
///   2. WALL-CLOCK SCHEDULES — a time a human picked on a calendar:
///      Tasks.DueDate / Tasks.DueTime, TaskRecurrences occurrence dates,
///      attendance session start/end as entered.
///      RULE: stored as the user's local wall-clock, deliberately NOT
///      converted. "Dentist at 09:00" must stay 09:00 if the server moves
///      to another timezone — it is a local appointment, not an instant.
///      Comparisons against "now" are done in local terms: compare the
///      wall-clock value to AppClock.LocalNow / AppClock.LocalToday, or
///      convert BOTH sides to UTC with AppClock.ToUtc(...). Never compare
///      a wall-clock value directly against AppClock.UtcNow.
///
/// The user timezone is Asia/Karachi (PKT, UTC+05:00, no DST) and is
/// fixed for the app — the same assumption the mobile client already
/// makes (src/utils/taskDates.js parses DueDate/DueTime as device-local
/// wall clock). It is resolved once and cached.
///
/// LEGACY DATA (upgrade note)
///   Rows written before this change hold PKT wall-clock values in the
///   INSTANT columns. They are converted exactly once by
///   database/migrations/20261227090000_ConvertLocalTimestampsToUtc.sql.
///   Deploy that script with (or before) this build. See
///   docs/DATETIME_AUDIT.md for the per-column classification.
/// ============================================================
public static class AppClock
{
    /// <summary>IANA id for Pakistan Standard Time. The app's fixed user timezone.</summary>
    public const string TimeZoneId = "Asia/Karachi";

    /// <summary>Windows id for the same zone (the dev server is Windows SQL Express).</summary>
    public const string WindowsTimeZoneId = "Pakistan Standard Time";

    /// <summary>PKT is a fixed UTC+05:00 offset with no DST, used only if the OS has no tz database.</summary>
    public static readonly TimeSpan FixedOffset = TimeSpan.FromHours(5);

    private static readonly Lazy<TimeZoneInfo> CachedZone = new(ResolveZone, isThreadSafe: true);

    /// <summary>The user/admin timezone used for every UTC &lt;-&gt; local conversion.</summary>
    public static TimeZoneInfo UserTimeZone => CachedZone.Value;

    // ------------------------------------------------------------
    // NOW
    // ------------------------------------------------------------

    /// <summary>
    /// The current instant, UTC. Use this for every INSTANT column write or
    /// comparison. Replaces the old mix of DateTime.Now / DateTime.UtcNow.
    /// </summary>
    public static DateTime UtcNow => DateTime.UtcNow;

    /// <summary>
    /// The current time in the user timezone as a wall-clock value
    /// (Kind = Unspecified). Use this when comparing against a WALL-CLOCK
    /// column such as Tasks.DueDate/DueTime.
    /// </summary>
    public static DateTime LocalNow =>
        DateTime.SpecifyKind(
            TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, UserTimeZone),
            DateTimeKind.Unspecified);

    /// <summary>Today's date in the user timezone. Replaces DateOnly.FromDateTime(DateTime.Today).</summary>
    public static DateOnly LocalToday => DateOnly.FromDateTime(LocalNow);

    /// <summary>The current wall-clock time of day in the user timezone.</summary>
    public static TimeOnly LocalTimeOfDay => TimeOnly.FromDateTime(LocalNow);

    // ------------------------------------------------------------
    // UTC <-> LOCAL
    // ------------------------------------------------------------

    /// <summary>
    /// Converts a wall-clock value (Kind = Unspecified or Local) into UTC using
    /// the user timezone. Already-UTC values are returned unchanged, so this is
    /// safe to call defensively on values that arrived from a client.
    /// </summary>
    public static DateTime ToUtc(DateTime wallClock)
    {
        return wallClock.Kind switch
        {
            DateTimeKind.Utc => wallClock,
            _ => TimeZoneInfo.ConvertTimeToUtc(
                    DateTime.SpecifyKind(wallClock, DateTimeKind.Unspecified),
                    UserTimeZone)
        };
    }

    /// <summary>Builds the UTC instant for a wall-clock date + optional time in the user timezone.</summary>
    public static DateTime ToUtc(DateOnly date, TimeOnly? time)
    {
        var combined = time.HasValue
            ? date.ToDateTime(time.Value)
            : date.ToDateTime(TimeOnly.MinValue);

        return ToUtc(combined);
    }

    /// <summary>
    /// Converts a stored UTC instant into the user's wall-clock value.
    /// Use this at the last moment, for display or for a due-date comparison.
    /// </summary>
    public static DateTime ToLocal(DateTime utc)
    {
        var normalized = utc.Kind == DateTimeKind.Utc
            ? utc
            : DateTime.SpecifyKind(utc, DateTimeKind.Utc);

        return DateTime.SpecifyKind(
            TimeZoneInfo.ConvertTimeFromUtc(normalized, UserTimeZone),
            DateTimeKind.Unspecified);
    }

    /// <summary>The user-timezone calendar date of a stored UTC instant (for date-only grouping/reporting).</summary>
    public static DateOnly LocalDateOf(DateTime utc) => DateOnly.FromDateTime(ToLocal(utc));

    /// <summary>
    /// Formats a stored UTC instant for a message a human will read.
    /// Kept here so notification text does not depend on the server's own
    /// timezone (the old code used the server's DateTime.ToLocalTime()).
    /// </summary>
    public static string FormatForDisplay(DateTime utc, string format = "dd MMM yyyy, h:mm tt") =>
        ToLocal(utc).ToString(format, CultureInfo.InvariantCulture);

    /// <summary>
    /// The offset applied to legacy rows by the upgrade data script
    /// (Asia/Karachi has never had DST, so a fixed offset is exact for
    /// every historical row).
    /// </summary>
    public static TimeSpan LegacyLocalOffset => FixedOffset;

    // ------------------------------------------------------------
    // INTERNAL
    // ------------------------------------------------------------

    private static TimeZoneInfo ResolveZone()
    {
        // IANA first (Linux/macOS, and Windows with ICU), then the Windows id,
        // then a fixed-offset zone. PKT has no DST, so the fallback is exact —
        // this can never be wrong, only less pretty.
        foreach (var id in new[] { TimeZoneId, WindowsTimeZoneId })
        {
            try
            {
                return TimeZoneInfo.FindSystemTimeZoneById(id);
            }
            catch (TimeZoneNotFoundException)
            {
                // try the next id
            }
            catch (InvalidTimeZoneException)
            {
                // corrupt tz data — try the next id
            }
        }

        return TimeZoneInfo.CreateCustomTimeZone(
            "PKT-Fallback",
            FixedOffset,
            "Pakistan Standard Time (fallback)",
            "PKT");
    }
}