using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using FloraBot.Api.Infrastructure;
using FloraBot.Api.Data;
using FloraBot.Api.Data.Entities;
using FloraBot.Api.Modules.Identity;
using FloraBot.Api.Modules.Notify;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;

namespace FloraBot.Api.Modules.KioskOps;

public sealed record CollectionInput(string Reason, bool Extend);

public sealed record RentalActionResponse(Guid Id)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid[]? Ids { get; init; }
}

public static partial class KioskApplications
{
    private sealed record RentalQueueRow(Guid Id, string Status, DateTime CreatedAt,
        bool IsRequest, string? ShopName, string? Phone, string? TypeName, string? Address, string? Reason);

    private static async Task<(List<KioskApplication>, List<RentalRequestListItem>, bool)> ReadCombinedRentalQueue(
        FloraDbContext db, Guid manager, string? status, int page, int limit, CancellationToken ct)
    {
        var filter = string.IsNullOrWhiteSpace(status) ? "" : status;
        await using var transaction = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, ct);
        var rows = await db.Database.SqlQuery<RentalQueueRow>($"""
            SELECT q.id AS "Id", q.status AS "Status", q.created_at AS "CreatedAt",
                   q.is_request AS "IsRequest", q.shop AS "ShopName", q.phone AS "Phone",
                   q.type_name AS "TypeName", q.address AS "Address", q.reason AS "Reason"
            FROM (
                SELECT a.id, a.status, a.created_at, false AS is_request,
                       NULL::text AS shop, NULL::text AS phone, NULL::text AS type_name,
                       NULL::text AS address, NULL::text AS reason
                FROM kiosk_ops.kiosk_applications a
                WHERE ({filter} = '' OR a.status = {filter})
                  AND a.id IN (SELECT * FROM flow.area_applications({manager}))
                UNION ALL
                SELECT r.id, r.state, r.submitted, true, r.shop, r.phone,
                       COALESCE(r.contract_acceptance->>'typeName', t.name), r.address, r.reason
                FROM kiosk_ops.rental_requests r
                JOIN kiosk_ops.rental_types t ON t.id = r.type_id
                WHERE (EXISTS (SELECT FROM kiosk_ops.management_areas area WHERE area.id=r.area_id AND area.manager_id={manager})
                       OR NOT EXISTS(SELECT FROM kiosk_ops.management_areas))
                  AND r.application_id IS NULL AND r.state IN ('WAITING', 'CANCELLED', 'REJECTED')
                  AND ({filter} = '' OR r.state = {filter})
            ) q
            ORDER BY (q.status = 'WAITING') DESC, q.created_at DESC, q.id DESC
            LIMIT {limit + 1} OFFSET {(page - 1L) * limit}
            """).ToListAsync(ct);

