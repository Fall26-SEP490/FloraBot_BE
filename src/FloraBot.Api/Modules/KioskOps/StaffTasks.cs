using System.Security.Claims;
using FloraBot.Api.Data;
using FloraBot.Api.Infrastructure;
using FloraBot.Api.Modules.Identity;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using NpgsqlTypes;

namespace FloraBot.Api.Modules.KioskOps;

public sealed record AssignStaffTask(Guid Id, Guid AssigneeId, string Kind, Guid KioskId, Guid? SellerId, Guid? IncidentId, string Instructions);
public sealed record CreateSellerDeliveryTask(Guid AssigneeId, Guid KioskId, string Instructions);
public sealed record TransitionStaffTask(int Version, string Status, string? Report = null);
public sealed record ReassignStaffTask(int Version, Guid AssigneeId, string Reason);
public sealed record EditStaffTaskInstructions(int Version, string Instructions);
public sealed record StaffTaskResult(Guid Id, int? Version = null);
public sealed record StaffDeliveryScope(Guid SellerId, string ShopName, Guid KioskId, string KioskName, string Address);
public sealed record StaffTaskRow(Guid Id, string Kind, string Status, int Version, Guid AssigneeId, string AssigneeName,
    Guid KioskId, string KioskName, string Address, Guid? SellerId, string? ShopName, Guid? IncidentId,
    string Instructions, string? Report, DateTime CreatedAt, DateTime UpdatedAt,
    string? WorkType = null, Guid? ComplaintId = null);
public sealed record StaffTaskPage(List<StaffTaskRow> Items, int Page, bool HasMore);

