using FloraBot.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace FloraBot.Api.Modules.KioskOps;

internal static class KioskRentalInventory
{
    internal static IQueryable<KioskRentalOfferResponse> AvailableOffers(FloraDbContext db)
    {
        // The rental catalog exposes unassigned stock, which the normal Seller filter
        // deliberately hides. Scope the bypass to this projection and explicitly
        // exclude owned/occupied stock and reservations or assignments from any Seller.
        var reservedIds = db.KioskApplications.IgnoreQueryFilters().AsNoTracking()
            .Where(a => a.AssignedKioskId.HasValue &&
                (a.Status == "AWAITING_PAYMENT" || a.Status == "PAID_REVIEW" || a.Status == "CONFIRMED" ||
                 a.Status == "SCHEDULED" || a.Status == "INSTALLING" || a.Status == "AWAITING_HANDOVER" ||
                 a.Status == "ACTIVE" || a.Status == "REFUND_PENDING"))
            .Select(a => a.AssignedKioskId!.Value);

        return db.Kiosks.IgnoreQueryFilters().AsNoTracking()
            .Where(k => k.SellerId == null && k.AnnualRentalPrice > 0 &&
                k.Status != "DISABLED" && k.Status != "MAINTENANCE" &&
                k.RequestedApplicationId == null && !reservedIds.Contains(k.Id))
            .Where(k => k.Slots.Any() && k.Slots.All(s => s.Status == "FREE" && s.CurrentSellerId == null &&
                s.BouquetId == null && s.HoldUntil == null && s.HoldOrderId == null &&
                !db.SlotAssignments.IgnoreQueryFilters().Any(a => a.SlotId == s.Id && a.Status == "ACTIVE")))
            .OrderBy(k => k.Code)
            .Select(k => new KioskRentalOfferResponse(
                k.Id, k.Code, k.Name, k.Address, k.Region, k.Status, k.Slots.Count,
                k.Slots.Count(s => s.Zone == "WALK_IN"), k.Slots.Count(s => s.Zone == "PREORDER"),
                k.AnnualRentalPrice!.Value, k.Latitude, k.Longitude));
    }
}