        var pageRows = rows.Take(limit).ToList();
        var applicationIds = pageRows.Where(row => !row.IsRequest).Select(row => row.Id).ToArray();
        var applications = await db.KioskApplications.AsNoTracking()
            .Where(app => applicationIds.Contains(app.Id))
            .ToDictionaryAsync(app => app.Id, ct);
        var requests = pageRows.Where(row => row.IsRequest).Select(row => new RentalRequestListItem(
            row.Id, row.Status, row.CreatedAt, row.ShopName, row.Phone!, row.TypeName!, row.Address!, row.Reason)).ToList();
        await transaction.CommitAsync(ct);
        return (pageRows.Where(row => !row.IsRequest).Select(row => applications[row.Id]).ToList(),
            requests, rows.Count > limit);
    }

    internal static void SetInitialRentalLayout(JsonObject request, int slots)
    {
        // The remaining slots are preorders, including any odd slot.
        request["walk"] = slots / 2;
    }

    internal static JsonObject ApprovalFromRequest(JsonObject input, Guid requestId, string address,
        double latitude, double longitude, string? region)
    {
        if (string.IsNullOrWhiteSpace(region))
        {
            var city = address.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .LastOrDefault(part => !part.Equals("Việt Nam", StringComparison.OrdinalIgnoreCase)
                    && !part.Equals("Vietnam", StringComparison.OrdinalIgnoreCase)) ?? "VN";
            region = city.ToLowerInvariant() switch
            {
                var value when value.Contains("hồ chí minh") || value.Contains("ho chi minh") => "HCM",
                var value when value.Contains("hà nội") || value.Contains("ha noi") => "HN",
                var value when value.Contains("đà nẵng") || value.Contains("da nang") => "DN",
                _ => city.Length <= 50 ? city : "VN"
            };
        }
        // Only the inventory selection and fee check come from the reviewer.
        return new JsonObject
        {
            ["action"] = "approve", ["id"] = requestId.ToString(),
            ["unit"] = input["unit"]?.DeepClone(), ["fee"] = input["fee"]?.DeepClone(),
            ["address"] = address, ["lat"] = latitude, ["lng"] = longitude, ["region"] = region
        };
    }

    private static void RentalBoard(WebApplication app)
    {
        app.MapGet("/api/kiosk-leases", async (int? page, int? pageSize, HttpContext http, NpgsqlDataSource data, CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            var paging = PageRequest.Create(page, pageSize);
            await using var cmd = data.CreateCommand("SELECT flow.lease_board(@actor)::text");
            cmd.Parameters.AddWithValue("actor", Actor(http));
            using var document = JsonDocument.Parse((string)(await cmd.ExecuteScalarAsync(ct))!);
            var rows = document.RootElement.EnumerateArray().Select(x => x.Clone()).Skip(paging.Offset).Take(paging.PageSize + 1).ToArray();
            return Results.Ok(paging.CreateResponse(rows));
        }).RequireAuthorization(p => p.RequireRole("SELLER", "OPERATIONS_MANAGER", "SELLER_STAFF")
            .RequireAssertion(c => !c.User.HasClaim(x => x.Type == "kiosk_id"))).Produces<PagedListResponse<JsonElement>>();

        app.MapPost("/api/operations/kiosks/{id:guid}/collection", async (Guid id, CollectionInput input, HttpContext http,
            NpgsqlDataSource data, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(input.Reason) || input.Reason.Trim().Length is < 10 or > 500)
                return Results.BadRequest();
            await using var cmd = data.CreateCommand("SELECT flow.manage_collection(@actor,@id,@reason,@extend)");
            cmd.Parameters.AddWithValue("actor", Actor(http));
            cmd.Parameters.AddWithValue("id", id);
            cmd.Parameters.AddWithValue("reason", input.Reason.Trim());
            cmd.Parameters.AddWithValue("extend", input.Extend);
            try { return Results.Ok(new { id = await cmd.ExecuteScalarAsync(ct) }); }
            catch (PostgresException ex) when (ex.SqlState == "42501") { return Results.Forbid(); }
            catch (PostgresException ex) when (ex.SqlState is "P0002" or "23505")
            { return Results.Problem(statusCode: 409, detail: "Kiểm tra thời hạn và lịch sử gia hạn thu hồi."); }
            catch (PostgresException ex) when (ex.SqlState == "P0001")
            { return Results.Problem(statusCode: 409, detail: ex.MessageText); }
        }).RequireAuthorization("OperationsManager");

        var group = app.MapGroup("/api/kiosk-rentals").WithTags("KioskOnboarding")
            .RequireAuthorization(policy => policy.RequireRole("SELLER", "CUSTOMER", "ADMIN", "OPERATIONS_MANAGER")
                .RequireAssertion(c => !c.User.HasClaim(x => x.Type == "kiosk_id")));

        group.MapGet("", async (int? page, int? pageSize, HttpContext http, NpgsqlDataSource data, CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            var paging = PageRequest.Create(page, pageSize);
            await using var cmd = data.CreateCommand("""
                SELECT (flow.area_board(@actor) || jsonb_build_object('acceptances', COALESCE((
                    SELECT jsonb_agg((r.contract_acceptance - 'acceptedBy') ||
                        jsonb_build_object('requestId',r.id) ORDER BY r.submitted DESC)
                    FROM kiosk_ops.rental_requests r
                    WHERE r.owner_id=@actor AND r.contract_acceptance IS NOT NULL
                ), '[]'::jsonb)))::text
                """);
            cmd.Parameters.AddWithValue("actor", Actor(http));
            try
            {
                var board = JsonNode.Parse((string)(await cmd.ExecuteScalarAsync(ct))!)?.AsObject() ?? new JsonObject();
                foreach (var key in new[] { "types", "units", "requests", "acceptances" })
                {
                    var values = board[key] as JsonArray ?? [];
                    var rows = values.Skip(paging.Offset).Take(paging.PageSize + 1)
                        .Select(value => value?.DeepClone()).ToArray();
                    board[key] = new JsonArray(rows.Take(paging.PageSize).ToArray());
                    board[$"{key}Page"] = paging.Page;
                    board[$"{key}PageSize"] = paging.PageSize;
                    board[$"{key}HasMore"] = rows.Length > paging.PageSize;
                }
                return Results.Json(board);
            }
            catch (PostgresException ex) when (ex.SqlState is "42501" or "P0002") { return Results.Forbid(); }
        }).Produces<JsonObject>()
          .WithDescription("acceptances contains only records owned by the current applicant, with version and original rental details. Each unit includes managedByMe, true only when the current Operations Manager is assigned to that kiosk. Inventory is scoped by area; use managedByMe to show ESP32 configuration actions.");

        group.MapPost("", async (JsonObject input, HttpContext http, NpgsqlDataSource data,
            Esp32ProvisioningStore provisioning, IDataProtectionProvider protection, CancellationToken ct) =>
        {
            string Field(string key) => input[key]?.ToString().Trim() ?? "";
            if (input.ToJsonString().Length > 6000) return Results.BadRequest();
            input.Remove("encrypted");
            if (Field("action") == "request" && (Field("lat").Length == 0 || Field("lng").Length == 0))
                return Results.Problem(statusCode: 400, detail: "Chọn địa chỉ từ gợi ý hoặc ghim vị trí lắp đặt trên bản đồ.");
            if (Field("action") == "request" && http.User.IsInRole("CUSTOMER"))
            {
                if (Field("shop").Length is < 2 or > 120 || !EmailSettings.IsAddress(Field("email")))
                    return Results.Problem(statusCode: 400, detail: "Kiểm tra tên shop và email liên hệ.");
            }
            input.Remove("bank");
            input.Remove("holder");
            input.Remove("account");
            try
            {
                if (Field("action") == "request")
                {
                    if (!Guid.TryParse(Field("id"), out var rentalTypeId)) return Results.BadRequest();
                    return await RentalContract.SubmitAsync(input, Actor(http), rentalTypeId, data, ct);
                }
                if (Field("action") == "add")
                {
                    if (!Guid.TryParse(Field("id"), out var typeId) || !int.TryParse(Field("count"), out var count))
                        return Results.BadRequest();
                    await using var connection = await data.OpenConnectionAsync(ct);
                    await using var transaction = await connection.BeginTransactionAsync(ct);
                    await using var add = new NpgsqlCommand("SELECT flow.area_stock(@actor,@type,@count,@area)", connection, transaction);
                    add.Parameters.AddWithValue("actor", Actor(http));
                    add.Parameters.AddWithValue("type", typeId);
                    add.Parameters.AddWithValue("count", count);
                    if (!Guid.TryParse(Field("areaId"), out var area)) return Results.BadRequest();
                    add.Parameters.AddWithValue("area", area);
                    var kiosks = (Guid[]?)await add.ExecuteScalarAsync(ct);
                    if (kiosks is not { Length: > 0 }) throw new InvalidOperationException("Warehouse creation returned no kiosks.");
                    foreach (var kioskId in kiosks)
                    {
                        await KioskConnectionKeys.StoreAsync(connection, transaction, protection, kioskId, KioskConnectionKeys.Generate(), ct);
                        if (provisioning.Enabled)
                            await provisioning.EnqueueAsync(connection, transaction, kioskId, Actor(http), ct);
                    }
                    await transaction.CommitAsync(ct);
                    return Results.Ok(new RentalActionResponse(kiosks[^1]) { Ids = kiosks });
                }
                if (Field("action") == "approve")
                {
                    if (!http.User.IsInRole("OPERATIONS_MANAGER")) return Results.Forbid();
                    if (!Guid.TryParse(Field("id"), out var requestId)) return Results.BadRequest();
                    var actor = Actor(http);
                    await using var connection = await data.OpenConnectionAsync(ct);
                    await using var transaction = await connection.BeginTransactionAsync(ct);
                    await using var read = new NpgsqlCommand("""
                        SELECT r.address, r.proposed_lat, r.proposed_lng, r.proposed_region,
                               r.contract_acceptance IS NULL OR (
                                 (r.contract_acceptance->>'fee')::bigint = t.fee AND
                                 (r.contract_acceptance->>'slots')::int = t.slots AND
                                 r.contract_acceptance->>'typeName' = t.name)
                        FROM kiosk_ops.rental_requests r JOIN kiosk_ops.rental_types t ON t.id=r.type_id
                        WHERE r.id=@request AND r.state='WAITING'
                          AND (EXISTS(SELECT FROM kiosk_ops.management_areas a WHERE a.id=r.area_id AND a.manager_id=@manager)
                               OR NOT EXISTS(SELECT FROM kiosk_ops.management_areas))
                        FOR UPDATE OF r FOR SHARE OF t
                        """, connection, transaction);
                    read.Parameters.AddWithValue("request", requestId);
                    read.Parameters.AddWithValue("manager", actor);
                    JsonObject approval;
                    await using (var row = await read.ExecuteReaderAsync(ct))
                    {
                        if (!await row.ReadAsync(ct))
                            return Results.Problem(statusCode: 409, detail: "Hồ sơ không còn chờ duyệt. Vui lòng tải lại.");
                        if (row.IsDBNull(0) || string.IsNullOrWhiteSpace(row.GetString(0)) || row.IsDBNull(1) || row.IsDBNull(2))
                            return Results.Problem(statusCode: 409, detail: "Hồ sơ thiếu vị trí lắp đặt. Hãy yêu cầu người đăng ký gửi lại.");
                        if (row.IsDBNull(4) || !row.GetBoolean(4))
                            return Results.Problem(statusCode: 409, detail: "Loại tủ hoặc phí thuê đã đổi. Shop cần xác nhận lại trong hồ sơ mới.");
                        approval = ApprovalFromRequest(input, requestId, row.GetString(0), row.GetDouble(1),
                            row.GetDouble(2), row.IsDBNull(3) ? null : row.GetString(3));
                    }
                    await using var approve = new NpgsqlCommand("SELECT flow.area_action(@actor,@body)", connection, transaction);
                    approve.Parameters.AddWithValue("actor", actor);
                    approve.Parameters.AddWithValue("body", NpgsqlDbType.Jsonb, approval.ToJsonString());
                    var approved = (Guid)(await approve.ExecuteScalarAsync(ct))!;
                    await transaction.CommitAsync(ct);
                    return Results.Ok(new RentalActionResponse(approved));
                }
                if (Field("action") == "unassignArea")
                {
                    if (!http.User.IsInRole("ADMIN")) return Results.Forbid();
                    return await RemoveAreaAssignmentAsync(data, Actor(http), input, ct);
                }
                if (Field("action") == "area")
                {
                    if (!http.User.IsInRole("ADMIN")) return Results.Forbid();
                    return await SaveAreaAsync(data, Actor(http), input, ct);
                }
                await using var cmd = data.CreateCommand("SELECT flow.area_action(@actor,@body)");
                cmd.Parameters.AddWithValue("actor", Actor(http));
                cmd.Parameters.AddWithValue("body", NpgsqlDbType.Jsonb, input.ToJsonString());
                return Results.Ok(new RentalActionResponse((Guid)(await cmd.ExecuteScalarAsync(ct))!));
            }
            catch (PostgresException ex) when (ex.SqlState == "42501") { return Results.Forbid(); }
            catch (PostgresException ex) when (ex.ConstraintName == "management_area_name")
            { return Results.Problem(statusCode: 409, detail: "Khu vực này đã tồn tại. Hãy sửa phân công hiện có."); }
            catch (PostgresException ex) when (ex.SqlState is "23505" or "P0002" or "40P01" or "40001")
            { return Results.Problem(statusCode: 409, detail: "Thông tin đã thay đổi hoặc bị trùng. Vui lòng tải lại."); }
            catch (PostgresException ex) when (ex.SqlState == "P0001")
            { return Results.Problem(statusCode: 409, detail: ex.MessageText); }
            catch (PostgresException ex) when (ex.SqlState.StartsWith("22") || ex.SqlState.StartsWith("23"))
            { return Results.Problem(statusCode: 400, detail: "Kiểm tra số ô, giá, vị trí và thông tin liên hệ."); }
        }).Produces<RentalActionResponse>(200).ProducesProblem(400).ProducesProblem(409)
          .WithDescription("For action=request send contractAccepted=true, contractVersion=kiosk-lease-v1, and typeName, fee and slots matching the selected type. Missing consent returns 400, stale terms return 409. When action=add, the response contains id (the final kiosk, for compatibility) and ids (every created kiosk). Each is assigned to the creating Operations Manager and queued for MQTT provisioning when enabled, in the same transaction. The assigned Manager can use the existing ESP32 configuration endpoints; downloading still requires reauthentication and completed MQTT provisioning.");
    }
    private static async Task<IResult> RemoveAreaAssignmentAsync(NpgsqlDataSource data, Guid actor,
        JsonObject input, CancellationToken ct)
    {
        if (!Guid.TryParse(input["id"]?.ToString(), out var id) || input["previousName"] is null)
            return Results.BadRequest();
        await using var connection = await data.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        await using var admin = new NpgsqlCommand(
            "SELECT 1 FROM identity.users WHERE id=@actor AND status='ACTIVE' AND role='ADMIN' FOR SHARE", connection, tx);
        admin.Parameters.AddWithValue("actor", actor);
        if (await admin.ExecuteScalarAsync(ct) is null) return Results.Forbid();
        await using var area = new NpgsqlCommand("""
            SELECT coalesce(manager_id::text,'') FROM kiosk_ops.management_areas
            WHERE id=@id AND name=@name FOR UPDATE
            """, connection, tx);
        area.Parameters.AddWithValue("id", id);
        area.Parameters.AddWithValue("name", input["previousName"]!.ToString());
        if (await area.ExecuteScalarAsync(ct) is not string manager ||
            manager != (input["previousManagerId"]?.ToString() ?? ""))
            return Results.Problem(statusCode: 409, detail: "Phân công đã thay đổi. Hãy tải lại.");
        if (manager.Length == 0)
            return Results.Problem(statusCode: 409, detail: "Khu vực chưa có quản lý.");

        await using var check = new NpgsqlCommand("""
            SELECT CASE
              WHEN EXISTS(SELECT FROM kiosk_ops.rental_requests WHERE area_id=@id AND state='WAITING')
                OR EXISTS(SELECT FROM kiosk_ops.kiosk_applications a
                  LEFT JOIN kiosk_ops.rental_requests r ON r.application_id=a.id
                  LEFT JOIN kiosk_ops.kiosks k ON k.id=a.assigned_kiosk_id
                  WHERE (a.legacy_area_id=@id OR r.area_id=@id OR k.area_id=@id)
                  AND a.status IN ('AWAITING_PAYMENT','PAID_REVIEW','CONFIRMED','SCHEDULED','INSTALLING','AWAITING_HANDOVER','ACTIVE','REFUND_PENDING'))
                THEN 'Còn hồ sơ thuê hoặc hoàn phí đang xử lý. Hãy chọn quản lý thay thế.'
              WHEN EXISTS(SELECT FROM kiosk_ops.kiosks WHERE area_id=@id AND
                  (seller_id IS NOT NULL OR requested_application_id IS NOT NULL OR status='MAINTENANCE'
                   OR warehouse_state IN ('RESERVED','INSPECTION','REPAIR')))
                THEN 'Còn tủ đang thuê, giữ chỗ hoặc bảo trì. Hãy chọn quản lý thay thế.'
              WHEN EXISTS(SELECT FROM kiosk_ops.staff_tasks t JOIN kiosk_ops.kiosks k ON k.id=t.kiosk_id
                  WHERE k.area_id=@id AND t.status IN ('ASSIGNED','IN_PROGRESS','SUBMITTED'))
                THEN 'Còn công việc tại tủ. Hãy hoàn tất hoặc chọn quản lý thay thế.'
            END
            """, connection, tx);
        check.Parameters.AddWithValue("id", id);
        if (await check.ExecuteScalarAsync(ct) is string reason)
            return Results.Problem(statusCode: 409, detail: reason);
        await using var change = new NpgsqlCommand("""
            UPDATE kiosk_ops.management_areas SET manager_id=NULL,updated_at=now() WHERE id=@id;
            DELETE FROM kiosk_ops.manager_kiosks m USING kiosk_ops.kiosks k
            WHERE k.id=m.kiosk_id AND k.area_id=@id AND m.manager_id=@manager
            """, connection, tx);
        change.Parameters.AddWithValue("id", id);
        change.Parameters.AddWithValue("manager", Guid.Parse(manager));
        await change.ExecuteNonQueryAsync(ct);
        await using var audit = new NpgsqlCommand("""
            SELECT flow.audit(@actor,@event,'management_areas',@id,jsonb_build_object('name',@name,'previous',@previous))
            """, connection, tx);
        audit.Parameters.AddWithValue("actor", actor);
        audit.Parameters.AddWithValue("event", "AREA_UNASSIGN");
        audit.Parameters.AddWithValue("id", id);
        audit.Parameters.AddWithValue("name", input["previousName"]!.ToString());
        audit.Parameters.AddWithValue("previous", manager);
        await audit.ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);
        return Results.Ok(new RentalActionResponse(id));
    }

    private static async Task<IResult> SaveAreaAsync(NpgsqlDataSource data, Guid actor, JsonObject input, CancellationToken ct)
    {
        var name = input["name"]?.ToString().Trim();
        if (name is not { Length: >= 2 and <= 100 })
            return Results.Problem(statusCode: 400, detail: "Tên khu vực phải có từ 2 đến 100 ký tự.");
        var editing = !string.IsNullOrEmpty(input["id"]?.ToString());
        if (!Guid.TryParse(input["id"]?.ToString(), out var id) && editing) return Results.BadRequest();

        await using var connection = await data.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        if (input["managerId"]?.ToString() is { Length: > 0 } managerText)
        {
            if (!Guid.TryParse(managerText, out var manager)) return Results.BadRequest();
            // Serialize competing assignments before reading the manager's current area.
            await using var owner = new NpgsqlCommand("""
                SELECT id FROM identity.users WHERE id=@manager AND status='ACTIVE'
                AND role='OPERATIONS_MANAGER' FOR UPDATE
                """, connection, tx);
            owner.Parameters.AddWithValue("manager", manager);
            if (await owner.ExecuteScalarAsync(ct) is null) return Results.Forbid();
            await using var taken = new NpgsqlCommand("""
                SELECT 1 FROM kiosk_ops.management_areas WHERE manager_id=@manager
                AND NOT EXISTS (SELECT 1 FROM kiosk_ops.management_areas WHERE id=@id AND manager_id=@manager)
                """, connection, tx);
            taken.Parameters.AddWithValue("manager", manager);
            taken.Parameters.AddWithValue("id", id);
            if (await taken.ExecuteScalarAsync(ct) is not null)
                return Results.Problem(statusCode: 409, detail: "Quản lý đã phụ trách khu vực khác. Hãy chọn người chưa được phân công.");
        }
        if (editing)
        {
            await using var lookup = new NpgsqlCommand("SELECT name FROM kiosk_ops.management_areas WHERE id=@id FOR UPDATE", connection, tx);
            lookup.Parameters.AddWithValue("id", id);
            if (await lookup.ExecuteScalarAsync(ct) is not string currentName) return Results.NotFound();
            if (input["previousName"] is { } previous && previous.ToString() != currentName)
                return Results.Problem(statusCode: 409, detail: "Tên khu vực đã thay đổi. Vui lòng tải lại.");
        }
        await using var assign = new NpgsqlCommand("SELECT flow.area_action(@actor,@body)", connection, tx);
        assign.Parameters.AddWithValue("actor", actor);
        assign.Parameters.AddWithValue("body", NpgsqlDbType.Jsonb, input.ToJsonString());
        var saved = (Guid)(await assign.ExecuteScalarAsync(ct))!;
        if (editing)
        {
            await using var rename = new NpgsqlCommand("UPDATE kiosk_ops.management_areas SET name=@name WHERE id=@id", connection, tx);
            rename.Parameters.AddWithValue("id", id);
            rename.Parameters.AddWithValue("name", name);
            await rename.ExecuteNonQueryAsync(ct);
        }
        await tx.CommitAsync(ct);
        return Results.Ok(new RentalActionResponse(saved));
    }
}