public static class StaffTasks
{
    public static void MapStaffTasks(this WebApplication app)
    {
        // Delivery scopes
        app.MapGet("/api/admin/staff-delivery-scopes", async (int? page, int? pageSize, NpgsqlDataSource data, HttpContext http, CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            var paging = PageRequest.Create(page, pageSize);
            var sellers = await StaffIdentityRead.ActiveSellers(data, ct);
            await using var command = data.CreateCommand("""
                SELECT slot.current_seller_id,k.id,k.name,k.address
                FROM kiosk_ops.slots slot
                JOIN kiosk_ops.kiosks k ON k.id=slot.kiosk_id
                WHERE slot.current_seller_id=ANY(@sellers) AND k.status<>'DISABLED' AND slot.status NOT IN ('FREE','PENDING_RELEASE')
                GROUP BY slot.current_seller_id,k.id,k.name,k.address
                ORDER BY k.name,slot.current_seller_id,k.id
                LIMIT @limit OFFSET @offset
                """);
            command.Parameters.AddWithValue("sellers", sellers.Keys.ToArray());
            command.Parameters.AddWithValue("limit", paging.PageSize + 1);
            command.Parameters.AddWithValue("offset", paging.Offset);
            await using var reader = await command.ExecuteReaderAsync(ct);
            var rows = new List<StaffDeliveryScope>();
            while (await reader.ReadAsync(ct)) rows.Add(new(reader.GetGuid(0), sellers[reader.GetGuid(0)], reader.GetGuid(1), reader.GetString(2), reader.GetString(3)));
            return Results.Ok(paging.CreateResponse(rows));
        }).RequireAuthorization("Admin").Produces<PagedListResponse<StaffDeliveryScope>>();

        app.MapGet("/api/sellers/{sellerId:guid}/staff-delivery-scopes", async (Guid sellerId, int? page, int? pageSize, NpgsqlDataSource data, HttpContext http, CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            var paging = PageRequest.Create(page, pageSize);
            var sellers = await StaffIdentityRead.ActiveSellers(data, ct);
            if (!sellers.TryGetValue(sellerId, out var shopName))
                return Results.Ok(new PagedListResponse<StaffDeliveryScope>([], paging.Page, paging.PageSize, false));
            await using var command = data.CreateCommand("""
                SELECT slot.current_seller_id,k.id,k.name,k.address
                FROM kiosk_ops.slots slot
                JOIN kiosk_ops.kiosks k ON k.id=slot.kiosk_id
                WHERE slot.current_seller_id=@seller AND k.status<>'DISABLED' AND slot.status NOT IN ('FREE','PENDING_RELEASE')
                GROUP BY slot.current_seller_id,k.id,k.name,k.address
                ORDER BY k.name,k.id
                LIMIT @limit OFFSET @offset
                """);
            command.Parameters.AddWithValue("seller", sellerId);
            command.Parameters.AddWithValue("limit", paging.PageSize + 1);
            command.Parameters.AddWithValue("offset", paging.Offset);
            await using var reader = await command.ExecuteReaderAsync(ct);
            var rows = new List<StaffDeliveryScope>();
            while (await reader.ReadAsync(ct)) rows.Add(new(reader.GetGuid(0), shopName, reader.GetGuid(1), reader.GetString(2), reader.GetString(3)));
            return Results.Ok(paging.CreateResponse(rows));
        }).RequireAuthorization("Merchant", "SameSeller").Produces<PagedListResponse<StaffDeliveryScope>>();

        // Staff directories
        app.MapGet("/api/admin/staff", async (int? page, int? pageSize, FloraDbContext db, HttpContext http, CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            var paging = PageRequest.Create(page, pageSize);
            return Results.Ok(paging.CreateResponse(await StaffIdentityRead.ActiveStaff(db, paging, ct)));
        }).RequireAuthorization("Admin").Produces<PagedListResponse<StaffDirectoryItem>>();

        app.MapGet("/api/operations/staff", async (int? page, int? pageSize, FloraDbContext db, NpgsqlDataSource data, HttpContext http, CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            var paging = PageRequest.Create(page, pageSize);
            var managerId = Actor(http);
            var allowedKiosks = await StaffTaskAccess.ManagerKiosks(data, managerId, ct);
            if (allowedKiosks.Count == 0)
                return Results.Ok(new PagedListResponse<StaffDirectoryItem>([], paging.Page, paging.PageSize, false));
            return Results.Ok(paging.CreateResponse(await StaffIdentityRead.ActiveTechnicians(db, managerId, paging, ct)));
        }).RequireAuthorization("OperationsManager").Produces<PagedListResponse<StaffDirectoryItem>>();

        app.MapGet("/api/sellers/{sellerId:guid}/staff", async (Guid sellerId, int? page, int? pageSize, FloraDbContext db, HttpContext http, CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            var paging = PageRequest.Create(page, pageSize);
            return Results.Ok(paging.CreateResponse(await StaffIdentityRead.ActiveSellerStaff(db, sellerId, paging, ct)));
        }).RequireAuthorization("Merchant", "SameSeller").Produces<PagedListResponse<StaffDirectoryItem>>();

        // Task listings
        app.MapGet("/api/admin/staff-tasks", (int? page, string? status, NpgsqlDataSource data, HttpContext http, CancellationToken ct) =>
            Read(page, status, "admin", null, data, http, ct)).RequireAuthorization("Admin").Produces<StaffTaskPage>();

        app.MapGet("/api/operations/staff-tasks", (int? page, string? status, NpgsqlDataSource data, HttpContext http, CancellationToken ct) =>
            Read(page, status, "operations", null, data, http, ct)).RequireAuthorization("OperationsManager").Produces<StaffTaskPage>();

        app.MapGet("/api/sellers/{sellerId:guid}/staff-tasks", (Guid sellerId, int? page, string? status, NpgsqlDataSource data, HttpContext http, CancellationToken ct) =>
            Read(page, status, "seller", sellerId, data, http, ct)).RequireAuthorization("Merchant", "SameSeller").Produces<StaffTaskPage>();

        app.MapGet("/api/staff/tasks", (int? page, string? status, NpgsqlDataSource data, HttpContext http, CancellationToken ct) =>
            Read(page, status, "staff", null, data, http, ct)).RequireAuthorization("Staff").Produces<StaffTaskPage>();

        // Task assignments
        app.MapPost("/api/admin/staff-tasks", (AssignStaffTask input, NpgsqlDataSource data, HttpContext http, CancellationToken ct) =>
            Assign(input, null, null, data, http, ct)).RequireAuthorization("Admin").Produces<StaffTaskResult>();

        app.MapPost("/api/operations/staff-tasks", (AssignStaffTask input, NpgsqlDataSource data, HttpContext http, CancellationToken ct) =>
            Assign(input, "INCIDENT", null, data, http, ct)).RequireAuthorization("OperationsManager").Produces<StaffTaskResult>();

        app.MapPost("/api/me/staff-tasks", async (CreateSellerDeliveryTask input, [FromHeader(Name = "Idempotency-Key")] Guid? idempotencyKey, NpgsqlDataSource data, HttpContext http, CancellationToken ct) =>
        {
            if (!Guid.TryParse(http.User.FindFirstValue("seller_id"), out var sellerId)) return Results.Forbid();
            if (idempotencyKey == Guid.Empty) return Results.BadRequest();
            var task = new AssignStaffTask(idempotencyKey ?? Guid.CreateVersion7(), input.AssigneeId, "DELIVERY", input.KioskId, sellerId, null, input.Instructions);
            return await Assign(task, "DELIVERY", sellerId, data, http, ct);
        }).RequireAuthorization("Seller").Produces<StaffTaskResult>();

        // Transitions
        app.MapPost("/api/staff/tasks/{taskId:guid}/transition", Transition).RequireAuthorization("Staff").Produces<StaffTaskResult>();
        app.MapPost("/api/admin/staff-tasks/{taskId:guid}/transition", Transition).RequireAuthorization("Admin").Produces<StaffTaskResult>();
        app.MapPost("/api/operations/staff-tasks/{taskId:guid}/transition", Transition).RequireAuthorization("OperationsManager").Produces<StaffTaskResult>();
        app.MapPost("/api/sellers/{sellerId:guid}/staff-tasks/{taskId:guid}/transition", Transition).RequireAuthorization("Merchant", "SameSeller").Produces<StaffTaskResult>();

        // Reassignments
        app.MapPost("/api/admin/staff-tasks/{taskId:guid}/reassign", (Guid taskId, ReassignStaffTask input, NpgsqlDataSource data, HttpContext http, CancellationToken ct) =>
            Reassign(taskId, input, data, http, ct)).RequireAuthorization("Admin").Produces<StaffTaskResult>();

        app.MapPost("/api/operations/staff-tasks/{taskId:guid}/reassign", (Guid taskId, ReassignStaffTask input, NpgsqlDataSource data, HttpContext http, CancellationToken ct) =>
            Reassign(taskId, input, data, http, ct)).RequireAuthorization("OperationsManager").Produces<StaffTaskResult>();

        app.MapPost("/api/sellers/{sellerId:guid}/staff-tasks/{taskId:guid}/reassign", (Guid taskId, ReassignStaffTask input, NpgsqlDataSource data, HttpContext http, CancellationToken ct) =>
            Reassign(taskId, input, data, http, ct)).RequireAuthorization("Merchant", "SameSeller").Produces<StaffTaskResult>();

        app.MapPatch("/api/me/staff-tasks/{taskId:guid}", EditInstructions)
            .RequireAuthorization("Seller").WithTags("KioskOps").Produces<StaffTaskResult>();
        app.MapPatch("/api/operations/staff-tasks/{taskId:guid}", EditInstructions)
            .RequireAuthorization("OperationsManager").WithTags("KioskOps").Produces<StaffTaskResult>();
        app.MapPatch("/api/admin/staff-tasks/{taskId:guid}", EditInstructions)
            .RequireAuthorization("Admin").WithTags("KioskOps").Produces<StaffTaskResult>();
    }

