using System;
using System.Globalization;

namespace TODOLISTAPI.Services;

/// <summary>
/// ============================================================
/// APP CLOCK — Pakistan Standard Time (PKT) everywhere
/// ============================================================
///
/// Every time value in the backend is a PAKISTAN WALL-CLOCK value
/// (Asia/Karachi, UTC+05:00, no DST), stored and compared as
/// DateTime with Kind = Unspecified. Nothing in the backend uses UTC
/// and nothing depends on the server's own timezone.
///
///   - Now / Today / TimeOfDay        the current time in PKT
///   - ToPkt(...)                     normalises a value that arrives from
///                                    a client or the database to PKT
///   - FormatForDisplay(...)          human-readable PKT text
///
/// Why not DateTime.Now / DateTime.UtcNow?
///   The server's local zone may be UTC (cloud hosts) and the old code
///   mixed both. Reading the clock through this class makes the zone
///   explicit and identical on every machine.
///
/// Database: the default-value and trigger timestamps are PKT too
/// (migration 20261230100000_PakistanTimeTimestamps).
/// ============================================================
public static class AppClock
{
    /// <summary>IANA id for Pakistan Standard Time.</summary>
    public const string TimeZoneId = "Asia/Karachi";

    /// <summary>Windows id for the same zone.</summary>
    public const string WindowsTimeZoneId = "Pakistan Standard Time";

    /// <summary>PKT is a fixed UTC+05:00 offset with no DST. Used if the OS has no tz data.</summary>
    public static readonly TimeSpan FixedOffset = TimeSpan.FromHours(5);

    private static readonly Lazy<TimeZoneInfo> CachedZone = new(ResolveZone, isThreadSafe: true);

    /// <summary>The fixed application timezone (Pakistan).</summary>
    public static TimeZoneInfo PakistanTimeZone => CachedZone.Value;

    // ------------------------------------------------------------
    // NOW
    // ------------------------------------------------------------

    /// <summary>The current Pakistan wall-clock time. Use this for EVERY timestamp.</summary>
    public static DateTime Now => ToPkt(DateTime.UtcNow);

    /// <summary>Today's date in Pakistan.</summary>
    public static DateOnly Today => DateOnly.FromDateTime(Now);

    /// <summary>The current Pakistan time of day.</summary>
    public static TimeOnly TimeOfDay => TimeOnly.FromDateTime(Now);

    // ------------------------------------------------------------
    // NORMALISATION
    // ------------------------------------------------------------

    /// <summary>
    /// Returns the value as a Pakistan wall-clock DateTime (Kind = Unspecified).
    /// UTC or local-kind values are converted to PKT; unspecified values are
    /// already PKT and are returned unchanged.
    /// </summary>
    public static DateTime ToPkt(DateTime value)
    {
        return value.Kind switch
        {
            DateTimeKind.Utc => DateTime.SpecifyKind(
                TimeZoneInfo.ConvertTimeFromUtc(value, PakistanTimeZone), DateTimeKind.Unspecified),
            DateTimeKind.Local => DateTime.SpecifyKind(
                TimeZoneInfo.ConvertTime(value, PakistanTimeZone), DateTimeKind.Unspecified),
            _ => DateTime.SpecifyKind(value, DateTimeKind.Unspecified),
        };
    }

    /// <summary>Builds the PKT wall-clock value for a date plus optional time.</summary>
    public static DateTime ToPkt(DateOnly date, TimeOnly? time) =>
        time.HasValue
            ? date.ToDateTime(time.Value)
            : date.ToDateTime(TimeOnly.MinValue);

    /// <summary>
    /// ISO-8601 text with the explicit PKT offset, e.g. 2026-12-30T14:05:09.000+05:00.
    /// Every client parses this as the same instant, whatever the phone's zone.
    /// </summary>
    /// <summary>
    /// Converts a Pakistan wall-clock value to a true UTC instant. Use only at a
    /// boundary that requires an absolute instant (JWT exp/nbf). Never for
    /// stored values, which stay Pakistan time.
    /// </summary>
    public static DateTime ToUtc(DateTime pktWall) =>
        DateTime.SpecifyKind(pktWall - FixedOffset, DateTimeKind.Utc);

    public static string ToIsoString(DateTime value) =>
        ToPkt(value).ToString("yyyy-MM-dd'T'HH:mm:ss.fff", CultureInfo.InvariantCulture)
        + "+" + FixedOffset.ToString(@"hh\:mm", CultureInfo.InvariantCulture);

    /// <summary>Formats a value for a human reader, in Pakistan time.</summary>
    public static string FormatForDisplay(DateTime value, string format = "dd MMM yyyy, h:mm tt") =>
        ToPkt(value).ToString(format, CultureInfo.InvariantCulture);

    // ------------------------------------------------------------
    // INTERNAL
    // ------------------------------------------------------------

    private static TimeZoneInfo ResolveZone()
    {
        // IANA first, then the Windows id, then a fixed +05:00 zone.
        // PKT has no DST, so the fallback is exact.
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
                // corrupt tz data, try the next id
            }
        }

        return TimeZoneInfo.CreateCustomTimeZone(
            "PKT-Fallback",
            FixedOffset,
            "Pakistan Standard Time (fallback)",
            "PKT");
    }
}
