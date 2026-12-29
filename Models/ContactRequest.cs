namespace TODOLISTAPI.Models;
using TODOLISTAPI.Services;

// One reusable row per unordered pair; Version invalidates stale accept/reject/cancel actions.
public class ContactRequest
{
    public int Id { get; set; }
    public int LowerUserId { get; set; }
    public int UpperUserId { get; set; }
    public int SenderUserId { get; set; }
    public int RecipientUserId { get; set; }
    public string? SenderAlias { get; set; }
    public string Status { get; set; } = "Pending";
    public Guid Version { get; set; } = Guid.NewGuid();
    public DateTime CreatedAt { get; set; } = AppClock.Now;
    public DateTime UpdatedAt { get; set; } = AppClock.Now;
}
