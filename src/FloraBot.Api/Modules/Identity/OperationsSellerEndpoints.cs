using System.Security.Claims;
using FloraBot.Api.Data;
using FloraBot.Api.Data.Entities;
using FloraBot.Api.Modules.Notify;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace FloraBot.Api.Modules.Identity;

public sealed record OperationsSellerSummary(
    Guid Id,
    string ShopName,
    string Phone,
    string? Address,
    string Status,
    string? ContactEmail,
    string? BrandTone,
    DateTime CreatedAt,
    DateTime UpdatedAt);

public sealed record OperationsSellerPage(
    List<OperationsSellerSummary> Items,
    int Page,
    bool HasMore);

public sealed record OperationsSellerDetail(
    Guid Id,
    string ShopName,
    string Phone,
    string? Address,
    string Status,
    string? ContactEmail,
    string? BrandTone,
    DateTime CreatedAt,
    DateTime UpdatedAt);

public sealed record UpdateSellerStatusRequest(
    string Status,
    string Reason);

[System.Text.Json.Serialization.JsonUnmappedMemberHandling(System.Text.Json.Serialization.JsonUnmappedMemberHandling.Skip)]
public sealed record UpdateSellerShopRequest(
    string ShopName,
    string Phone,
    string? Address = null);

public static class OperationsSellerEndpoints
{
    private static readonly HashSet<string> ValidStatuses = new(StringComparer.OrdinalIgnoreCase)
    {
        "PENDING", "APPROVED", "ACTIVE", "PAST_DUE", "SUSPENDED", "CLOSED"
    };

