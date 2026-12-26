using System.Security.Claims;
using DotNetCore.CAP;
using FloraBot.Api.Infrastructure;
using FloraBot.Api.Modules.Notify;
using FloraBot.Api.Modules.KioskOps;
using Npgsql;

namespace FloraBot.Api.Modules.Ordering;

public sealed record PreorderRetrievalItem(Guid RequestId, Guid OrderId, string OrderCode, string ProductName,
    string KioskName, string SlotCode, string CustomerName, string State, Guid? TaskId,
    Guid? AssigneeId, string? AssigneeName, DateTimeOffset CreatedAt, Guid KioskId, Guid SlotId,
    Guid BouquetId, Guid? SelfSessionId, string? ShopAddress, DateTimeOffset? StorePickupBefore, string? ReviewReason);
public sealed record PreorderStorePickupInput(string Action, string? Address, string? Hours, string? Code, string? Reason);
public sealed record PreorderStorePickupResult(Guid OrderId);
public sealed record AssignPreorderRetrievalInput(Guid Id, Guid AssigneeId, string Instructions);

public static class PreorderRetrievals
{
    public static void MapPreorderRetrievals(this WebApplication app)
    {
        app.MapGet("/api/sellers/{sellerId:guid}/preorder-retrievals", ListAsync)
            .RequireAuthorization("Seller", "SameSeller").WithTags("Ordering")
            .WithSummary("Các đơn đặt trước quá hạn cần shop thu hồi hoa")
            .Produces<PagedListResponse<PreorderRetrievalItem>>();
        app.MapPost("/api/sellers/{sellerId:guid}/preorder-retrievals/{requestId:guid}/assignment", AssignAsync)
            .RequireAuthorization("Seller", "SameSeller").WithTags("Ordering")
            .WithSummary("Giao việc thu hồi hoa preorder quá hạn cho nhân viên shop")
            .Produces<StaffTaskResult>();
        app.MapPost("/api/sellers/{sellerId:guid}/preorder-retrievals/{requestId:guid}/store-pickup", StorePickupAsync)
            .RequireAuthorization("Seller", "SameSeller").WithTags("Ordering")
            .WithSummary("Xác nhận hoa về shop, xác nhận giao, báo hoa không đạt hoặc yêu cầu hoàn tiền")
            .Produces<PreorderStorePickupResult>().ProducesProblem(StatusCodes.Status409Conflict);
    }

