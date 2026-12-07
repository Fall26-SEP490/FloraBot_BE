using System.Security.Claims;
using FloraBot.Api.Modules.KioskOps;
using Npgsql;

namespace FloraBot.Api.Modules.Ordering;

public sealed record PreorderRetrievalItem(Guid RequestId, Guid OrderId, string OrderCode, string ProductName,
    string KioskName, string SlotCode, string CustomerName, string State, Guid? TaskId,
    Guid? AssigneeId, string? AssigneeName, DateTimeOffset CreatedAt);
public sealed record AssignPreorderRetrievalInput(Guid Id, Guid AssigneeId, string Instructions);

public static class PreorderRetrievals
{
    public static void MapPreorderRetrievals(this WebApplication app)
    {
        app.MapGet("/api/sellers/{sellerId:guid}/preorder-retrievals", ListAsync)
            .RequireAuthorization("Seller", "SameSeller").WithTags("Ordering")
            .WithSummary("Các đơn đặt trước quá hạn cần shop thu hồi hoa")
            .Produces<List<PreorderRetrievalItem>>();
        app.MapPost("/api/sellers/{sellerId:guid}/preorder-retrievals/{requestId:guid}/assignment", AssignAsync)
            .RequireAuthorization("Seller", "SameSeller").WithTags("Ordering")
            .WithSummary("Giao việc thu hồi hoa preorder quá hạn cho nhân viên shop")
            .Produces<StaffTaskResult>();
    }

    private static async Task<IResult> ListAsync(Guid sellerId, HttpContext http, NpgsqlDataSource data, CancellationToken ct)
    {
        if (!SameSeller(http, sellerId)) return Results.Forbid();
        await using var cmd = data.CreateCommand("""
            SELECT r.request_id,r.order_id,o.order_code,p.name,k.name,s.slot_code,u.full_name,r.state,r.task_id,
                   t.assignee_id,staff.full_name,r.created_at
            FROM ordering.preorder_retrievals r
            JOIN ordering.web_requests w ON w.id=r.request_id AND w.seller_id=r.seller_id
            JOIN ordering.orders o ON o.id=r.order_id
            JOIN catalog.flower_products p ON p.id=w.product_id
            JOIN kiosk_ops.kiosks k ON k.id=r.kiosk_id
            JOIN kiosk_ops.slots s ON s.id=r.slot_id
            JOIN identity.users u ON u.id=w.customer_id
            LEFT JOIN kiosk_ops.staff_tasks t ON t.id=r.task_id
            LEFT JOIN identity.users staff ON staff.id=t.assignee_id
            WHERE r.seller_id=@seller AND r.state IN ('PENDING_ASSIGNMENT','ASSIGNED')
            ORDER BY r.created_at DESC,r.request_id
            """);
        cmd.Parameters.AddWithValue("seller", sellerId);
        var rows = new List<PreorderRetrievalItem>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            rows.Add(new(reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2), reader.GetString(3),
                reader.GetString(4), reader.GetString(5), reader.GetString(6), reader.GetString(7),
                reader.IsDBNull(8) ? null : reader.GetGuid(8), reader.IsDBNull(9) ? null : reader.GetGuid(9),
                reader.IsDBNull(10) ? null : reader.GetString(10), reader.GetFieldValue<DateTimeOffset>(11)));
        return Results.Ok(rows);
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

    private static bool SameSeller(HttpContext http, Guid sellerId) =>
        Guid.TryParse(http.User.FindFirstValue("seller_id"), out var claim) && claim == sellerId;
}
