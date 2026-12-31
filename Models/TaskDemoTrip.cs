namespace TODOLISTAPI.Models;

/// <summary>One isolated simulation run for a group arrival task.</summary>
public partial class TaskDemoTrip
{
    public int TaskId { get; set; }
    public bool IsRunning { get; set; }
    public bool ArrivalNotified { get; set; }

    /// <summary>
    /// Second, independent idempotency latch for the demo's own
    /// "all members reached the destination" notification — mirrors
    /// ArrivalNotified above exactly, but for the destination stage.
    /// Never reused across the two; resetting one via demo-trip/reset
    /// resets both, but they are set independently as each stage completes.
    /// </summary>
    public bool DestinationArrivalNotified { get; set; }

    public DateTime StartedAt { get; set; }
    public DateTime? CompletedAt { get; set; }
    public virtual Task Task { get; set; } = null!;
    public virtual ICollection<TaskDemoTripMember> Members { get; set; } = new List<TaskDemoTripMember>();
}

/// <summary>Simulated member positions; never shares columns with real GPS.</summary>
public partial class TaskDemoTripMember
{
    public int Id { get; set; }
    public int TaskId { get; set; }
    public int UserId { get; set; }
    public decimal Latitude { get; set; }
    public decimal Longitude { get; set; }
    public double DistanceMeters { get; set; }
    public bool HasArrived { get; set; }
    public bool IsRunning { get; set; }
    public DateTime? ArrivedAt { get; set; }
    public DateTime UpdatedAt { get; set; }

    // Building/destination stages, mirroring TaskRequiredMember's
    // equivalent fields so the demo path can share the exact same
    // GroupArrivalService.EvaluateStages business logic as real GPS.
    // No altitude fields here — the demo has no real sensor, floor
    // estimation is a real-GPS-only concept.
    public bool HasReachedBuilding { get; set; }
    public DateTime? BuildingReachedAt { get; set; }
    public bool HasReachedDestination { get; set; }
    public DateTime? DestinationArrivedAt { get; set; }
    public int DestinationConsecutiveInsideCount { get; set; }

    public virtual TaskDemoTrip Trip { get; set; } = null!;
    public virtual User User { get; set; } = null!;
}