    private static Guid Actor(HttpContext http) => Guid.Parse(http.User.FindFirstValue("sub")!);
    private static bool ValidReport(string? text) => text?.Trim() is { Length: >= 10 and <= 2000 } && !text.Any(c => char.IsControl(c) && c is not ('\n' or '\r' or '\t'));
    private static bool Handled(PostgresException ex) => ex.SqlState is "42501" or "P0002" or "40001" or "22023" or "23505" or "23514" or "23503" or "P4090";
    private static IResult Problem(PostgresException ex) => ex.SqlState switch
    {
        "P4090" => TechnicalRepairReadiness.Problem(ex.MessageText),
        "42501" => Results.Forbid(),
        "P0002" => Results.NotFound(),
        "40001" or "23505" => Results.Problem(statusCode: 409, detail: "Công việc đã thay đổi hoặc đã được phân công. Tải lại danh sách trước khi tiếp tục."),
        _ => Results.Problem(statusCode: 400, detail: "Kiểm tra nhân viên, tủ, shop/sự cố và nội dung công việc. Trạng thái hiện tại có thể chưa cho phép thao tác này.")
    };

    private static async Task<IResult> Assign(AssignStaffTask input, string? expectedKind, Guid? expectedSeller, NpgsqlDataSource data, HttpContext http, CancellationToken ct)
    {
        if (input.Id == Guid.Empty || input.AssigneeId == Guid.Empty || input.KioskId == Guid.Empty ||
            input.Kind is not ("INCIDENT" or "DELIVERY") || !ValidReport(input.Instructions)) return Results.BadRequest();
        if (expectedKind is not null && input.Kind != expectedKind) return Results.BadRequest();
        if (expectedKind == "INCIDENT" && (input.SellerId is not null || input.IncidentId is null)) return Results.BadRequest();
        if (expectedKind == "DELIVERY" && (input.IncidentId is not null || input.SellerId is null || (expectedSeller.HasValue && input.SellerId != expectedSeller.Value))) return Results.BadRequest();

        if (http.User.IsInRole("OPERATIONS_MANAGER") &&
            !await AreaAccess.CanAssignAsync(data, Actor(http), input.AssigneeId, ct, kiosk: input.KioskId))
            return Results.Forbid();
        await using var command = data.CreateCommand("SELECT flow.assign_staff_task(@id,@actor,@staff,@kind,@kiosk,@seller,@incident,@instructions)");
        command.Parameters.AddWithValue("id", input.Id);
        command.Parameters.AddWithValue("actor", Actor(http));
        command.Parameters.AddWithValue("staff", input.AssigneeId);
        command.Parameters.AddWithValue("kind", input.Kind);
        command.Parameters.AddWithValue("kiosk", input.KioskId);
        command.Parameters.AddWithValue("seller", NpgsqlDbType.Uuid, (object?)input.SellerId ?? DBNull.Value);
        command.Parameters.AddWithValue("incident", NpgsqlDbType.Uuid, (object?)input.IncidentId ?? DBNull.Value);
        command.Parameters.AddWithValue("instructions", input.Instructions.Trim());
        try { await command.ExecuteScalarAsync(ct); return Results.Ok(new StaffTaskResult(input.Id)); }
        catch (PostgresException ex) when (Handled(ex)) { return Problem(ex); }
    }

