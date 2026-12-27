using FloraBot.Api.Modules.Identity;
using FloraBot.Api.Modules.Catalog;
using FloraBot.Api.Modules.KioskOps;
using FloraBot.Api.ReadModels;

namespace FloraBot.Api.Infrastructure;

public sealed record ProductResponse(
    Guid Id,
    string Name,
    string? Description,
    long Price,
    List<string> Tags,
    string Status,
    int? ShelfLifeHours,
    string? InventoryKind = null,
    decimal? LengthCm = null,
    decimal? WidthCm = null,
    decimal? HeightCm = null,
    int Quantity = 0);
public sealed record SubscriptionResponse(Guid Id, DateOnly PeriodFrom, DateOnly PeriodTo, long Price, string Status, Guid? KioskId,
    string? KioskCode = null, string? KioskName = null, DateTime? ExpiresAt = null, string? ReminderStatus = null,
    string? TerminationReason = null);
public sealed record SubscriptionOverviewResponse(List<SubscriptionResponse> Subscriptions,
    int Page = 1, bool HasMore = false);
public sealed record KioskCatalogResponse(Guid BouquetId, string Name, long Price, string SlotCode, string ShopName, string? ImageUrl = null, string[]? Tags = null);
public sealed record AdminSellerResponse(Guid Id, string ShopName, string Status, string Phone, string? Address);
public sealed record AdminSlotResponse(Guid Id, Guid KioskId, string SlotCode, string Status, string? Zone, Guid? CurrentSellerId, Guid? BouquetId, string KioskCode, string KioskName, string KioskAddress, string KioskStatus);
public sealed record SellerSlotResponse(Guid Id, Guid KioskId, string SlotCode, string Status, string? Zone, Guid? BouquetId, string KioskCode, string KioskName, string KioskAddress, Guid? ProductId, string? QrCode, long? PriceSnapshot, DateTime? SellableUntil,
    string? BouquetStatus = null, Guid? OrderId = null, string? OrderCode = null,
    string? OrderStatus = null, string? PaymentStatus = null,
    bool SensorEnabled = false, bool SensorReady = false, bool ManualRetryEnabled = false,
    DateTime? FaultReportedAt = null, SellerSlotInventoryTask? InventoryTask = null);
public sealed record SellerSlotInventoryTask(Guid Id, string Action, string Status, int Version, bool CanCancel);

public static class ReadEndpoints
{
    public static void MapReads(this WebApplication app)
    {
        app.MapIdentityReads();
        app.MapCatalogReads();
        app.MapKioskOpsReads();
        app.MapScreenReads();
        app.MapAdminSellerOrders();
    }
}
