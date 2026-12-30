using System.Data;
using System.Security.Claims;
using FloraBot.Api.Data;
using FloraBot.Api.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace FloraBot.Api.Modules.KioskOps;

public static class KioskOpsReadEndpoints
{
    public static void MapKioskOpsReads(this WebApplication app)
    {
        app.MapGet("/api/kiosks", async (int? page, int? pageSize, FloraDbContext db, CancellationToken ct) =>
        {
            var paging = PageRequest.Create(page, pageSize);
            var rows = await db.Kiosks.AsNoTracking().Where(x => x.Status != "DISABLED")
            .OrderBy(x => x.Code).ThenBy(x => x.Id).Skip(paging.Offset).Take(paging.PageSize + 1)
            .Select(x => new PublicKioskDto(
                x.Id,
                x.Code,
                x.Name,
                x.Address,
                x.Region,
                x.Status,
                x.Latitude,
                x.Longitude,
                x.Latitude != null && x.Longitude != null && x.Address != null && x.Address.Trim() != ""
            )).ToListAsync(ct);
            return Results.Ok(paging.CreateResponse(rows));
        })
        .AllowAnonymous()
        .WithTags("KioskOps")
        .WithSummary("Danh sách kiosk công khai")
        .Produces<PagedListResponse<PublicKioskDto>>();
        app.MapGet("/api/me/kiosks/{kioskId:guid}/slots", async (Guid kioskId, int? page, int? pageSize, FloraDbContext db, HttpContext http, CancellationToken ct) =>
        {
            if (!Guid.TryParse(http.User.FindFirstValue("seller_id"), out var sellerId)) return Results.Forbid();
            // Payment, bouquet and slot reads must describe the same database snapshot.
            await using var snapshot = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
            var kiosk = await db.Kiosks.AsNoTracking().Where(x => x.Id == kioskId && x.SellerId == sellerId)
                .Select(x => new { x.Code, x.Name, x.Address }).SingleOrDefaultAsync(ct);
            if (kiosk is null) return Results.NotFound();
            http.Response.Headers.CacheControl = "no-store";
            var paging = PageRequest.Create(page, pageSize);
            // The global seller filter uses Slot.CurrentSellerId, which is null for FREE slots.
            // Ownership was checked above against Kiosk.SellerId, so scope this unfiltered slot read by kiosk.
            var slots = await db.Slots.IgnoreQueryFilters().AsNoTracking().Where(x => x.KioskId == kioskId)
                .OrderBy(x => x.SlotCode).ThenBy(x => x.Id)
                .Skip(paging.Offset).Take(paging.PageSize + 1)
                .Select(x => new { x.Id, x.KioskId, x.SlotCode, x.Status, x.Zone, x.BouquetId, x.HoldOrderId }).ToListAsync(ct);
            var hasMore = slots.Count > paging.PageSize;
            slots = slots.Take(paging.PageSize).ToList();
            var sensorCapabilities = new Dictionary<Guid, (bool Enabled, bool Ready, bool ManualRetry)>();
            await using (var sensorCmd = new NpgsqlCommand("""
                SELECT s.id, COALESCE(c.enabled, false), COALESCE(c.door_verified, false),
                       COALESCE(c.presence_verified, false),
                       COALESCE(c.enabled AND c.supports_manual_retry AND c.manual_retry_hardware_id = k.hardware_id
                           AND c.relay_channel = s.relay_channel, false)
                       OR EXISTS (
                           SELECT 1 FROM kiosk_ops.slot_maintenance_sessions m
                           WHERE m.slot_id = s.id AND m.kiosk_id = k.id AND m.actor_id = @actor
                             AND m.seller_id = @seller AND m.stage IN ('AwaitLoading', 'AwaitRemoval')
                             AND flow.seller_verified_unlock_retry(m.current_cmd_id)
                             AND NOT EXISTS (SELECT 1 FROM kiosk_ops.manual_unlock_retries r
                                 WHERE r.parent_cmd_id = m.current_cmd_id)
                       ),
                       COALESCE(c.relay_channel = s.relay_channel, false)
                FROM kiosk_ops.slots s
                JOIN kiosk_ops.kiosks k ON k.id = s.kiosk_id
                LEFT JOIN kiosk_ops.slot_sensor_capabilities c ON c.slot_id = s.id AND c.kiosk_id = s.kiosk_id
                WHERE s.kiosk_id = @kiosk
                """, (NpgsqlConnection)db.Database.GetDbConnection(),
                (NpgsqlTransaction)db.Database.CurrentTransaction!.GetDbTransaction()))
            {
                sensorCmd.Parameters.AddWithValue("kiosk", kioskId);
                sensorCmd.Parameters.AddWithValue("seller", sellerId);
                sensorCmd.Parameters.AddWithValue("actor", Guid.TryParse(http.User.FindFirstValue("sub"), out var actorId)
                    && http.User.IsInRole("SELLER") ? actorId : Guid.Empty);
                await using var sensorRows = await sensorCmd.ExecuteReaderAsync(ct);
                while (await sensorRows.ReadAsync(ct))
                {
                    var enabled = sensorRows.GetBoolean(1);
                    sensorCapabilities[sensorRows.GetGuid(0)] =
                        (enabled, enabled && sensorRows.GetBoolean(2) && sensorRows.GetBoolean(3)
                            && sensorRows.GetBoolean(5),
                            sensorRows.GetBoolean(4));
                }
            }
            var inventoryTasks = await SlotInventoryAssignments.ReadAsync(
                (NpgsqlConnection)db.Database.GetDbConnection(), (NpgsqlTransaction)snapshot.GetDbTransaction(),
                kioskId, sellerId, ct);
            var bouquetIds = slots.Where(x => x.BouquetId.HasValue).Select(x => x.BouquetId!.Value).ToArray();
            var faultSlotIds = slots.Where(x => x.Status == "FAULT").Select(x => x.Id).ToArray();
            var faultReports = await db.Disputes.AsNoTracking()
                .Where(x => x.KioskId == kioskId && x.SlotId.HasValue && faultSlotIds.Contains(x.SlotId.Value)
                    && x.Kind == "DEVICE_FAULT" && x.Status == "OPEN")
                .GroupBy(x => x.SlotId!.Value)
                .Select(group => new { SlotId = group.Key, ReportedAt = group.Max(x => x.CreatedAt) })
                .ToDictionaryAsync(x => x.SlotId, x => (DateTime?)x.ReportedAt, ct);
            var bouquets = await db.Bouquets.AsNoTracking().Where(x => bouquetIds.Contains(x.Id))
                .Select(x => new { x.Id, x.ProductId, x.QrCode, x.PriceSnapshot, x.SellableUntil, x.Status })
                .ToDictionaryAsync(x => x.Id, ct);
            var orderRows = await db.OrderItems.AsNoTracking()
                .Where(x => x.ItemType == "BOUQUET" && x.BouquetId.HasValue && x.SlotId.HasValue
                    && bouquetIds.Contains(x.BouquetId.Value)
                    && x.Order.SellerId == sellerId && x.Order.KioskId == kioskId)
                .Select(x => new
                {
                    SlotId = x.SlotId!.Value,
                    BouquetId = x.BouquetId!.Value,
                    x.OrderId,
                    x.Order.CheckoutId,
                    x.Order.OrderCode,
                    x.Order.Status,
                    x.Order.CreatedAt
                })
                .ToListAsync(ct);
            var orderLookup = orderRows.ToLookup(x => (x.SlotId, x.BouquetId));
            var current = slots.Select(slot =>
            {
                var bouquet = slot.BouquetId.HasValue ? bouquets.GetValueOrDefault(slot.BouquetId.Value) : null;
                var candidates = orderLookup[(slot.Id, slot.BouquetId ?? Guid.Empty)];
                var order = slot.HoldOrderId.HasValue
                    ? candidates.FirstOrDefault(x => x.OrderId == slot.HoldOrderId.Value)
                    : slot.Status is "PENDING_REMOVAL" or "PENDING_RELEASE" or "FAULT" || bouquet?.Status == "SOLD"
                        ? candidates.OrderByDescending(x => x.CreatedAt).ThenByDescending(x => x.OrderId).FirstOrDefault()
                        : null;
                return new { Slot = slot, Bouquet = bouquet, Order = order };
            }).ToList();
            // Payment has no SellerId filter: query only checkouts selected from this Seller's own orders.
            var checkoutIds = current.Where(x => x.Order is not null).Select(x => x.Order!.CheckoutId).Distinct().ToArray();
            var charges = await db.Payments.AsNoTracking()
                .Where(x => x.Kind == "CHARGE" && x.Purpose == "ORDER_CHECKOUT"
                    && x.CheckoutId.HasValue && checkoutIds.Contains(x.CheckoutId.Value))
                .Select(x => new { CheckoutId = x.CheckoutId!.Value, x.Status })
                .ToDictionaryAsync(x => x.CheckoutId, x => x.Status, ct);
            var response = current.Select(x =>
            {
                var slot = x.Slot;
                var bouquet = x.Bouquet;
                var order = x.Order;
                var sensor = sensorCapabilities.GetValueOrDefault(slot.Id);
                return new SellerSlotResponse(slot.Id, slot.KioskId, slot.SlotCode, slot.Status, slot.Zone, slot.BouquetId,
                    kiosk.Code, kiosk.Name, kiosk.Address, bouquet?.ProductId, bouquet?.QrCode,
                    bouquet?.PriceSnapshot, bouquet?.SellableUntil, bouquet?.Status,
                    order?.OrderId, order?.OrderCode, order?.Status,
                    order is null ? null : charges.GetValueOrDefault(order.CheckoutId),
                    sensor.Enabled, sensor.Ready, sensor.ManualRetry, faultReports.GetValueOrDefault(slot.Id),
                    inventoryTasks.GetValueOrDefault(slot.Id));
            }).ToList();
            await snapshot.CommitAsync(ct);
            return Results.Ok(new PagedListResponse<SellerSlotResponse>(response, paging.Page, paging.PageSize, hasMore));
        })
        .RequireAuthorization("Seller")
        .WithTags("KioskOps")
        .WithSummary("Danh sách các ô trong kiosk đang được Seller đăng nhập quản lý")
        .WithDescription("status là trạng thái ô; bouquetStatus là trạng thái bó đang nằm trong ô. orderId/orderCode/orderStatus/paymentStatus mô tả đơn đang giữ bó này, hoặc đơn gần nhất khi ô chờ thu hồi. paymentStatus chỉ lấy từ khoản CHARGE. Ô trống hoặc hoa đang bán lại không mang trạng thái đơn cũ.")
        .Produces<PagedListResponse<SellerSlotResponse>>();
        app.MapGet("/api/admin/kiosks", async (int? page, int? pageSize, FloraDbContext db, HttpContext http, CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            var paging = PageRequest.Create(page, pageSize);
            var rows = await db.Kiosks.AsNoTracking().OrderBy(x => x.Code).ThenBy(x => x.Id)
                .Skip(paging.Offset).Take(paging.PageSize + 1)
                .Select(x => new AdminKioskResponse(x.Id, x.Code, x.Name, x.Status, x.SellerId,
                    db.Sellers.Where(s => s.Id == x.SellerId).Select(s => s.ShopName).FirstOrDefault(), x.Slots.Count))
                .ToListAsync(ct);
            return Results.Ok(paging.CreateResponse(rows));
        }).RequireAuthorization("Admin").Produces<PagedListResponse<AdminKioskResponse>>();
        app.MapGet("/api/admin/slots", async (int? page, int? pageSize, FloraDbContext db, HttpContext http, CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            var paging = PageRequest.Create(page, pageSize);
            var rows = await db.Slots.AsNoTracking().OrderBy(x => x.Kiosk.Code).ThenBy(x => x.SlotCode).ThenBy(x => x.Id)
                .Skip(paging.Offset).Take(paging.PageSize + 1)
                .Select(x => new AdminSlotResponse(x.Id, x.KioskId, x.SlotCode, x.Status, x.Zone, x.CurrentSellerId, x.BouquetId,
                    x.Kiosk.Code, x.Kiosk.Name, x.Kiosk.Address, x.Kiosk.Status)).ToListAsync(ct);
            return Results.Ok(paging.CreateResponse(rows));
        }).RequireAuthorization("Admin").Produces<PagedListResponse<AdminSlotResponse>>();
    }
    private static bool SameSeller(HttpContext http, Guid id) => http.User.IsInRole("ADMIN") || http.User.FindFirstValue("seller_id") == id.ToString();
}

public sealed record AdminKioskResponse(Guid Id, string Code, string Name, string Status, Guid? SellerId, string? SellerName, int SlotCount);
public sealed record PublicKioskDto(Guid Id, string Code, string Name, string Address, string Region, string Status, double? Latitude, double? Longitude, bool LocationComplete);