    private static async Task<IResult> Reassign(Guid taskId, ReassignStaffTask input, NpgsqlDataSource data, HttpContext http, CancellationToken ct)
    {
        if (input.Version < 1 || input.AssigneeId == Guid.Empty || !ValidReport(input.Reason)) return Results.BadRequest();
        if (http.User.IsInRole("OPERATIONS_MANAGER") &&
            !await AreaAccess.CanAssignAsync(data, Actor(http), input.AssigneeId, ct, task: taskId))
            return Results.Forbid();
        await using var command = data.CreateCommand("SELECT flow.reassign_staff_task(@id,@actor,@staff,@version,@reason)");
        command.Parameters.AddWithValue("id", taskId); command.Parameters.AddWithValue("actor", Actor(http));
        command.Parameters.AddWithValue("staff", input.AssigneeId); command.Parameters.AddWithValue("version", input.Version);
        command.Parameters.AddWithValue("reason", input.Reason.Trim());
        try { var version = (int)(await command.ExecuteScalarAsync(ct))!; return Results.Ok(new StaffTaskResult(taskId, version)); }
        catch (PostgresException ex) when (Handled(ex)) { return Problem(ex); }
    }

    private static async Task<IResult> EditInstructions(Guid taskId, EditStaffTaskInstructions input, NpgsqlDataSource data, HttpContext http, CancellationToken ct)
    {
        if (input.Version < 1 || !ValidReport(input.Instructions)) return Results.BadRequest();
        await using var command = data.CreateCommand("SELECT flow.edit_staff_task_instructions(@id,@actor,@version,@instructions)");
        command.Parameters.AddWithValue("id", taskId);
        command.Parameters.AddWithValue("actor", Actor(http));
        command.Parameters.AddWithValue("version", input.Version);
        command.Parameters.AddWithValue("instructions", input.Instructions.Trim());
        try { var version = (int)(await command.ExecuteScalarAsync(ct))!; return Results.Ok(new StaffTaskResult(taskId, version)); }
        catch (PostgresException ex) when (Handled(ex)) { return Problem(ex); }
    }