internal sealed class RentalExpiry(NpgsqlDataSource data, IServiceScopeFactory services, ILogger<RentalExpiry> log) : BackgroundService
{
    private async Task NotifyAsync(CancellationToken ct)
    {
        using var scope = services.CreateScope();
        if (scope.ServiceProvider.GetRequiredService<EmailSettings>().Provider == EmailProvider.Disabled) return;
        var delivery = scope.ServiceProvider.GetRequiredService<EmailDelivery>();
        await using var cmd = data.CreateCommand("""
            SELECT a.sid,u.id,u.email,k.code,a.notice FROM flow.lease_alerts a
            JOIN kiosk_ops.kiosks k ON k.id=a.id
            JOIN flow.lease_window w ON w.id=a.id AND w.sid=a.sid
              AND w.ends >= (SELECT (value #>> '{}')::timestamptz FROM kiosk_ops.system_settings WHERE key='lease_workflow_since')
            JOIN identity.users u ON u.status='ACTIVE' AND
              ((u.seller_id=a.seller_id AND u.role='SELLER') OR
               (u.role='OPERATIONS_MANAGER' AND EXISTS(SELECT FROM kiosk_ops.manager_kiosks mk WHERE mk.kiosk_id=a.id AND mk.manager_id=u.id)
                AND (a.notice LIKE 'Quá 24%' OR a.notice LIKE 'Hết thời gian%' OR a.notice LIKE 'Đơn đã%')))
            WHERE NOT EXISTS(SELECT FROM notify.lease_email_log l WHERE l.event_id=a.sid AND l.recipient=u.id AND l.notice=a.notice)
              AND NOT flow.is_kiosk_terminating(a.id)
              AND a.notice NOT LIKE 'Còn tối đa 7 ngày%'
            LIMIT 40
            """);
        await using var rows = await cmd.ExecuteReaderAsync(ct);
        while (await rows.ReadAsync(ct))
        {
            if (rows.IsDBNull(2) || !EmailSettings.IsAddress(rows.GetString(2))) continue;
            var notice = rows.GetString(4);
            var key = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(notice)));
            try
            {
                await delivery.SendOnceAsync($"lease:{rows.GetGuid(0)}:{rows.GetGuid(1)}:{key}",
                    new TransactionalEmail(rows.GetString(2), "FloraBot – Thông báo về tủ hoa", $"Tủ {rows.GetString(3)}. {notice} Mở FloraBot để xem chi tiết."), ct);
                await using var mark = data.CreateCommand("INSERT INTO notify.lease_email_log(event_id,recipient,notice) VALUES(@e,@u,@n) ON CONFLICT DO NOTHING");
                mark.Parameters.AddWithValue("e", rows.GetGuid(0));
                mark.Parameters.AddWithValue("u", rows.GetGuid(1));
                mark.Parameters.AddWithValue("n", notice);
                await mark.ExecuteNonQueryAsync(ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            { log.LogWarning("Lease reminder deferred ({Kind})", ex.GetType().Name); }
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await using var cmd = data.CreateCommand("SELECT flow.expire_rentals(); SELECT flow.close_expired_quotes()");
                await cmd.ExecuteNonQueryAsync(stoppingToken);
                await NotifyAsync(stoppingToken);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested) { log.LogWarning("Rental expiration unavailable ({Kind})", ex.GetType().Name); }
        }
    }
}
