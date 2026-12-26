using System.Security.Claims;
using FloraBot.Api.Infrastructure;
using Npgsql;
using NpgsqlTypes;

namespace FloraBot.Api.Modules.KioskOps;

public sealed record SellerLayoutSlot(Guid Id, string Code, string? Zone, long Version, string? Reason);
public sealed record SellerLayout(string Revision, string? Blocked, int Waiting, bool OtherPreorder, SellerLayoutSlot[] Slots);
public sealed record SwitchSlots(Guid[] SlotIds, string Zone, string Revision);
public sealed record RequestSlotLayout(int WalkInSlots, int PreorderSlots, string Reason);
public sealed record ReviewSlotLayout(Guid[]? PreorderSlotIds, string? Note);
public sealed record SlotLayoutRequestView(Guid Id, Guid KioskId, Guid SellerId, int WalkInSlots,
    int PreorderSlots, string Reason, string Status, DateTime CreatedAt, DateTime? ReviewedAt, string? ReviewNote);

public static class SlotLayoutRequests
{
    public static void MapSlotLayoutRequests(this WebApplication app)
    {
        const string layoutPath = "/api/me/kiosks/{kioskId:guid}/slot-layout";
        app.MapGet(layoutPath, async (Guid kioskId, HttpContext http, NpgsqlDataSource data, CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            if (!Guid.TryParse(http.User.FindFirstValue("sub"), out var actor)) return Results.Unauthorized();
            try
            {
                await using var command = data.CreateCommand("SELECT flow.seller_layout(@actor,@kiosk)::text");
                command.Parameters.AddWithValue("actor", actor);
                command.Parameters.AddWithValue("kiosk", kioskId);
                var json = (string)(await command.ExecuteScalarAsync(ct))!;
                return Results.Text(json, "application/json");
            }
            catch (PostgresException ex) { return Error(ex); }
        }).RequireAuthorization("Seller").WithTags("KioskOps").Produces<SellerLayout>().Produces(403);

        app.MapPost(layoutPath, async (Guid kioskId, SwitchSlots input, HttpContext http, NpgsqlDataSource data, CancellationToken ct) =>
        {
            if (!Guid.TryParse(http.User.FindFirstValue("sub"), out var actor)) return Results.Unauthorized();
            if (input.SlotIds is not { Length: > 0 and <= 50 } || input.Zone is not ("PREORDER" or "WALK_IN")
                || string.IsNullOrWhiteSpace(input.Revision)) return Results.BadRequest();
            try
            {
                await using var command = data.CreateCommand(
                    "SELECT flow.apply_seller_layout(@actor,@kiosk,@slots,@zone,@revision)");
                command.Parameters.AddWithValue("actor", actor);
                command.Parameters.AddWithValue("kiosk", kioskId);
                command.Parameters.AddWithValue("slots", input.SlotIds);
                command.Parameters.AddWithValue("zone", input.Zone);
                command.Parameters.AddWithValue("revision", input.Revision);
                await command.ExecuteScalarAsync(ct);
                return Results.NoContent();
            }
            catch (PostgresException ex) { return Error(ex); }
        }).RequireAuthorization("Seller").WithTags("KioskOps").Produces(204).Produces(400).Produces(403).ProducesProblem(409);

        app.MapPost("/api/me/kiosks/{kioskId:guid}/layout-requests", async (
            Guid kioskId, RequestSlotLayout input, HttpContext http, NpgsqlDataSource data, CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            if (!Guid.TryParse(http.User.FindFirstValue("sub"), out var actor)) return Results.Unauthorized();
            try
            {
                await using var command = data.CreateCommand(
                    "SELECT flow.request_slot_layout_change(@actor,@kiosk,@walk,@pre,@reason)");
                command.Parameters.AddWithValue("actor", actor);
                command.Parameters.AddWithValue("kiosk", kioskId);
                command.Parameters.AddWithValue("walk", input.WalkInSlots);
                command.Parameters.AddWithValue("pre", input.PreorderSlots);
                command.Parameters.AddWithValue("reason", input.Reason ?? "");
                var id = (Guid)(await command.ExecuteScalarAsync(ct))!;
                return Results.Created($"/api/me/kiosks/{kioskId}/layout-requests", new { id });
            }
            catch (PostgresException ex) { return Error(ex); }
        }).RequireAuthorization("Merchant").WithTags("KioskOps").Produces(201).ProducesProblem(400).Produces(403).ProducesProblem(409);

        app.MapGet("/api/me/kiosks/{kioskId:guid}/layout-requests", async (
            Guid kioskId, int? page, int? pageSize, HttpContext http, NpgsqlDataSource data, CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            if (!Guid.TryParse(http.User.FindFirstValue("seller_id"), out var seller)) return Results.Forbid();
            var paging = PageRequest.Create(page, pageSize);
            await using var command = data.CreateCommand("""
                SELECT r.id,r.kiosk_id,r.seller_id,r.walk_in_slots,r.preorder_slots,r.reason,r.status,
                       r.created_at,r.reviewed_at,r.review_note
                FROM kiosk_ops.slot_layout_requests r JOIN kiosk_ops.kiosks k ON k.id=r.kiosk_id
                WHERE r.kiosk_id=@kiosk AND r.seller_id=@seller AND k.seller_id=@seller
                ORDER BY r.created_at DESC,r.id DESC LIMIT @limit OFFSET @offset
                """);
            command.Parameters.AddWithValue("kiosk", kioskId);
            command.Parameters.AddWithValue("seller", seller);
            command.Parameters.AddWithValue("limit", paging.PageSize + 1);
            command.Parameters.AddWithValue("offset", paging.Offset);
            return Results.Ok(paging.CreateResponse(await Read(command, ct)));
        }).RequireAuthorization("Merchant").WithTags("KioskOps").Produces<PagedListResponse<SlotLayoutRequestView>>();

        app.MapGet("/api/operations/kiosk-layout-requests", async (
            string? status, int? page, int? pageSize, HttpContext http, NpgsqlDataSource data, CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            if (status is not (null or "PENDING" or "APPROVED" or "REJECTED")) return Results.BadRequest();
            var paging = PageRequest.Create(page, pageSize);
            await using var command = data.CreateCommand("""
                SELECT id,kiosk_id,seller_id,walk_in_slots,preorder_slots,reason,status,
                       created_at,reviewed_at,review_note
                FROM kiosk_ops.slot_layout_requests
                WHERE (@status IS NULL OR status=@status) AND status<>'APPLYING'
                ORDER BY created_at DESC,id DESC LIMIT @limit OFFSET @offset
                """);
            command.Parameters.Add("status", NpgsqlDbType.Text).Value = (object?)status ?? DBNull.Value;
            command.Parameters.AddWithValue("limit", paging.PageSize + 1);
            command.Parameters.AddWithValue("offset", paging.Offset);
            return Results.Ok(paging.CreateResponse(await Read(command, ct)));
        }).RequireAuthorization("OperationsManager").WithTags("KioskOps").Produces<PagedListResponse<SlotLayoutRequestView>>();

        app.MapPost("/api/operations/kiosk-layout-requests/{requestId:guid}/review", async (
            Guid requestId, ReviewSlotLayout input, HttpContext http, NpgsqlDataSource data, CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            if (!Guid.TryParse(http.User.FindFirstValue("sub"), out var actor)) return Results.Unauthorized();
            try
            {
                await using var command = data.CreateCommand(
                    "SELECT flow.review_slot_layout_change(@actor,@request,@slots,@note)");
                command.Parameters.AddWithValue("actor", actor);
                command.Parameters.AddWithValue("request", requestId);
                command.Parameters.Add("slots", NpgsqlDbType.Array | NpgsqlDbType.Uuid).Value =
                    (object?)input.PreorderSlotIds ?? DBNull.Value;
                command.Parameters.Add("note", NpgsqlDbType.Text).Value = (object?)input.Note ?? DBNull.Value;
                await command.ExecuteNonQueryAsync(ct);
                return Results.Ok(new { status = input.PreorderSlotIds is null ? "REJECTED" : "APPROVED" });
            }
            catch (PostgresException ex) { return Error(ex); }
        }).RequireAuthorization("OperationsManager").WithTags("KioskOps").Produces(200).ProducesProblem(400).Produces(403).ProducesProblem(409);
    }

    private static async Task<List<SlotLayoutRequestView>> Read(NpgsqlCommand command, CancellationToken ct)
    {
        var list = new List<SlotLayoutRequestView>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            list.Add(new(reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2), reader.GetInt32(3),
                reader.GetInt32(4), reader.GetString(5), reader.GetString(6), reader.GetDateTime(7),
                reader.IsDBNull(8) ? null : reader.GetDateTime(8), reader.IsDBNull(9) ? null : reader.GetString(9)));
        return list;
    }

    private static IResult Error(PostgresException ex) => ex.SqlState switch
    {
        "42501" => Results.Forbid(),
        "22023" or "23514" => Results.Problem(statusCode: 400, detail: ex.MessageText),
        "55000" => Results.Problem(statusCode: 503, detail: ex.MessageText),
        "55P03" or "40P01" or "40001" or "23505" => Results.Problem(statusCode: 409, detail: "Tủ đang được cập nhật. Hãy tải lại danh sách ô."),
        "P0001" => Results.Problem(statusCode: 409, detail: ex.MessageText),
        _ => throw ex
    };
}