    private static async Task<IResult> Transition(Guid taskId, TransitionStaffTask input, NpgsqlDataSource data, HttpContext http, CancellationToken ct)
    {
        if (input.Version < 1 ||
            (!string.IsNullOrWhiteSpace(input.Report) && !ValidReport(input.Report)) ||
            input.Status is not ("IN_PROGRESS" or "SUBMITTED" or "COMPLETED" or "CANCELLED")) return Results.BadRequest();
        await using var connection = await data.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        var actor = Actor(http);
        if (input.Status == "CANCELLED")
        {
            // Starting a staff session shares the task row through commit.
            await using var guard = new NpgsqlCommand("""
                SELECT t.id
                FROM kiosk_ops.staff_tasks t
                JOIN kiosk_ops.staff_inventory_tasks i ON i.task_id=t.id
                JOIN kiosk_ops.slots s ON s.id=i.slot_id
                JOIN identity.users u ON u.id=@actor AND u.status='ACTIVE'
                WHERE t.id=@id AND s.zone='WALK_IN' AND t.status IN ('ASSIGNED','IN_PROGRESS','SUBMITTED')
                  AND (u.role='ADMIN' OR (u.role='SELLER' AND u.seller_id=t.seller_id))
                  AND NOT EXISTS (SELECT 1 FROM kiosk_ops.staff_quality_tasks q WHERE q.task_id=t.id)
                FOR UPDATE OF t
                """, connection, transaction);
            guard.Parameters.AddWithValue("actor", actor);
            guard.Parameters.AddWithValue("id", taskId);
            if (await guard.ExecuteScalarAsync(ct) is not null)
            {
                guard.CommandText = """
                    SELECT 1 FROM kiosk_ops.slot_maintenance_sessions
                    WHERE id=@id AND stage NOT IN ('Completed','Recovered')
                    """;
                if (await guard.ExecuteScalarAsync(ct) is not null)
                    return Results.Problem(statusCode: 409, detail: "Chờ phiên thao tác tại ô kết thúc trước khi hủy công việc.");
            }
        }
        await using var command = new NpgsqlCommand("""
            SELECT CASE WHEN @status='COMPLETED' AND EXISTS (
                SELECT 1 FROM kiosk_ops.staff_tasks t JOIN ordering.disputes d ON d.id=t.incident_id
                WHERE t.id=@id AND t.kind='INCIDENT' AND d.slot_id IS NOT NULL)
                THEN flow.accept_technical_repair(@id,@actor,@version,@report)
                WHEN @status='COMPLETED' AND EXISTS (
                    SELECT 1 FROM kiosk_ops.staff_tasks WHERE id=@id AND kind='INCIDENT')
                THEN flow.accept_kiosk_incident(@id,@actor,@version,@report)
                ELSE flow.transition_staff_task(@id,@actor,@version,@status,@report)
            END
            WHERE (@status NOT IN ('SUBMITTED', 'COMPLETED') OR NOT EXISTS (
                SELECT 1 FROM kiosk_ops.staff_inventory_tasks inventory
                LEFT JOIN kiosk_ops.slot_maintenance_sessions session ON session.id=inventory.task_id
                WHERE inventory.task_id=@id AND session.stage IS DISTINCT FROM 'Completed'
                  AND NOT EXISTS(SELECT 1 FROM kiosk_ops.quality_replacements qr WHERE qr.task_id=@id
                    AND qr.state IN ('CANCELLED','EXPIRED') AND (session.id IS NULL OR session.stage='Recovered'))
            )) AND (@status<>'SUBMITTED' OR NOT EXISTS (
                SELECT 1 FROM kiosk_ops.staff_tasks task
                WHERE task.id=@id AND task.kind='INCIDENT'))
            """, connection, transaction);
        command.Parameters.AddWithValue("id", taskId); command.Parameters.AddWithValue("actor", actor);
        command.Parameters.AddWithValue("version", input.Version); command.Parameters.AddWithValue("status", input.Status);
        command.Parameters.AddWithValue("report", NpgsqlDbType.Text, (object?)input.Report?.Trim() ?? DBNull.Value);
        try
        {
            if (await command.ExecuteScalarAsync(ct) is not int version) return Results.Conflict();
            await transaction.CommitAsync(ct);
            return Results.Ok(new StaffTaskResult(taskId, version));
        }
        catch (PostgresException ex) when (Handled(ex)) { return Problem(ex); }
    }

