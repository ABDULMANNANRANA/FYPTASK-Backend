using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using TODOLISTAPI.Models;

namespace TODOLISTAPI.Services;

// ============================================================
// VIP PERSON MATCHING
// ------------------------------------------------------------
// A VipPerson row (see Models/VipPerson.cs) has no link to a
// registered account by design — it's a private note, not a
// relationship to another user. The ONLY field that can ever
// connect a VIP note to a real registered account elsewhere in the
// app is a matching, normalized phone number. This is the single
// place that does that resolution, reusing the exact phone
// normalization TaskRecipientDirectory already uses for contact
// matching — nothing new invented.
// ============================================================
public static class VipPersonMatcher
{
    /// <summary>
    /// Every active registered user id whose phone number matches one of
    /// the viewer's own VIP persons. A VIP person with no phone number,
    /// or a phone that matches no registered account, simply isn't in
    /// the result — there is no other way to link the two.
    /// </summary>
    public static async Task<HashSet<int>> GetVipUserIdsAsync(
        TodoSmartAlertsContext db, int viewerUserId, CancellationToken ct = default)
    {
        var vipPhones = await db.VipPersons.AsNoTracking()
            .Where(v => v.UserId == viewerUserId && v.PhoneNumber != null)
            .Select(v => v.PhoneNumber!)
            .ToListAsync(ct);

        var normalizedVipPhones = vipPhones
            .Select(TaskRecipientDirectory.NormalizePhone)
            .Where(p => p.Length > 0)
            .ToHashSet();

        if (normalizedVipPhones.Count == 0)
        {
            return new HashSet<int>();
        }

        var users = await db.Users.AsNoTracking()
            .Where(u => u.IsActive == true && u.PhoneNumber != null)
            .Select(u => new { u.Id, u.PhoneNumber })
            .ToListAsync(ct);

        return users
            .Where(u => normalizedVipPhones.Contains(TaskRecipientDirectory.NormalizePhone(u.PhoneNumber)))
            .Select(u => u.Id)
            .ToHashSet();
    }

    /// <summary>Single-candidate convenience wrapper (e.g. one forward recipient).</summary>
    public static async Task<bool> IsVipAsync(
        TodoSmartAlertsContext db, int viewerUserId, int candidateUserId, CancellationToken ct = default)
    {
        var ids = await GetVipUserIdsAsync(db, viewerUserId, ct);
        return ids.Contains(candidateUserId);
    }
}