    private static async Task<IResult> ListAsync(Guid sellerId, int? page, int? pageSize, HttpContext http, NpgsqlDataSource data, CancellationToken ct)
    {
        if (!SameSeller(http, sellerId)) return Results.Forbid();
        var paging = PageRequest.Create(page, pageSize);
        await using var cmd = data.CreateCommand("""
            SELECT r.request_id,r.order_id,o.order_code,p.name,k.name,s.slot_code,u.full_name,r.state,r.task_id,
                   t.assignee_id,staff.full_name,r.created_at,r.kiosk_id,r.slot_id,r.bouquet_id,
                   r.self_session_id,shop.address,r.store_pickup_before,r.review_reason
            FROM ordering.preorder_retrievals r
            JOIN ordering.web_requests w ON w.id=r.request_id AND w.seller_id=r.seller_id
            JOIN ordering.orders o ON o.id=r.order_id
            JOIN catalog.flower_products p ON p.id=w.product_id
            JOIN kiosk_ops.kiosks k ON k.id=r.kiosk_id
            JOIN kiosk_ops.slots s ON s.id=r.slot_id
            JOIN identity.users u ON u.id=w.customer_id
            JOIN identity.sellers shop ON shop.id=r.seller_id
            LEFT JOIN kiosk_ops.staff_tasks t ON t.id=r.task_id
            LEFT JOIN identity.users staff ON staff.id=t.assignee_id
            WHERE r.seller_id=@seller AND o.status IN ('PAID','DISPENSING')
              AND w.state IN ('RETRIEVAL_PENDING','STORE_PICKUP_READY','STORE_PICKUP_REVIEW')
              AND r.state<>'COLLECTED'
            ORDER BY r.created_at DESC,r.request_id
            LIMIT @limit OFFSET @offset
            """);
        cmd.Parameters.AddWithValue("seller", sellerId);
        cmd.Parameters.AddWithValue("limit", paging.PageSize + 1);
        cmd.Parameters.AddWithValue("offset", paging.Offset);
        var rows = new List<PreorderRetrievalItem>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            rows.Add(new(reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2), reader.GetString(3),
                reader.GetString(4), reader.GetString(5), reader.GetString(6), reader.GetString(7),
                reader.IsDBNull(8) ? null : reader.GetGuid(8), reader.IsDBNull(9) ? null : reader.GetGuid(9),
                reader.IsDBNull(10) ? null : reader.GetString(10), reader.GetFieldValue<DateTimeOffset>(11),
                reader.GetGuid(12), reader.GetGuid(13), reader.GetGuid(14),
                reader.IsDBNull(15) ? null : reader.GetGuid(15),
                reader.IsDBNull(16) ? null : reader.GetString(16),
                reader.IsDBNull(17) ? null : reader.GetFieldValue<DateTimeOffset>(17),
                reader.IsDBNull(18) ? null : reader.GetString(18)));
        return Results.Ok(paging.CreateResponse(rows));
    }

    private static async Task<IResult> AssignAsync(Guid sellerId, Guid requestId, AssignPreorderRetrievalInput input,
        HttpContext http, NpgsqlDataSource data, CancellationToken ct)
    {
        if (!SameSeller(http, sellerId)) return Results.Forbid();
        if (requestId == Guid.Empty || input.Id == Guid.Empty || input.AssigneeId == Guid.Empty ||
            input.Instructions?.Trim().Length is not (>= 10 and <= 500)) return Results.BadRequest();
        await using var cmd = data.CreateCommand("SELECT flow.assign_preorder_retrieval_task(@id,@actor,@staff,@request,@instructions)");
        cmd.Parameters.AddWithValue("id", input.Id);
        cmd.Parameters.AddWithValue("actor", Guid.Parse(http.User.FindFirstValue("sub")!));
        cmd.Parameters.AddWithValue("staff", input.AssigneeId);
        cmd.Parameters.AddWithValue("request", requestId);
        cmd.Parameters.AddWithValue("instructions", input.Instructions.Trim());
        try
        {
            return await cmd.ExecuteScalarAsync(ct) is Guid task ? Results.Ok(new StaffTaskResult(task)) : Results.NotFound();
        }
        catch (PostgresException ex) when (ex.SqlState is "42501" or "P0002" or "22023" or "40001" or "23505")
        {
            return ex.SqlState switch
            {
                "42501" => Results.Forbid(),
                "P0002" => Results.NotFound(),
                "40001" or "23505" => Results.Conflict(),
                _ => Results.Problem(statusCode: 409, detail: "Yêu cầu thu hồi không còn khả dụng. Tải lại danh sách trước khi phân công.")
            };
        }
    }

    private static async Task<IResult> StorePickupAsync(Guid sellerId, Guid requestId, PreorderStorePickupInput input,
        HttpContext http, NpgsqlDataSource data, ICapPublisher publisher, CancellationToken ct)
    {
        if (!SameSeller(http, sellerId)) return Results.Forbid();
        if (input.Action is not ("READY" or "COLLECT" or "ISSUE" or "REFUND") || requestId == Guid.Empty)
            return Results.BadRequest();

        await using var connection = await data.OpenConnectionAsync(ct);
        using var outbox = await connection.BeginTransactionAsync(publisher, cancellationToken: ct);
        var transaction = (NpgsqlTransaction)outbox.DbTransaction!;
        var watermark = await TransactionChanges.WatermarkAsync(connection, transaction, ct);
        await using var command = new NpgsqlCommand(
            "SELECT flow.update_preorder_store_pickup(@request,@actor,@action,@address,@hours,@code,@reason)",
            connection, transaction);
        command.Parameters.AddWithValue("request", requestId);
        command.Parameters.AddWithValue("actor", Guid.Parse(http.User.FindFirstValue("sub")!));
        command.Parameters.AddWithValue("action", input.Action);
        foreach (var (name, value) in new[] { ("address", input.Address), ("hours", input.Hours),
                     ("code", input.Code), ("reason", input.Reason) })
            command.Parameters.AddWithValue(name, NpgsqlTypes.NpgsqlDbType.Text, (object?)value ?? DBNull.Value);
        try
        {
            var order = (Guid)(await command.ExecuteScalarAsync(ct))!;
            await DomainChanges.PublishAsync(connection, transaction, publisher, watermark, ct);
            await outbox.CommitAsync(ct);
            return Results.Ok(new PreorderStorePickupResult(order));
        }
        catch (PostgresException ex) when (ex.SqlState is "42501" or "P0002" or "22023")
        {
            return ex.SqlState switch
            {
                "42501" => Results.Forbid(),
                "P0002" => Results.NotFound(),
                _ => Results.Problem(statusCode: 409, detail: ex.MessageText)
            };
        }
    }

    private static bool SameSeller(HttpContext http, Guid sellerId) =>
        Guid.TryParse(http.User.FindFirstValue("seller_id"), out var claim) && claim == sellerId;
}
