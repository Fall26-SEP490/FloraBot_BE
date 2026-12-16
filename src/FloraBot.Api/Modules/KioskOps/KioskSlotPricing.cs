namespace FloraBot.Api.Modules.KioskOps;

// Kept for consumers deserializing historic pricing snapshots. New rental offers
// publish their total annual price through /api/kiosk-rental-inventory.
[Obsolete("Slot pricing is retired. Use per-kiosk annualRentalPrice.")]
public sealed record KioskSlotPricingResponse(
    long? AnnualSlotPrice,
    int Version,
    bool Configured,
    DateTime? UpdatedAt,
    int TermMonths = 12,
    int MinSlots = 1,
    int MaxSlots = 50);

[Obsolete("Slot pricing is retired. Update an inventory kiosk instead.")]
public sealed record UpdateKioskSlotPricingRequest(long AnnualSlotPrice, int ExpectedVersion);

public static class KioskSlotPricing
{
    public static void MapKioskSlotPricing(this WebApplication app)
    {
        // Return an explicit retirement response to old clients rather than
        // allowing a global price edit that no longer affects new contracts.
        app.MapGet("/api/kiosk-packages", () => Results.Problem(statusCode: 410,
            detail: "Bảng giá theo ô đã ngừng sử dụng. Hãy chọn tủ tại /api/kiosk-rental-inventory."))
            .AllowAnonymous().ExcludeFromDescription();

        app.MapPut("/api/operations/kiosk-pricing", () => Results.Problem(statusCode: 410,
            detail: "Giá theo ô đã ngừng sử dụng. Manager đặt giá năm của từng tủ tại /api/operations/kiosks."))
            .RequireAuthorization("OperationsManager").ExcludeFromDescription();
    }
}