    private static async Task<IResult> Read(int? page, string? status, string mode, Guid? targetSeller, NpgsqlDataSource data, HttpContext http, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        var number = page ?? 1;
        if (number is < 1 or > 100000 || status is not (null or "ASSIGNED" or "IN_PROGRESS" or "SUBMITTED" or "COMPLETED" or "CANCELLED")) return Results.BadRequest();
        var actor = Actor(http);
        var role = http.User.FindFirstValue("role");
        Guid? sellerClaim = Guid.TryParse(http.User.FindFirstValue("seller_id"), out var sid) ? sid : null;

        var sql = """
            SELECT t.id,t.kind,t.status,t.version,t.assignee_id,''::text,t.kiosk_id,k.name,k.address,
              t.seller_id,NULL::text,t.incident_id,t.instructions,t.report,t.created_at,t.updated_at,
              CASE WHEN q.task_id IS NOT NULL THEN 'FLOWER_QUALITY' ELSE t.kind END,q.complaint_id
            FROM kiosk_ops.staff_tasks t
            JOIN kiosk_ops.kiosks k ON k.id=t.kiosk_id
            LEFT JOIN kiosk_ops.staff_quality_tasks q ON q.task_id=t.id
            WHERE (@status IS NULL OR t.status=@status)
            """;

        if (mode == "admin")
        {
            // unscoped
        }
        else if (mode == "operations")
        {
            sql += " AND t.kind IN ('INCIDENT','KIOSK_REMOVAL') AND t.kiosk_id IN (SELECT kiosk_id FROM kiosk_ops.manager_kiosks WHERE manager_id=@actor)";
        }
        else if (mode == "seller")
        {
            sql += " AND t.kind='DELIVERY' AND t.seller_id=@sellerId";
        }
        else if (mode == "staff")
        {
            if (role == "TECHNICIAN")
            {
                sql += " AND t.kind IN ('INCIDENT','KIOSK_REMOVAL') AND t.assignee_id=@actor";
            }
            else if (role == "SELLER_STAFF")
            {
                if (sellerClaim is null) return Results.Ok(new StaffTaskPage([], number, false));
                sql += " AND t.kind='DELIVERY' AND t.assignee_id=@actor AND t.seller_id=@sellerId";
            }
            else
            {
                return Results.Ok(new StaffTaskPage([], number, false));
            }
        }

        sql += " ORDER BY t.created_at DESC,t.id DESC LIMIT 26 OFFSET @offset";

        await using var command = data.CreateCommand(sql);
        command.Parameters.AddWithValue("actor", actor);
        command.Parameters.AddWithValue("status", NpgsqlDbType.Text, (object?)status ?? DBNull.Value);
        command.Parameters.AddWithValue("offset", (number - 1) * 25);
        if (targetSeller.HasValue) command.Parameters.AddWithValue("sellerId", targetSeller.Value);
        else if (mode == "staff" && sellerClaim.HasValue) command.Parameters.AddWithValue("sellerId", sellerClaim.Value);

        await using var reader = await command.ExecuteReaderAsync(ct);
        var items = new List<StaffTaskRow>();
        while (await reader.ReadAsync(ct)) items.Add(new(reader.GetGuid(0), reader.GetString(1), reader.GetString(2), reader.GetInt32(3), reader.GetGuid(4), reader.GetString(5), reader.GetGuid(6), reader.GetString(7), reader.GetString(8),
            reader.IsDBNull(9) ? null : reader.GetGuid(9), reader.IsDBNull(10) ? null : reader.GetString(10), reader.IsDBNull(11) ? null : reader.GetGuid(11), reader.GetString(12), reader.IsDBNull(13) ? null : reader.GetString(13), reader.GetDateTime(14), reader.GetDateTime(15),
            reader.GetString(16), reader.IsDBNull(17) ? null : reader.GetGuid(17)));
        await reader.DisposeAsync();
        var users = await StaffIdentityRead.Users(data, items.Select(x => x.AssigneeId).Distinct().ToArray(), ct);
        var shops = await StaffIdentityRead.Sellers(data, items.Where(x => x.SellerId.HasValue).Select(x => x.SellerId!.Value).Distinct().ToArray(), ct);
        var visible = items.Take(25).Select(x => x with { AssigneeName = users.GetValueOrDefault(x.AssigneeId, "Nhan vien"), ShopName = x.SellerId is Guid id ? shops.GetValueOrDefault(id) : null }).ToList();
        return Results.Ok(new StaffTaskPage(visible, number, items.Count > 25));
    }
}