    public static void MapOperationsSellers(this WebApplication app)
    {
        // 1. GET /api/operations/sellers
        app.MapGet("/api/operations/sellers", async (
            string? status,
            string? search,
            int? page,
            int? pageSize,
            FloraDbContext db,
            HttpContext http,
            CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl = "no-store";

            var pageNumber = page ?? 1;
            var size = pageSize ?? 25;
            if (pageNumber < 1 || pageNumber > 100000 || size < 1 || size > 100)
                return Results.Problem(statusCode: StatusCodes.Status400BadRequest, detail: "Tham số phân trang không hợp lệ.");

            var query = db.Sellers.AsNoTracking().AsQueryable();

            if (!string.IsNullOrWhiteSpace(status))
            {
                var upperStatus = status.Trim().ToUpperInvariant();
                if (!ValidStatuses.Contains(upperStatus))
                    return Results.Problem(statusCode: StatusCodes.Status400BadRequest, detail: "Trạng thái không hợp lệ.");
                query = query.Where(x => x.Status == upperStatus);
            }

            if (!string.IsNullOrWhiteSpace(search))
            {
                var term = search.Trim();
                if (term.Length > 100)
                    return Results.Problem(statusCode: StatusCodes.Status400BadRequest, detail: "Từ khóa tìm kiếm tối đa 100 ký tự.");
                query = query.Where(x => EF.Functions.ILike(x.ShopName, $"%{term}%") || EF.Functions.ILike(x.Phone, $"%{term}%"));
            }

            query = query.OrderByDescending(x => x.CreatedAt).ThenByDescending(x => x.Id);
            var rows = await query.Skip((pageNumber - 1) * size).Take(size + 1).ToListAsync(ct);
            var items = rows.Take(size).Select(MapToSummary).ToList();

            return Results.Ok(new OperationsSellerPage(items, pageNumber, rows.Count > size));
        })
        .RequireAuthorization("OperationsManager")
        .WithTags("Identity")
        .WithSummary("Danh sách shop bán hoa cho Operations Manager quản lý, có phân trang và lọc")
        .Produces<OperationsSellerPage>()
        .ProducesProblem(StatusCodes.Status400BadRequest)
        .ProducesProblem(StatusCodes.Status401Unauthorized)
        .ProducesProblem(StatusCodes.Status403Forbidden);

        // 2. GET /api/operations/sellers/{sellerId}
        app.MapGet("/api/operations/sellers/{sellerId:guid}", async (
            Guid sellerId,
            FloraDbContext db,
            HttpContext http,
            CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl = "no-store";

            var seller = await db.Sellers.AsNoTracking().SingleOrDefaultAsync(x => x.Id == sellerId, ct);

            if (seller is null)
                return Results.Problem(statusCode: StatusCodes.Status404NotFound, detail: "Shop không tồn tại.");

            return Results.Ok(MapToDetail(seller));
        })
        .RequireAuthorization("OperationsManager")
        .WithTags("Identity")
        .WithSummary("Chi tiết thông tin an toàn của một shop cho Operations Manager")
        .Produces<OperationsSellerDetail>()
        .ProducesProblem(StatusCodes.Status401Unauthorized)
        .ProducesProblem(StatusCodes.Status403Forbidden)
        .ProducesProblem(StatusCodes.Status404NotFound);

        // 3. PUT /api/operations/sellers/{sellerId}
        app.MapPut("/api/operations/sellers/{sellerId:guid}", async (
            Guid sellerId,
            UpdateSellerShopRequest request,
            NpgsqlDataSource data,
            HttpContext http,
            CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl = "no-store";

            if (!Guid.TryParse(http.User.FindFirstValue("sub"), out var managerId))
                return Results.Unauthorized();

            if (string.IsNullOrWhiteSpace(request.ShopName) || request.ShopName.Trim().Length is < 2 or > 120 || request.ShopName.Any(char.IsControl))
                return Results.Problem(statusCode: StatusCodes.Status400BadRequest, detail: "Tên shop phải từ 2 đến 120 ký tự và không chứa ký tự điều khiển.");

            if (string.IsNullOrWhiteSpace(request.Phone) || !AccountHierarchyEndpoints.PhonePattern().IsMatch(request.Phone.Trim()))
                return Results.Problem(statusCode: StatusCodes.Status400BadRequest, detail: "Số điện thoại Việt Nam không hợp lệ.");

            string? address = null;
            if (request.Address is not null)
            {
                var trimmedAddress = request.Address.Trim();
                if (trimmedAddress.Length > 300 || trimmedAddress.Any(char.IsControl))
                    return Results.Problem(statusCode: StatusCodes.Status400BadRequest, detail: "Địa chỉ tối đa 300 ký tự và không chứa ký tự điều khiển.");
                if (!string.IsNullOrWhiteSpace(trimmedAddress)) address = trimmedAddress;
            }

            var shopName = request.ShopName.Trim();
            var phone = AccountHierarchyEndpoints.NormalizePhone(request.Phone)!;

            await using var conn = await data.OpenConnectionAsync(ct);
            await using var tx = await conn.BeginTransactionAsync(ct);

            // Recheck actor active role with FOR SHARE on identity.users
            await using (var actorCheckCmd = new NpgsqlCommand("SELECT id FROM identity.users WHERE id = @actorId AND role = 'OPERATIONS_MANAGER' AND status = 'ACTIVE' FOR SHARE", conn, tx))
            {
                actorCheckCmd.Parameters.AddWithValue("actorId", managerId);
                var actorValid = await actorCheckCmd.ExecuteScalarAsync(ct);
                if (actorValid is null)
                {
                    await tx.RollbackAsync(ct);
                    return Results.Unauthorized();
                }
            }

            await using var lockCmd = new NpgsqlCommand("SELECT id FROM identity.sellers WHERE id = @id FOR UPDATE", conn, tx);
            lockCmd.Parameters.AddWithValue("id", sellerId);
            var exists = await lockCmd.ExecuteScalarAsync(ct);
            if (exists is null)
            {
                await tx.RollbackAsync(ct);
                return Results.Problem(statusCode: StatusCodes.Status404NotFound, detail: "Shop không tồn tại.");
            }

            // Preserve contact_email, bank details and status.
            await using var updateCmd = new NpgsqlCommand("""
                UPDATE identity.sellers
                SET shop_name = @shopName,
                    phone = @phone,
                    address = @address::text,
                    updated_at = app_now()
                WHERE id = @id
                """, conn, tx);
            updateCmd.Parameters.AddWithValue("id", sellerId);
            updateCmd.Parameters.AddWithValue("shopName", shopName);
            updateCmd.Parameters.AddWithValue("phone", phone);
            updateCmd.Parameters.Add(new NpgsqlParameter("address", NpgsqlTypes.NpgsqlDbType.Text) { Value = (object?)address ?? DBNull.Value });
            await updateCmd.ExecuteNonQueryAsync(ct);

            await using var auditCmd = new NpgsqlCommand("""
                SELECT flow.audit(@actor, 'SELLER_SHOP_UPDATED', 'sellers', @target,
                    jsonb_build_object('shop_name', @shopName, 'phone', @phone, 'address', @address::text))
                """, conn, tx);
            auditCmd.Parameters.AddWithValue("actor", managerId);
            auditCmd.Parameters.AddWithValue("target", sellerId);
            auditCmd.Parameters.AddWithValue("shopName", shopName);
            auditCmd.Parameters.AddWithValue("phone", phone);
            auditCmd.Parameters.Add(new NpgsqlParameter("address", NpgsqlTypes.NpgsqlDbType.Text) { Value = (object?)address ?? DBNull.Value });
            await auditCmd.ExecuteNonQueryAsync(ct);

            // Read updated snapshot inside the same transaction BEFORE commit; avoids post-commit race condition
            OperationsSellerDetail detail;
            await using (var selectCmd = new NpgsqlCommand("""
                SELECT s.id, s.shop_name, s.phone, s.address, s.status, s.contact_email, s.brand_tone,
                       s.created_at, s.updated_at
                FROM identity.sellers s
                WHERE s.id = @id
                """, conn, tx))
            {
                selectCmd.Parameters.AddWithValue("id", sellerId);
                await using var reader = await selectCmd.ExecuteReaderAsync(ct);
                if (!await reader.ReadAsync(ct))
                {
                    await tx.RollbackAsync(ct);
                    return Results.NotFound();
                }

                detail = new OperationsSellerDetail(
                    reader.GetGuid(0),
                    reader.GetString(1),
                    reader.GetString(2),
                    reader.IsDBNull(3) ? null : reader.GetString(3),
                    reader.GetString(4),
                    reader.IsDBNull(5) ? null : reader.GetString(5),
                    reader.IsDBNull(6) ? null : reader.GetString(6),
                    reader.GetDateTime(7),
                    reader.GetDateTime(8));
            }

            // Reader closed, commit transaction
            await tx.CommitAsync(ct);

            return Results.Ok(detail);
        })
        .RequireAuthorization("OperationsManager")
        .WithTags("Identity")
        .WithSummary("Cập nhật thông tin cơ bản của shop (tên shop, số điện thoại, địa chỉ) cho Operations Manager")
        .Produces<OperationsSellerDetail>()
        .ProducesProblem(StatusCodes.Status400BadRequest)
        .ProducesProblem(StatusCodes.Status401Unauthorized)
        .ProducesProblem(StatusCodes.Status403Forbidden)
        .ProducesProblem(StatusCodes.Status404NotFound);

        // 4. PATCH /api/operations/sellers/{sellerId}/status
        app.MapPatch("/api/operations/sellers/{sellerId:guid}/status", async (
            Guid sellerId,
            UpdateSellerStatusRequest request,
            NpgsqlDataSource data,
            HttpContext http,
            CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl = "no-store";

            if (!Guid.TryParse(http.User.FindFirstValue("sub"), out var managerId))
                return Results.Unauthorized();

            if (string.IsNullOrWhiteSpace(request.Reason))
                return Results.Problem(statusCode: StatusCodes.Status400BadRequest, detail: "Lý do là bắt buộc.");

            var reason = request.Reason.Trim();
            if (reason.Length is < 5 or > 1000)
                return Results.Problem(statusCode: StatusCodes.Status400BadRequest, detail: "Lý do phải từ 5 đến 1000 ký tự.");

            if (string.IsNullOrWhiteSpace(request.Status))
                return Results.Problem(statusCode: StatusCodes.Status400BadRequest, detail: "Trạng thái là bắt buộc.");

            var targetStatus = request.Status.Trim().ToUpperInvariant();
            if (targetStatus is not ("ACTIVE" or "SUSPENDED"))
            {
                if (targetStatus is "PENDING" or "APPROVED" or "PAST_DUE" or "CLOSED")
                    return Results.Problem(statusCode: StatusCodes.Status409Conflict, detail: $"Không thể chuyển trạng thái sang {targetStatus}.");
                return Results.Problem(statusCode: StatusCodes.Status400BadRequest, detail: "Trạng thái không hợp lệ. Chỉ chấp nhận ACTIVE hoặc SUSPENDED.");
            }

            await using var connection = await data.OpenConnectionAsync(ct);
            await using var tx = await connection.BeginTransactionAsync(ct);

            // Row-level lock
            await using var selectCmd = new NpgsqlCommand("SELECT status FROM identity.sellers WHERE id = @id FOR UPDATE", connection, tx);
            selectCmd.Parameters.AddWithValue("id", sellerId);
            var currentStatus = (string?)await selectCmd.ExecuteScalarAsync(ct);

            if (currentStatus is null)
            {
                await tx.RollbackAsync(ct);
                return Results.Problem(statusCode: StatusCodes.Status404NotFound, detail: "Shop không tồn tại.");
            }

            // Defensive whitelist: strictly allow ACTIVE->SUSPENDED or SUSPENDED->ACTIVE only
            if (!((currentStatus == "ACTIVE" && targetStatus == "SUSPENDED") || (currentStatus == "SUSPENDED" && targetStatus == "ACTIVE")))
            {
                await tx.RollbackAsync(ct);
                if (string.Equals(currentStatus, targetStatus, StringComparison.OrdinalIgnoreCase))
                    return Results.Problem(statusCode: StatusCodes.Status409Conflict, detail: $"Shop hiện đã ở trạng thái {targetStatus}.");
                return Results.Problem(statusCode: StatusCodes.Status409Conflict, detail: $"Không thể chuyển trạng thái shop từ {currentStatus} sang {targetStatus}.");
            }

            if (currentStatus == "SUSPENDED" && targetStatus == "ACTIVE")
            {
                await using var validCmd = new NpgsqlCommand("SELECT flow.package_valid(@id)", connection, tx);
                validCmd.Parameters.AddWithValue("id", sellerId);
                var isValid = (bool)(await validCmd.ExecuteScalarAsync(ct) ?? false);
                if (!isValid)
                {
                    await tx.RollbackAsync(ct);
                    return Results.Problem(statusCode: StatusCodes.Status409Conflict, detail: "Shop không có kiosk với kỳ thuê còn hiệu lực.");
                }
            }

            var now = DateTime.UtcNow;
            await using var updateCmd = new NpgsqlCommand("UPDATE identity.sellers SET status = @status, updated_at = @now WHERE id = @id", connection, tx);
            updateCmd.Parameters.AddWithValue("status", targetStatus);
            updateCmd.Parameters.AddWithValue("now", now);
            updateCmd.Parameters.AddWithValue("id", sellerId);
            try
            {
                await updateCmd.ExecuteNonQueryAsync(ct);

                // Audit in same transaction
                var auditAction = $"SELLER_STATUS_{targetStatus}";
                await using var auditCmd = new NpgsqlCommand("SELECT flow.audit(@actor, @action, 'sellers', @id, jsonb_build_object('from', @from, 'to', @to, 'reason', @reason))", connection, tx);
                auditCmd.Parameters.AddWithValue("actor", managerId);
                auditCmd.Parameters.AddWithValue("action", auditAction);
                auditCmd.Parameters.AddWithValue("id", sellerId);
                auditCmd.Parameters.AddWithValue("from", currentStatus);
                auditCmd.Parameters.AddWithValue("to", targetStatus);
                auditCmd.Parameters.AddWithValue("reason", reason);
                await auditCmd.ExecuteNonQueryAsync(ct);

                // Return snapshot from same transaction to avoid EF re-read race
                await using var selectDetailCmd = new NpgsqlCommand("""
                    SELECT s.id, s.shop_name, s.phone, s.address, s.contact_email, s.brand_tone,
                           s.created_at
                    FROM identity.sellers s
                    WHERE s.id = @id
                    """, connection, tx);
                selectDetailCmd.Parameters.AddWithValue("id", sellerId);

                OperationsSellerDetail detail;
                await using (var detailReader = await selectDetailCmd.ExecuteReaderAsync(ct))
                {
                    await detailReader.ReadAsync(ct);
                    detail = new OperationsSellerDetail(
                        detailReader.GetGuid(0),
                        detailReader.GetString(1),
                        detailReader.GetString(2),
                        detailReader.IsDBNull(3) ? null : detailReader.GetString(3),
                        targetStatus,
                        detailReader.IsDBNull(4) ? null : detailReader.GetString(4),
                        detailReader.IsDBNull(5) ? null : detailReader.GetString(5),
                        detailReader.GetDateTime(6),
                        now);
                }

                await tx.CommitAsync(ct);
                return Results.Ok(detail);
            }
            catch (Exception)
            {
                await tx.RollbackAsync(ct);
                return Results.Problem(statusCode: StatusCodes.Status500InternalServerError, detail: "Không thể xử lý thay đổi trạng thái lúc này.");
            }
        })
        .RequireAuthorization("OperationsManager")
        .WithTags("Identity")
        .WithSummary("Chuyển đổi trạng thái shop giữa ACTIVE và SUSPENDED kèm lý do bắt buộc")
        .Produces<OperationsSellerDetail>()
        .ProducesProblem(StatusCodes.Status400BadRequest)
        .ProducesProblem(StatusCodes.Status401Unauthorized)
        .ProducesProblem(StatusCodes.Status403Forbidden)
        .ProducesProblem(StatusCodes.Status404NotFound)
        .ProducesProblem(StatusCodes.Status409Conflict);

        // 4. GET /api/operations/sellers/{sellerId}/status-history
        app.MapGet("/api/operations/sellers/{sellerId:guid}/status-history", async (
            Guid sellerId,
            int? page,
            int? pageSize,
            NpgsqlDataSource data,
            FloraDbContext db,
            HttpContext http,
            CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl = "no-store";

            var pageNumber = page ?? 1;
            var size = pageSize ?? 20;
            if (pageNumber < 1 || pageNumber > 100000 || size < 1 || size > 100)
                return Results.Problem(statusCode: StatusCodes.Status400BadRequest, detail: "Tham số phân trang không hợp lệ.");

            var exists = await db.Sellers.AsNoTracking().AnyAsync(x => x.Id == sellerId, ct);
            if (!exists)
                return Results.Problem(statusCode: StatusCodes.Status404NotFound, detail: "Shop không tồn tại.");

            var history = await SellerStatusHistory.ReadAsync(data, sellerId, pageNumber, size, ct);
            return Results.Ok(history);
        })
        .RequireAuthorization("OperationsManager")
        .WithTags("Identity")
        .WithSummary("Lịch sử thay đổi trạng thái của shop từ nhật ký kiểm toán")
        .Produces<SellerStatusHistoryResponse>()
        .ProducesProblem(StatusCodes.Status400BadRequest)
        .ProducesProblem(StatusCodes.Status401Unauthorized)
        .ProducesProblem(StatusCodes.Status403Forbidden)
        .ProducesProblem(StatusCodes.Status404NotFound);
    }

    private static OperationsSellerSummary MapToSummary(Seller s) =>
        new(s.Id, s.ShopName, s.Phone, s.Address, s.Status,
            s.ContactEmail, s.BrandTone, s.CreatedAt, s.UpdatedAt);

    private static OperationsSellerDetail MapToDetail(Seller s) =>
        new(s.Id, s.ShopName, s.Phone, s.Address, s.Status,
            s.ContactEmail, s.BrandTone, s.CreatedAt, s.UpdatedAt);
}
