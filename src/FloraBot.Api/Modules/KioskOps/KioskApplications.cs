using System.Globalization;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using DotNetCore.CAP;
using FloraBot.Api.Data;
using FloraBot.Api.Data.Entities;
using FloraBot.Api.Infrastructure;
using FloraBot.Api.Modules.Identity;
using FloraBot.Api.Modules.Notify;
using FloraBot.Api.Modules.Payment;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace FloraBot.Api.Modules.KioskOps;

public sealed record CreateKioskApplicationRequest(
    Guid KioskId,
    string ShopName,
    string Phone,
    string ContactEmail,
    string? BankName = null,
    string? BankHolder = null,
    string? BankAccountNumber = null
);

public sealed record CreateAdditionalKioskApplicationRequest(Guid KioskId);

public sealed record CancelKioskApplicationRequest(string? Reason);
public sealed record ConfirmKioskApplicationRequest(string Note);
public sealed record ScheduleKioskApplicationRequest(Guid TechnicianId, DateOnly ScheduledDate, string TimeWindow, Guid KioskId);
public sealed record ReworkKioskApplicationRequest(string Reason);
public sealed record RejectKioskApplicationRequest(string Reason);
public sealed record PlatformFailureRequest(string Reason);
public sealed record EnrollKioskRequest(string Code, string Name, string HardwareId, string? MqttClientId, string? Region,
    int? SlotCount = null, Guid? ApplicationId = null, string? Address = null, double? Latitude = null,
    double? Longitude = null, int? WalkInSlots = null, int? PreorderSlots = null, long? AnnualRentalPrice = null);
public sealed record UpdateManagerKioskRequest(string Name, string Address, string Region, double Latitude,
    double Longitude, int WalkInSlots, int PreorderSlots, long AnnualRentalPrice);
public sealed record UpdateManagerKioskResponse(Guid Id, string Code, string Name, string Address, string Region,
    string Status, int TotalSlots, int WalkInSlots, int PreorderSlots, long AnnualRentalPrice,
    double? Latitude, double? Longitude, DateTime UpdatedAt);
public sealed record SubmitInstallationReportRequest(string Report);
public sealed record AttachKioskEvidenceRequest(Guid Id, string Reference);
public sealed record ConfirmKioskRefundRequest(string Reference, string EvidenceReference);
public sealed record ProvisionKioskKeyResponse(Guid KioskId, string ApiKey)
{
    public override string ToString() => "[Kiosk API key redacted]";
}
public sealed record EnrollKioskResponse(Guid Id, string Code, string Name, int SlotCount, string Status, string ApiKey,
    int WalkInSlots = 0, int PreorderSlots = 0, Guid? ApplicationId = null, Esp32ProvisioningStatus? Provisioning = null,
    long? AnnualRentalPrice = null);
public sealed record KioskRentalOfferResponse(Guid Id, string Code, string Name, string Address, string Region,
    string Status, int TotalSlots, int WalkInSlots, int PreorderSlots, long AnnualRentalPrice,
    double? Latitude, double? Longitude);
public sealed record ManagerKioskRentalInventoryResponse(Guid Id, string Code, string Name, string Address,
    string Region, string Status, int TotalSlots, int WalkInSlots, int PreorderSlots,
    long? AnnualRentalPrice, bool AvailableForRent, double? Latitude, double? Longitude, bool CanEdit,
    string RentalStatus, string? ShopName);
public sealed record KioskRefundBankResponse(string BankName, string Holder, string AccountNumber, string ContactPhone);

public sealed record KioskApplicationResponse(
    Guid Id,
    Guid CustomerId,
    long AnnualFee,
    int TotalSlots,
    string ShopName,
    string Phone,
    string ContactEmail,
    string InstallationAddress,
    double Latitude,
    double Longitude,
    string? BankName,
    string? BankHolder,
    string? BankAccountSuffix,
    string Status,
    DateTime CreatedAt,
    DateTime UpdatedAt,
    Guid? PaymentId,
    string? PaymentStatus,
    string? ReviewNote,
    DateTime? ConfirmedAt,
    Guid? AssignedTechnicianId,
    string? AssignedTechnicianName,
    Guid? AssignedKioskId,
    string? AssignedKioskCode,
    DateOnly? ScheduledDate,
    string? TimeWindow,
    string? TechnicianReport,
    string? ReworkReason,
    DateTime? HandoverAt,
    Guid? HandoverBy,
    Guid? SellerId,
    bool CanVoluntaryCancel,
    int? WalkInSlots,
    int? PreorderSlots,
    string PricingMode,
    long? WalkInAnnualPrice,
    long? PreorderAnnualPrice,
    int? PricingVersion
);

public sealed record RentalRequestListItem(Guid Id, string Status, DateTime CreatedAt,
    string? ShopName, string Phone, string TypeName, string Address, string? Reason);
public sealed record KioskApplicationPage(List<KioskApplicationResponse> Items, int Page, bool HasMore,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    List<RentalRequestListItem>? RentalRequests = null);
public sealed record KioskApplicationDetailResponse(KioskApplicationResponse Application, List<IncidentPhoto> EvidencePhotos,
    int EvidencePage = 1, int EvidencePageSize = 25, bool EvidenceHasMore = false);

public sealed record TechnicianInstallationSummary(
    Guid Id,
    string ShopName,
    string Phone,
    string ContactEmail,
    string InstallationAddress,
    double Latitude,
    double Longitude,
    string? KioskCode,
    DateOnly? ScheduledDate,
    string? TimeWindow,
    string Status,
    string? ReworkReason
);

public sealed record TechnicianInstallationDetail(
    Guid Id,
    string ShopName,
    string Phone,
    string ContactEmail,
    string InstallationAddress,
    double Latitude,
    double Longitude,
    Guid? KioskId,
    string? KioskCode,
    DateOnly? ScheduledDate,
    string? TimeWindow,
    string Status,
    string? TechnicianReport,
    string? ReworkReason,
    List<StaffEvidenceItem> Evidence,
    int EvidencePage = 1,
    int EvidencePageSize = 25,
    bool EvidenceHasMore = false
);

public sealed record EligibleKioskResponse(Guid Id, string Code, string Name, int SlotCount, string Status,
    int WalkInSlots = 0, int PreorderSlots = 0, int UnclassifiedSlots = 0);
public sealed record AdminKioskRefundSummary(
    Guid Id,
    string ShopName,
    long Amount,
    string? BankName,
    string? BankHolder,
    string? BankAccountSuffix,
    bool HasRefundDestination,
    string? RefundReason,
    string Status,
    Guid? RefundApprovedBy,
    DateTime CreatedAt,
    string? DestinationIssue = null
);

public static partial class KioskApplications
{
    [GeneratedRegex("^(0[35789][0-9]{8}|\\+84[35789][0-9]{8})$")]
    private static partial Regex PhoneRegex();

    [GeneratedRegex(@"^(?<start>([01][0-9]|2[0-3]):[0-5][0-9])(?:\s*-\s*(?<end>([01][0-9]|2[0-3]):[0-5][0-9]))?$")]
    private static partial Regex TimeWindowRegex();

    private static Guid Actor(HttpContext http) => Guid.Parse(http.User.FindFirstValue("sub")!);
    private static string TechEvidenceBinding(Guid actor, Guid appId) => $"tech-kiosk:{actor}:{appId}";
    private static async Task<bool> OwnsApplicationAsync(
        FloraDbContext db,
        HttpContext http,
        KioskApplication application,
        CancellationToken ct)
    {
        var actor = Actor(http);
        if (application.CustomerId != actor) return false;
        var identity = await db.Users.AsNoTracking()
            .Where(x => x.Id == actor)
            .Select(x => new { x.Role, x.Status, x.SellerId })
            .SingleOrDefaultAsync(ct);
        if (identity is null || identity.Status != "ACTIVE") return false;

        var tokenRole = http.User.FindFirstValue("role");
        if (tokenRole == "CUSTOMER")
            return identity.Role == "CUSTOMER" && application.SellerId is null;

        return tokenRole == "SELLER"
            && identity.Role == "SELLER"
            && Guid.TryParse(http.User.FindFirstValue("seller_id"), out var sellerId)
            && identity.SellerId == sellerId
            && application.SellerId == sellerId;
    }

    private static string? MaskAccount(string? enc, IDataProtectionProvider protection)
    {
        if (string.IsNullOrWhiteSpace(enc)) return null;
        try
        {
            var clear = protection.CreateProtector("bank-account-v1").Unprotect(enc);
            return SellerBankInput.ValidAccount(clear) ? clear[^4..] : null;
        }
        catch (CryptographicException)
        {
            return null;
        }
    }

    private static bool CanReadProtectedAccount(string? enc, IDataProtectionProvider protection)
    {
        if (string.IsNullOrWhiteSpace(enc)) return false;
        try
        {
            return SellerBankInput.ValidAccount(protection.CreateProtector("bank-account-v1").Unprotect(enc));
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    private sealed record PersonalRefundDestination(string BankName, string Holder, string Account,
        string Phone, string PersonalCipher);

    // Legacy first rentals retain their original bank snapshot.
    private static bool UsesPersonalRefund(KioskApplication row) =>
        row.SellerId.HasValue || row.BankAccountNoEnc is null;

    private static bool MatchesApplicant(User owner, Guid? sellerId) =>
        owner.Status == "ACTIVE" && owner.SellerId == sellerId
        && owner.Role == (sellerId.HasValue ? "SELLER" : "CUSTOMER");

    private static string? RefundIssue(User? owner, Guid? seller, PersonalRefundDestination? personal)
    {
        if (owner is null || !MatchesApplicant(owner, seller))
            return "Kiểm tra tài khoản đã đăng ký thuê và shop sở hữu.";
        if (string.IsNullOrWhiteSpace(owner.Profile?.BankName)) return "Chủ shop cần thêm ngân hàng trong hồ sơ cá nhân.";
        if (string.IsNullOrWhiteSpace(owner.Profile.AccountHolder)) return "Thiếu tên chủ tài khoản cá nhân.";
        if (string.IsNullOrWhiteSpace(owner.Profile.AccountEncrypted)) return "Thiếu số tài khoản cá nhân.";
        if (personal is null) return "Không xác minh được số tài khoản. Chủ shop cần lưu lại thông tin ngân hàng cá nhân.";
        return PhoneRegex().IsMatch(personal.Phone) ? null : "Chủ shop cần cập nhật số điện thoại trong hồ sơ cá nhân.";
    }

    private static PersonalRefundDestination? ReadPersonalRefundDestination(User? owner, Guid? sellerId,
        IDataProtectionProvider protection)
    {
        if (owner is null || !MatchesApplicant(owner, sellerId) || owner.Profile is not { } profile
            || string.IsNullOrWhiteSpace(profile.BankName) || profile.BankName.Length > 120
            || profile.BankName.Any(char.IsControl)
            || string.IsNullOrWhiteSpace(profile.AccountHolder) || profile.AccountHolder.Length > 120
            || profile.AccountHolder.Any(char.IsControl)
            || string.IsNullOrWhiteSpace(profile.AccountEncrypted)
            || string.IsNullOrWhiteSpace(profile.AccountLast4)) return null;
        try
        {
            var account = protection.CreateProtector("personal-bank-account-v1").Unprotect(profile.AccountEncrypted);
            if (!SellerBankInput.ValidAccount(account) || !string.Equals(profile.AccountLast4, account[^4..], StringComparison.Ordinal))
                return null;
            return new PersonalRefundDestination(profile.BankName, profile.AccountHolder, account,
                owner.Phone ?? "", profile.AccountEncrypted);
        }
        catch (CryptographicException)
        {
            return null;
        }
    }

    public static void MapKioskApplications(this WebApplication app)
    {
        RentalBoard(app);
        // 1. Customer: Apply for annual kiosk lease
        app.MapPost("/api/member/kiosk-applications", async (
            CreateKioskApplicationRequest input,
            HttpContext http,
            NpgsqlDataSource data,
            FloraDbContext db,
            IDataProtectionProvider protection,
            CancellationToken ct) =>
        {
            await using var regions = data.CreateCommand("SELECT EXISTS(SELECT FROM kiosk_ops.management_areas)");
            if (await regions.ExecuteScalarAsync(ct) is true)
                return Results.Problem(statusCode: 409, detail: "Vui lòng cập nhật ứng dụng và chọn khu vực trước khi thuê.");
            var actor = Actor(http);
            var role = http.User.FindFirstValue("role");
            if (role != "CUSTOMER")
                return Results.Problem(statusCode: 403, detail: "Chỉ tài khoản khách hàng (CUSTOMER) mới được đăng ký thuê kiosk.");

            var errors = new Dictionary<string, string[]>();
            if (input.KioskId == Guid.Empty)
                errors["kioskId"] = ["Vui lòng chọn kiosk đang được Manager mở cho thuê."];
            if (string.IsNullOrWhiteSpace(input.ShopName) || input.ShopName.Trim().Length is < 2 or > 120 || input.ShopName.Any(char.IsControl))
                errors["shopName"] = ["Tên shop từ 2 đến 120 ký tự, không chứa ký tự điều khiển."];
            if (string.IsNullOrWhiteSpace(input.Phone) || !PhoneRegex().IsMatch(input.Phone.Trim()))
                errors["phone"] = ["Số điện thoại Việt Nam hợp lệ."];
            if (string.IsNullOrWhiteSpace(input.ContactEmail) || !EmailSettings.IsAddress(input.ContactEmail.Trim()))
                errors["contactEmail"] = ["Email liên hệ không hợp lệ."];
            if (errors.Count > 0)
                return Results.ValidationProblem(errors);

            await using var command = data.CreateCommand("SELECT flow.request_kiosk_inventory_application(@customer, @kiosk, @shop, @phone, @email, NULL, NULL, NULL)");
            command.Parameters.AddWithValue("customer", actor);
            command.Parameters.AddWithValue("kiosk", input.KioskId);
            command.Parameters.AddWithValue("shop", input.ShopName.Trim());
            command.Parameters.AddWithValue("phone", input.Phone.Trim());
            command.Parameters.AddWithValue("email", input.ContactEmail.Trim().ToLowerInvariant());
            Guid createdId;
            try
            {
                createdId = (Guid)(await command.ExecuteScalarAsync(ct))!;
            }
            catch (PostgresException ex) when (ex.SqlState == "P0001")
            {
                return Results.Problem(statusCode: 409, detail: ex.MessageText);
            }
            catch (PostgresException ex) when (ex.SqlState == "42501")
            {
                return Results.Problem(statusCode: 403, detail: ex.MessageText);
            }
            catch (PostgresException ex) when (ex.SqlState == "22023")
            {
                return Results.Problem(statusCode: 400, detail: ex.MessageText);
            }
            catch (PostgresException ex) when (ex.SqlState == "55000")
            {
                return Results.Problem(statusCode: 503, detail: ex.MessageText);
            }
            catch (PostgresException ex) when (ex.SqlState == "P0002")
            {
                return Results.NotFound(new { detail = ex.MessageText });
            }
            catch (PostgresException ex) when (ex.SqlState == "23505")
            {
                return Results.Problem(statusCode: 409, detail: "Kiosk vừa được giữ bởi yêu cầu thuê khác. Hãy tải lại danh sách.");
            }

            var application = await db.KioskApplications.AsNoTracking().SingleAsync(x => x.Id == createdId, ct);
            var (_, kioskCode) = await ResolveNames(data, null, application.AssignedKioskId, ct);
            var response = MapApplication(application, null, kioskCode, "PENDING", protection);
            return Results.Created($"/api/member/kiosk-applications/{createdId}", response);
        }).RequireAuthorization("PreorderCustomer").WithTags("KioskOnboarding").Produces<KioskApplicationResponse>(201);

        // Existing Seller: request another whole kiosk under the same shop profile.
        app.MapPost("/api/me/kiosk-applications", async (
            CreateAdditionalKioskApplicationRequest input,
            HttpContext http,
            NpgsqlDataSource data,
            FloraDbContext db,
            IDataProtectionProvider protection,
            CancellationToken ct) =>
        {
            await using var regions = data.CreateCommand("SELECT EXISTS(SELECT FROM kiosk_ops.management_areas)");
            if (await regions.ExecuteScalarAsync(ct) is true)
                return Results.Problem(statusCode: 409, detail: "Vui lòng cập nhật ứng dụng và chọn khu vực trước khi thuê.");
            if (input.KioskId == Guid.Empty)
                return Results.Problem(statusCode: 400, detail: "Vui lòng chọn kiosk đang được Manager mở cho thuê.");

            if (!Guid.TryParse(http.User.FindFirstValue("seller_id"), out var sellerId))
                return Results.Problem(statusCode: 403, detail: "Tài khoản chưa được gắn với Seller đang hoạt động.");

            await using var command = data.CreateCommand("SELECT flow.request_seller_kiosk_inventory_application(@user, @seller, @kiosk)");
            command.Parameters.AddWithValue("user", Actor(http));
            command.Parameters.AddWithValue("seller", sellerId);
            command.Parameters.AddWithValue("kiosk", input.KioskId);

            Guid createdId;
            try
            {
                createdId = (Guid)(await command.ExecuteScalarAsync(ct))!;
            }
            catch (PostgresException ex) when (ex.SqlState == "P0001")
            {
                return Results.Problem(statusCode: 409, detail: ex.MessageText);
            }
            catch (PostgresException ex) when (ex.SqlState == "42501")
            {
                return Results.Problem(statusCode: 403, detail: ex.MessageText);
            }
            catch (PostgresException ex) when (ex.SqlState == "22023")
            {
                return Results.Problem(statusCode: 400, detail: ex.MessageText);
            }
            catch (PostgresException ex) when (ex.SqlState == "55000")
            {
                return Results.Problem(statusCode: 503, detail: ex.MessageText);
            }
            catch (PostgresException ex) when (ex.SqlState == "P0002")
            {
                return Results.NotFound(new { detail = ex.MessageText });
            }
            catch (PostgresException ex) when (ex.SqlState == "23505")
            {
                return Results.Problem(statusCode: 409, detail: "Kiosk vừa được giữ bởi yêu cầu thuê khác. Hãy tải lại danh sách.");
            }

            var application = await db.KioskApplications.AsNoTracking().SingleAsync(x => x.Id == createdId, ct);
            var (_, kioskCode) = await ResolveNames(data, null, application.AssignedKioskId, ct);
            var response = MapApplication(application, null, kioskCode, "PENDING", protection);
            return Results.Created($"/api/member/kiosk-applications/{createdId}", response);
        }).RequireAuthorization("Seller").WithTags("KioskOnboarding").Produces<KioskApplicationResponse>(201);

        // 2. Customer: Get all kiosk applications, newest first
        app.MapGet("/api/member/kiosk-applications/current", async (
            int? page,
            int? pageSize,
            HttpContext http,
            FloraDbContext db,
            IDataProtectionProvider protection,
            NpgsqlDataSource data,
            CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            var actor = Actor(http);
            var paging = PageRequest.Create(page, pageSize);
            var applications = await db.KioskApplications.AsNoTracking()
                .Where(x => x.CustomerId == actor)
                .OrderByDescending(x => x.CreatedAt)
                .ThenByDescending(x => x.Id)
                .Skip(paging.Offset).Take(paging.PageSize + 1)
                .ToListAsync(ct);
            var hasMore = applications.Count > paging.PageSize;
            applications = applications.Take(paging.PageSize).ToList();

            var results = new List<KioskApplicationResponse>(applications.Count);
            foreach (var application in applications)
            {
                var (techName, kioskCode) = await ResolveNames(data, application.AssignedTechnicianId, application.AssignedKioskId, ct);
                var payStatus = application.PaymentId.HasValue
                    ? await ResolvePaymentStatus(data, application.PaymentId.Value, ct)
                    : null;
                results.Add(MapApplication(application, techName, kioskCode, payStatus, protection));
            }

            return Results.Ok(new PagedListResponse<KioskApplicationResponse>(results, paging.Page, paging.PageSize, hasMore));
        }).RequireAuthorization("Member").WithTags("KioskOnboarding").Produces<PagedListResponse<KioskApplicationResponse>>();

        // 3. Customer: Create payment link using immutable snapshot amount
        app.MapPost("/api/member/kiosk-applications/{id:guid}/payment-link", async (
            Guid id,
            HttpContext http,
            FloraDbContext db,
            NpgsqlDataSource data,
            PayOsClient gateway,
            CancellationToken ct) =>
        {
            var actor = Actor(http);
            var appRow = await db.KioskApplications.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct);
            if (appRow is null || !await OwnsApplicationAsync(db, http, appRow, ct)) return Results.NotFound();
            if (appRow.Status != "AWAITING_PAYMENT")
                return Results.Problem(statusCode: 409, detail: "Hồ sơ không ở trạng thái chờ thanh toán.");

            if (!gateway.IsConfigured)
                return Results.Problem(statusCode: 503, detail: "Cổng thanh toán payOS chưa được cấu hình.");

            if (!appRow.PaymentId.HasValue) return Results.Problem(statusCode: 500);
            if (appRow.AnnualFee is not > 0)
                return Results.Problem(statusCode: 409, detail: "Hồ sơ chưa có giá thuê năm hợp lệ.");

            await using var deadline = data.CreateCommand("SELECT floor(extract(epoch FROM deadline))::bigint FROM kiosk_ops.rental_requests WHERE application_id=@app");
            deadline.Parameters.AddWithValue("app", id);
            var expiresAt = await deadline.ExecuteScalarAsync(ct) as long?;
            if (expiresAt <= DateTimeOffset.UtcNow.ToUnixTimeSeconds())
                return Results.Problem(statusCode: 409, detail: "Đã hết thời gian giữ tủ. Vui lòng đăng ký lại.");
            await using var reserve = data.CreateCommand("SELECT flow.reserve_gateway_order(@id)");
            reserve.Parameters.AddWithValue("id", appRow.PaymentId.Value);
            var orderCode = (long)(await reserve.ExecuteScalarAsync(ct))!;

            var amount = appRow.AnnualFee.Value;

            try
            {
                var result = await PayOsPaymentLinks.CreateAsync(data, gateway, appRow.PaymentId.Value, orderCode, amount, ct, expiresAt);
                await using var save = data.CreateCommand("SELECT flow.set_payment_checkout_url(@id, @url, @actor, @appId)");
                save.Parameters.AddWithValue("url", result.CheckoutUrl);
                save.Parameters.AddWithValue("id", appRow.PaymentId.Value);
                save.Parameters.AddWithValue("actor", actor);
                save.Parameters.AddWithValue("appId", appRow.Id);
                await save.ExecuteNonQueryAsync(ct);
                return Results.Ok(result);
            }
            catch (Exception ex) when (ex is PaymentGatewayException or HttpRequestException or JsonException or InvalidOperationException or KeyNotFoundException or FormatException || ex is OperationCanceledException && !ct.IsCancellationRequested)
            {
                return Results.Problem(statusCode: 502, detail: "Không thể khởi tạo liên kết thanh toán với cổng payOS. Vui lòng thử lại.");
            }
        }).RequireAuthorization("KioskApplicationOwner").WithTags("KioskOnboarding").Produces<PaymentLinkResponse>();

        // 4. Customer: Cancel / Request refund
        app.MapPost("/api/member/kiosk-applications/{id:guid}/cancel", async (
            Guid id,
            CancelKioskApplicationRequest? input,
            HttpContext http,
            FloraDbContext db,
            NpgsqlDataSource data,
            IDataProtectionProvider protection,
            CancellationToken ct) =>
        {
            var actor = Actor(http);
            var appRow = await db.KioskApplications.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct);
            if (appRow is null || !await OwnsApplicationAsync(db, http, appRow, ct)) return Results.NotFound();

            await using var command = data.CreateCommand("SELECT flow.kiosk_application_cancel(@id, @actor, @reason, @refundBank, @refundHolder, @refundAccount, @refundPhone)");
            command.Parameters.AddWithValue("id", id);
            command.Parameters.AddWithValue("actor", actor);
            command.Parameters.AddWithValue("reason", (object?)input?.Reason ?? DBNull.Value);
            command.Parameters.Add("refundBank", NpgsqlTypes.NpgsqlDbType.Text).Value = DBNull.Value;
            command.Parameters.Add("refundHolder", NpgsqlTypes.NpgsqlDbType.Text).Value = DBNull.Value;
            command.Parameters.Add("refundAccount", NpgsqlTypes.NpgsqlDbType.Text).Value = DBNull.Value;
            command.Parameters.Add("refundPhone", NpgsqlTypes.NpgsqlDbType.Text).Value = DBNull.Value;

            try
            {
                await command.ExecuteScalarAsync(ct);
            }
            catch (PostgresException ex) when (ex.SqlState == "22023")
            {
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["refund"] = [ex.MessageText] });
            }
            catch (PostgresException ex) when (ex.SqlState == "P0001")
            {
                return Results.Problem(statusCode: 409, detail: ex.MessageText);
            }
            catch (PostgresException ex) when (ex.SqlState == "42501")
            {
                return Results.Problem(statusCode: 403, detail: ex.MessageText);
            }

            var updated = await db.KioskApplications.AsNoTracking().SingleAsync(x => x.Id == id, ct);
            return Results.Ok(MapApplication(updated, null, null, null, protection));
        }).RequireAuthorization("KioskApplicationOwner").WithTags("KioskOnboarding").Produces<KioskApplicationResponse>();

        // 5. Customer / Admin: Owner-only server-to-server status reconciliation (allows late paid after cancel/reject)
        app.MapPost("/api/member/kiosk-applications/{id:guid}/reconcile", async (
            Guid id,
            HttpContext http,
            FloraDbContext db,
            NpgsqlDataSource data,
            PayOsClient gateway,
            ICapPublisher publisher,
            IDataProtectionProvider protection,
            CancellationToken ct) =>
        {
            var actor = Actor(http);
            var role = http.User.FindFirstValue("role");
            var appRow = await db.KioskApplications.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct);
            if (appRow is null) return Results.NotFound();
            if (role != "ADMIN" && !await OwnsApplicationAsync(db, http, appRow, ct)) return Results.NotFound();

            if (appRow.Status != "AWAITING_PAYMENT" && appRow.Status != "CANCELLED" && appRow.Status != "REJECTED")
                return Results.Problem(statusCode: 409, detail: "Hồ sơ không ở trạng thái cần đối soát thanh toán.");

            if (!gateway.IsConfigured)
                return Results.Problem(statusCode: 503, detail: "Cổng thanh toán chưa được cấu hình.");

            if (!appRow.PaymentId.HasValue) return Results.Problem(statusCode: 500);
            if (appRow.AnnualFee is not > 0)
                return Results.Problem(statusCode: 409, detail: "Hồ sơ chưa có giá thuê năm hợp lệ.");

            await using var findOrder = data.CreateCommand("SELECT flow.get_payment_order_code(@id)");
            findOrder.Parameters.AddWithValue("id", appRow.PaymentId.Value);
            var codeObj = await findOrder.ExecuteScalarAsync(ct);
            if (codeObj is not long orderCode)
                return Results.Problem(statusCode: 409, detail: "Chưa có thông tin giao dịch cổng thanh toán.");

            var expectedAmount = appRow.AnnualFee.Value;

            JsonElement verified;
            try
            {
                verified = await gateway.GetPaymentRequestAsync(orderCode, ct);
            }
            catch (Exception ex) when (ex is PaymentGatewayException or HttpRequestException or JsonException)
            {
                return Results.Problem(statusCode: 502, detail: "Không thể tra cứu trạng thái giao dịch từ payOS.");
            }

            var status = verified.TryGetProperty("status", out var s) ? s.GetString() : null;
            var amount = verified.TryGetProperty("amount", out var a) && a.TryGetInt64(out var amt) ? amt : 0;
            var returnedOrderCode = verified.TryGetProperty("orderCode", out var oc) && oc.TryGetInt64(out var codeVal) ? codeVal : 0;

            if (status != "PAID")
                return Results.Problem(statusCode: 409, detail: "Giao dịch chưa được thanh toán thành công trên payOS.");

            if (returnedOrderCode != orderCode)
                return Results.Problem(statusCode: 409, detail: "Mã đơn hàng payOS không khớp.");

            if (amount != expectedAmount)
                return Results.Problem(statusCode: 409, detail: "Số tiền giao dịch payOS không khớp với giá thuê tủ đã chốt.");

            var reference = verified.TryGetProperty("reference", out var r) ? r.GetString() : ("RECONCILE-" + orderCode);

            await using var connection = await data.OpenConnectionAsync(ct);
            using var outbox = await connection.BeginTransactionAsync(publisher, cancellationToken: ct);
            var transaction = (NpgsqlTransaction)outbox.DbTransaction!;

            await using var checkCmd = new NpgsqlCommand("SELECT flow.get_payment_status(@id)", connection, transaction);
            checkCmd.Parameters.AddWithValue("id", appRow.PaymentId.Value);
            var currentPaymentStatus = (string?)await checkCmd.ExecuteScalarAsync(ct);
            var alreadySucceeded = currentPaymentStatus == "SUCCEEDED";

            await using var settle = new NpgsqlCommand("SELECT flow.kiosk_application_paid(@payment, @txn)", connection, transaction);
            settle.Parameters.AddWithValue("payment", appRow.PaymentId.Value);
            settle.Parameters.AddWithValue("txn", reference ?? ("PAYOS-" + orderCode));
            await settle.ExecuteNonQueryAsync(ct);

            if (!alreadySucceeded)
            {
                await PaymentEvents.PublishSucceededAsync(connection, transaction, publisher, appRow.PaymentId.Value, ct);
            }

            await outbox.CommitAsync(ct);
            await connection.CloseAsync();

            var updated = await db.KioskApplications.AsNoTracking().SingleAsync(x => x.Id == id, ct);
            var (techName, kioskCode) = await ResolveNames(data, updated.AssignedTechnicianId, updated.AssignedKioskId, ct);
            return Results.Ok(MapApplication(updated, techName, kioskCode, "SUCCEEDED", protection));
        }).RequireAuthorization("KioskReconcile").WithTags("KioskOnboarding").Produces<KioskApplicationResponse>();

        // 6. Operations Manager: List applications (uses immutable snapshots)
        app.MapGet("/api/operations/kiosk-applications", async (
            string? status,
            int? page,
            int? limit,
            bool? includeRentalRequests,
            HttpContext http,
            FloraDbContext db,
            NpgsqlDataSource data,
            IDataProtectionProvider protection,
            CancellationToken ct) =>
        {
            var p = page.GetValueOrDefault(1);
            if (p < 1) p = 1;
            var l = Math.Clamp(limit.GetValueOrDefault(25), 1, 100);

            List<KioskApplication> paged;
            List<RentalRequestListItem>? rentalRequests = null;
            bool hasMore;
            if (includeRentalRequests == true)
            {
                if (!http.User.IsInRole("OPERATIONS_MANAGER")) return Results.Forbid();
                var queue = await ReadCombinedRentalQueue(db, Actor(http), status, p, l, ct);
                (paged, rentalRequests, hasMore) = queue;
            }
            else
            {
                var query = db.KioskApplications.AsNoTracking();
                if (http.User.IsInRole("OPERATIONS_MANAGER"))
                {
                    var ids = db.Database.SqlQuery<Guid>($"SELECT flow.area_applications({Actor(http)}) AS \"Value\"");
                    query = query.Where(a => ids.Contains(a.Id));
                }
                if (!string.IsNullOrWhiteSpace(status))
                    query = query.Where(x => x.Status == status);
                var rows = await query.OrderByDescending(x => x.CreatedAt).ThenByDescending(x => x.Id)
                    .Skip((p - 1) * l).Take(l + 1).ToListAsync(ct);
                hasMore = rows.Count > l;
                paged = rows.Take(l).ToList();
            }

            var techIds = paged.Where(x => x.AssignedTechnicianId.HasValue).Select(x => x.AssignedTechnicianId!.Value).Distinct().ToArray();
            var techNames = await StaffIdentityRead.Users(data, techIds, ct);

            var kioskIds = paged.Where(x => x.AssignedKioskId.HasValue).Select(x => x.AssignedKioskId!.Value).Distinct().ToArray();
            var kioskCodes = await ResolveKioskCodes(data, kioskIds, ct);

            var items = paged.Select(x => MapApplication(
                x,
                x.AssignedTechnicianId.HasValue ? techNames.GetValueOrDefault(x.AssignedTechnicianId.Value) : null,
                x.AssignedKioskId.HasValue ? kioskCodes.GetValueOrDefault(x.AssignedKioskId.Value) : null,
                null,
                protection
            )).ToList();

            return Results.Ok(new KioskApplicationPage(items, p, hasMore, rentalRequests));
        }).RequireAuthorization("OperationsManagerOrAdmin").WithTags("KioskOnboarding")
          .WithDescription("Operations Managers can pass includeRentalRequests=true to page through installation applications and unlinked WAITING, CANCELLED or REJECTED rental requests together.")
          .Produces<KioskApplicationPage>();

        // 7. Operations Manager: Get application detail
        app.MapGet("/api/operations/kiosk-applications/{id:guid}", async (
            Guid id,
            int? evidencePage,
            int? evidencePageSize,
            FloraDbContext db,
            NpgsqlDataSource data,
            IDataProtectionProvider protection,
            CancellationToken ct) =>
        {
            var appRow = await db.KioskApplications.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct);
            if (appRow is null) return Results.NotFound();

            var (techName, kioskCode) = await ResolveNames(data, appRow.AssignedTechnicianId, appRow.AssignedKioskId, ct);
            var payStatus = appRow.PaymentId.HasValue ? await ResolvePaymentStatus(data, appRow.PaymentId.Value, ct) : null;
            var mapped = MapApplication(appRow, techName, kioskCode, payStatus, protection);

            var paging = PageRequest.Create(evidencePage, evidencePageSize);
            var evidence = await ReadEvidencePhotos(data, id, paging, ct);
            return Results.Ok(new KioskApplicationDetailResponse(mapped, evidence.Items.ToList(), evidence.Page,
                evidence.PageSize, evidence.HasMore));
        }).RequireAuthorization("OperationsManagerOrAdmin").WithTags("KioskOnboarding").Produces<KioskApplicationDetailResponse>();

        // 8. Operations Manager: Confirm application contact (atomic SQL flow)
        app.MapPost("/api/operations/kiosk-applications/{id:guid}/confirm", async (
            Guid id,
            ConfirmKioskApplicationRequest input,
            HttpContext http,
            FloraDbContext db,
            NpgsqlDataSource data,
            IDataProtectionProvider protection,
            CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(input.Note) || input.Note.Trim().Length < 5)
                return Results.Problem(statusCode: 400, detail: "Ghi chú xác nhận liên hệ tối thiểu 5 ký tự.");

            var actor = Actor(http);
            await using var command = data.CreateCommand("SELECT flow.kiosk_application_confirm(@id, @actor, @note)");
            command.Parameters.AddWithValue("id", id);
            command.Parameters.AddWithValue("actor", actor);
            command.Parameters.AddWithValue("note", input.Note.Trim());

            try
            {
                await command.ExecuteScalarAsync(ct);
            }
            catch (PostgresException ex) when (ex.SqlState is "P0001" or "22023" or "42501")
            {
                return Results.Problem(statusCode: ex.SqlState == "42501" ? 403 : ex.SqlState == "22023" ? 400 : 409, detail: ex.MessageText);
            }

            var updated = await db.KioskApplications.AsNoTracking().SingleAsync(x => x.Id == id, ct);
            var status = updated.PaymentId.HasValue ? await ResolvePaymentStatus(data, updated.PaymentId.Value, ct) : null;
            return Results.Ok(MapApplication(updated, null, null, status, protection));
        }).RequireAuthorization("OperationsManager").WithTags("KioskOnboarding").Produces<KioskApplicationResponse>();

        // 9. Operations Manager: Schedule technician and assign kiosk (atomic SQL flow)
        app.MapPost("/api/operations/kiosk-applications/{id:guid}/schedule", async (
            Guid id,
            ScheduleKioskApplicationRequest input,
            HttpContext http,
            FloraDbContext db,
            NpgsqlDataSource data,
            IDataProtectionProvider protection,
            CancellationToken ct) =>
        {
            var actor = Actor(http);
            var assigned = await StaffTaskAccess.ManagerKiosks(data, actor, ct);
            if (!assigned.Contains(input.KioskId) ||
                !await AreaAccess.CanAssignAsync(data, actor, input.TechnicianId, ct, kiosk: input.KioskId))
                return Results.Forbid();
            var currentApplication = await db.KioskApplications.AsNoTracking()
                .SingleOrDefaultAsync(x => x.Id == id, ct);
            if (currentApplication is null) return Results.NotFound();
            if (currentApplication.AssignedKioskId.HasValue && currentApplication.AssignedKioskId.Value != input.KioskId)
                return Results.Problem(statusCode: 409, detail: "Hồ sơ này đã giữ một kiosk khác; hãy tải lại hồ sơ trước khi xếp lịch.");
            var timeWindow = input.TimeWindow?.Trim() ?? string.Empty;
            var match = TimeWindowRegex().Match(timeWindow);
            if (!match.Success)
                return Results.Problem(statusCode: 400, detail: "Giờ bắt đầu phải có định dạng HH:mm.");

            var end = match.Groups["end"];
            if (end.Success && string.CompareOrdinal(match.Groups["start"].Value, end.Value) >= 0)
                return Results.Problem(statusCode: 400, detail: "Khung giờ không hợp lệ (giờ kết thúc phải sau giờ bắt đầu).");

            await using var command = data.CreateCommand("SELECT flow.kiosk_application_schedule(@id, @actor, @tech, @kiosk, @date, @window)");
            command.Parameters.AddWithValue("id", id);
            command.Parameters.AddWithValue("actor", actor);
            command.Parameters.AddWithValue("tech", input.TechnicianId);
            command.Parameters.AddWithValue("kiosk", input.KioskId);
            command.Parameters.AddWithValue("date", input.ScheduledDate);
            command.Parameters.AddWithValue("window", timeWindow);

            try
            {
                await command.ExecuteScalarAsync(ct);
            }
            catch (PostgresException ex) when (ex.SqlState == "22023")
            {
                return Results.Problem(statusCode: 400, detail: ex.MessageText);
            }
            catch (PostgresException ex) when (ex.SqlState == "P0001")
            {
                return Results.Problem(statusCode: 409, detail: ex.MessageText);
            }

            var updated = await db.KioskApplications.AsNoTracking().SingleAsync(x => x.Id == id, ct);
            var (techName, kioskCode) = await ResolveNames(data, updated.AssignedTechnicianId, updated.AssignedKioskId, ct);
            return Results.Ok(MapApplication(updated, techName, kioskCode, "SUCCEEDED", protection));
        }).RequireAuthorization("OperationsManager").WithTags("KioskOnboarding").Produces<KioskApplicationResponse>();

        // 10. Operations Manager: Require rework (atomic SQL flow)
        app.MapPost("/api/operations/kiosk-applications/{id:guid}/rework", async (
            Guid id,
            ReworkKioskApplicationRequest input,
            HttpContext http,
            FloraDbContext db,
            NpgsqlDataSource data,
            IDataProtectionProvider protection,
            CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(input.Reason) || input.Reason.Trim().Length < 5)
                return Results.Problem(statusCode: 400, detail: "Lý do yêu cầu làm lại tối thiểu 5 ký tự.");

            var actor = Actor(http);
            await using var command = data.CreateCommand("SELECT flow.kiosk_application_rework(@id, @actor, @reason)");
            command.Parameters.AddWithValue("id", id);
            command.Parameters.AddWithValue("actor", actor);
            command.Parameters.AddWithValue("reason", input.Reason.Trim());

            try
            {
                await command.ExecuteScalarAsync(ct);
            }
            catch (PostgresException ex) when (ex.SqlState == "P0001")
            {
                return Results.Problem(statusCode: 409, detail: ex.MessageText);
            }

            var updated = await db.KioskApplications.AsNoTracking().SingleAsync(x => x.Id == id, ct);
            var (techName, kioskCode) = await ResolveNames(data, updated.AssignedTechnicianId, updated.AssignedKioskId, ct);
            return Results.Ok(MapApplication(updated, techName, kioskCode, "SUCCEEDED", protection));
        }).RequireAuthorization("OperationsManager").WithTags("KioskOnboarding").Produces<KioskApplicationResponse>();

        // 11. Operations Manager: Complete handover (atomic SQL flow)
        app.MapPost("/api/operations/kiosk-applications/{id:guid}/handover", async (
            Guid id,
            HttpContext http,
            FloraDbContext db,
            NpgsqlDataSource data,
            IDataProtectionProvider protection,
            CancellationToken ct) =>
        {
            var actor = Actor(http);
            await using var command = data.CreateCommand("SELECT flow.kiosk_application_handover(@id, @manager)");
            command.Parameters.AddWithValue("id", id);
            command.Parameters.AddWithValue("manager", actor);

            try
            {
                await command.ExecuteScalarAsync(ct);
            }
            catch (PostgresException ex) when (ex.SqlState == "P0001")
            {
                return Results.Problem(statusCode: 409, detail: ex.MessageText);
            }

            var updated = await db.KioskApplications.AsNoTracking().SingleAsync(x => x.Id == id, ct);
            var (techName, kioskCode) = await ResolveNames(data, updated.AssignedTechnicianId, updated.AssignedKioskId, ct);
            return Results.Ok(MapApplication(updated, techName, kioskCode, "SUCCEEDED", protection));
        }).RequireAuthorization("OperationsManager").WithTags("KioskOnboarding").Produces<KioskApplicationResponse>();

        // 12. Operations Manager: Reject application (atomic SQL flow)
        app.MapPost("/api/operations/kiosk-applications/{id:guid}/reject", async (
            Guid id,
            RejectKioskApplicationRequest input,
            HttpContext http,
            FloraDbContext db,
            NpgsqlDataSource data,
            IDataProtectionProvider protection,
            CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(input.Reason) || input.Reason.Trim().Length < 5)
                return Results.Problem(statusCode: 400, detail: "Lý do từ chối tối thiểu 5 ký tự.");

            var actor = Actor(http);
            await using var command = data.CreateCommand("SELECT flow.kiosk_application_reject(@id, @actor, @reason)");
            command.Parameters.AddWithValue("id", id);
            command.Parameters.AddWithValue("actor", actor);
            command.Parameters.AddWithValue("reason", input.Reason.Trim());

            try
            {
                await command.ExecuteScalarAsync(ct);
            }
            catch (PostgresException ex) when (ex.SqlState == "P0001")
            {
                return Results.Problem(statusCode: 409, detail: ex.MessageText);
            }

            var updated = await db.KioskApplications.AsNoTracking().SingleAsync(x => x.Id == id, ct);
            return Results.Ok(MapApplication(updated, null, null, null, protection));
        }).RequireAuthorization("OperationsManager").WithTags("KioskOnboarding").Produces<KioskApplicationResponse>();

        // 13. Operations Manager: Platform failure remediation (atomic SQL flow)
        app.MapPost("/api/operations/kiosk-applications/{id:guid}/platform-failure", async (
            Guid id,
            PlatformFailureRequest input,
            HttpContext http,
            FloraDbContext db,
            NpgsqlDataSource data,
            IDataProtectionProvider protection,
            CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(input.Reason) || input.Reason.Trim().Length < 5)
                return Results.Problem(statusCode: 400, detail: "Lý do sự cố tối thiểu 5 ký tự.");

            var actor = Actor(http);
            await using var command = data.CreateCommand("SELECT flow.kiosk_application_platform_failure(@id, @actor, @reason)");
            command.Parameters.AddWithValue("id", id);
            command.Parameters.AddWithValue("actor", actor);
            command.Parameters.AddWithValue("reason", input.Reason.Trim());

            try
            {
                await command.ExecuteScalarAsync(ct);
            }
            catch (PostgresException ex) when (ex.SqlState == "P0001")
            {
                return Results.Problem(statusCode: 409, detail: ex.MessageText);
            }

            var updated = await db.KioskApplications.AsNoTracking().SingleAsync(x => x.Id == id, ct);
            return Results.Ok(MapApplication(updated, null, null, null, protection));
        }).RequireAuthorization("OperationsManager").WithTags("KioskOnboarding").Produces<KioskApplicationResponse>();

        app.MapGet("/api/operations/kiosks/rental-inventory", async (
            HttpContext http, NpgsqlDataSource data,
            int? page,
            int? pageSize,
            FloraDbContext db,
            CancellationToken ct,
            bool includeArchived = false) =>
        {
            var paging = PageRequest.Create(page, pageSize);
            var reservedIds = db.KioskApplications.AsNoTracking()
                .Where(a => a.AssignedKioskId.HasValue &&
                    (a.Status == "AWAITING_PAYMENT" || a.Status == "PAID_REVIEW" || a.Status == "CONFIRMED" ||
                     a.Status == "SCHEDULED" || a.Status == "INSTALLING" || a.Status == "AWAITING_HANDOVER" || a.Status == "REFUND_PENDING"))
                .Select(a => a.AssignedKioskId!.Value);
            var activeRentalIds = db.KioskApplications.AsNoTracking()
                .Where(a => a.AssignedKioskId.HasValue && a.Status == "ACTIVE")
                .Select(a => a.AssignedKioskId!.Value);
            var managed = await StaffTaskAccess.ManagerKiosks(data, Actor(http), ct);
            var inventory = await db.Kiosks.AsNoTracking().Where(k => managed.Contains(k.Id)).Where(k => includeArchived || k.Status != "DISABLED")
                .OrderByDescending(k => k.CreatedAt).ThenByDescending(k => k.Id)
                .Skip(paging.Offset).Take(paging.PageSize + 1)
                .Select(k => new
                {
                    k.Id, k.Code, k.Name, k.Address, k.Region, k.Status, k.SellerId, k.RentalTypeId, k.AnnualRentalPrice,
                    k.Latitude, k.Longitude,
                    ShopName = db.Sellers.Where(s => s.Id == k.SellerId).Select(s => s.ShopName).FirstOrDefault(),
                    TotalSlots = k.Slots.Count,
                    WalkInSlots = k.Slots.Count(s => s.Zone == "WALK_IN"),
                    PreorderSlots = k.Slots.Count(s => s.Zone == "PREORDER"),
                    HasUnavailableSlot = k.Slots.Any(s => s.Status != "FREE" || s.CurrentSellerId.HasValue ||
                        s.BouquetId.HasValue || s.HoldUntil.HasValue || s.HoldOrderId.HasValue ||
                        (s.SlotAssignment != null && s.SlotAssignment.Status == "ACTIVE")),
                    IsReserved = reservedIds.Contains(k.Id),
                    HasActiveRental = activeRentalIds.Contains(k.Id)
                }).ToListAsync(ct);
            var hasMore = inventory.Count > paging.PageSize;
            var items = inventory.Take(paging.PageSize).Select(k =>
            {
                var archived = k.Status == "DISABLED";
                var canManageOffer = k.RentalTypeId == null && !archived && k.SellerId == null &&
                    !k.IsReserved && !k.HasActiveRental && !k.HasUnavailableSlot;
                var rentalStatus = archived ? "ARCHIVED" : k.SellerId.HasValue ? "RENTED"
                    : k.IsReserved ? "RESERVED" : "UNRENTED";
                return new ManagerKioskRentalInventoryResponse(
                    k.Id, k.Code, k.Name, k.Address, k.Region, k.Status, k.TotalSlots, k.WalkInSlots, k.PreorderSlots,
                    k.AnnualRentalPrice, canManageOffer && k.Status != "MAINTENANCE" && k.AnnualRentalPrice > 0 && k.TotalSlots > 0,
                    k.Latitude, k.Longitude, canManageOffer && k.TotalSlots is >= 1 and <= 50, rentalStatus, k.ShopName);
            }).ToList();
            return Results.Ok(new PagedListResponse<ManagerKioskRentalInventoryResponse>(items, paging.Page, paging.PageSize, hasMore));
        }).RequireAuthorization("OperationsManager").WithTags("KioskOnboarding")
          .WithSummary("Operations Manager xem danh sách kiosk, layout, giá thuê và khả năng cho thuê")
          .Produces<PagedListResponse<ManagerKioskRentalInventoryResponse>>(200);

        // Customers and existing Sellers can choose a pre-created rental offer.
        app.MapGet("/api/kiosk-rental-inventory", async (
            int? page,
            int? pageSize,
            HttpContext http,
            FloraDbContext db,
            CancellationToken ct) =>
        {
            var role = http.User.FindFirstValue("role");
            if (role is not ("CUSTOMER" or "SELLER" or "OPERATIONS_MANAGER" or "ADMIN")) return Results.Forbid();
            http.Response.Headers.CacheControl = "no-store";

            var paging = PageRequest.Create(page, pageSize);
            if (await db.Database.SqlQuery<bool>($"SELECT EXISTS(SELECT FROM kiosk_ops.management_areas) AS \"Value\"").SingleAsync(ct))
                return Results.Ok(paging.CreateResponse(new List<KioskRentalOfferResponse>()));
            var offers = await KioskRentalInventory.AvailableOffers(db)
                .OrderBy(x => x.Code).ThenBy(x => x.Id)
                .Skip(paging.Offset).Take(paging.PageSize + 1).ToListAsync(ct);
            return Results.Ok(paging.CreateResponse(offers));
        }).RequireAuthorization().WithTags("KioskOnboarding")
          .WithSummary("Xem kiosk Manager đã cấu hình và đang mở cho thuê")
          .Produces<PagedListResponse<KioskRentalOfferResponse>>(200).Produces(403);

        // 14. Operations Manager: List eligible kiosks for an application
        app.MapGet("/api/operations/eligible-kiosks", async (
            HttpContext http, NpgsqlDataSource data,
            Guid? applicationId,
            int? page,
            int? pageSize,
            FloraDbContext db,
            CancellationToken ct) =>
        {
            var paging = PageRequest.Create(page, pageSize);
            int? requiredTotal = null;
            int? requiredWalk = null, requiredPre = null;
            Guid? requiredKioskId = null;
            if (applicationId.HasValue)
            {
                var application = await db.KioskApplications.AsNoTracking().SingleOrDefaultAsync(x => x.Id == applicationId.Value, ct);
                if (application is null) return Results.NotFound();
                requiredTotal = application.TotalSlots;
                if (application.PricingMode == "KIOSK_FIXED")
                {
                    if (!application.AssignedKioskId.HasValue)
                        return Results.Problem(statusCode: 409, detail: "Hồ sơ thuê trọn tủ chưa có kiosk đã giữ chỗ.");
                    requiredKioskId = application.AssignedKioskId;
                }
                if (application.PricingMode == "SLOT_PRICING")
                {
                    requiredWalk = application.WalkInSlots;
                    requiredPre = application.PreorderSlots;
                }
            }

            var reservedKioskIds = db.KioskApplications.AsNoTracking()
                .Where(x => (x.Status == "SCHEDULED" || x.Status == "INSTALLING" || x.Status == "AWAITING_HANDOVER" || x.Status == "ACTIVE") && x.AssignedKioskId.HasValue && x.Id != applicationId)
                .Select(x => x.AssignedKioskId!.Value);

            var managed = await StaffTaskAccess.ManagerKiosks(data, Actor(http), ct);
            var query = db.Kiosks.AsNoTracking().Where(k => managed.Contains(k.Id))
                .Where(x => x.SellerId == null && x.Status != "DISABLED" && x.Status != "MAINTENANCE" && !reservedKioskIds.Contains(x.Id))
                .Where(x => x.RequestedApplicationId == null || x.RequestedApplicationId == applicationId)
                .Select(x => new
                {
                    x.Id,
                    x.Code,
                    x.Name,
                    x.Status,
                    SlotCount = x.Slots.Count,
                    WalkInSlots = x.Slots.Count(s => s.Zone == "WALK_IN"),
                    PreorderSlots = x.Slots.Count(s => s.Zone == "PREORDER"),
                    UnclassifiedSlots = x.Slots.Count(s => s.Zone == null),
                    HasUnavailableSlot = x.Slots.Any(s => s.CurrentSellerId.HasValue || s.Status != "FREE" || s.BouquetId.HasValue || s.HoldUntil.HasValue || s.HoldOrderId.HasValue)
                }).Where(x => !x.HasUnavailableSlot);

            if (requiredKioskId.HasValue)
                query = query.Where(x => x.Id == requiredKioskId.Value);
            if (requiredTotal.HasValue)
                query = query.Where(x => x.SlotCount == requiredTotal.Value);
            if (requiredWalk.HasValue)
                query = query.Where(x => x.WalkInSlots == requiredWalk && x.PreorderSlots == requiredPre && x.UnclassifiedSlots == 0);

            var rows = await query.OrderBy(x => x.Code).ThenBy(x => x.Id).Skip(paging.Offset).Take(paging.PageSize + 1).ToListAsync(ct);
            var items = rows.Take(paging.PageSize).Select(x => new EligibleKioskResponse(x.Id, x.Code, x.Name, x.SlotCount, x.Status,
                x.WalkInSlots, x.PreorderSlots, x.UnclassifiedSlots)).ToList();
            return Results.Ok(new PagedListResponse<EligibleKioskResponse>(items, paging.Page, paging.PageSize, rows.Count > paging.PageSize));
        }).RequireAuthorization("OperationsManager").WithTags("KioskOnboarding").Produces<PagedListResponse<EligibleKioskResponse>>();

        // 15. Operations Manager: Create a rental kiosk offer, or enroll for a legacy application.
        app.MapPost("/api/operations/kiosks/enroll", async (
            EnrollKioskRequest input,
            HttpContext http,
            NpgsqlDataSource data,
            FloraDbContext db,
            Esp32ProvisioningStore provisioning,
            IDataProtectionProvider protection,
            CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            var actor = Actor(http);
            if (string.IsNullOrWhiteSpace(input.Code) || input.Code.Trim().Length is < 2 or > 50)
                return Results.Problem(statusCode: 400, detail: "Mã kiosk từ 2 đến 50 ký tự.");
            if (string.IsNullOrWhiteSpace(input.Name) || input.Name.Trim().Length is < 2 or > 120)
                return Results.Problem(statusCode: 400, detail: "Tên kiosk từ 2 đến 120 ký tự.");
            if (string.IsNullOrWhiteSpace(input.HardwareId) || input.HardwareId.Trim().Length < 2)
                return Results.Problem(statusCode: 400, detail: "HardwareId không được để trống.");
            var hardware = input.HardwareId.Trim();
            var mqttClient = input.MqttClientId?.Trim();
            if (provisioning.Enabled)
            {
                if (!DeviceProtocol.ValidHardwareId(hardware))
                    return Results.Problem(statusCode: 400, detail: "HardwareId chỉ gồm chữ, số, dấu gạch ngang hoặc gạch dưới, dài 2–64 ký tự.");
                var firmwareClient = "esp32-" + hardware;
                if (!string.IsNullOrEmpty(mqttClient) && mqttClient != firmwareClient)
                    return Results.Problem(statusCode: 400, detail: "MQTT client ID phải là esp32-<HardwareId>; có thể bỏ trống để hệ thống tự điền.");
                mqttClient = firmwareClient;
            }
            if (!input.ApplicationId.HasValue && await db.Database.SqlQuery<bool>($"SELECT EXISTS(SELECT FROM kiosk_ops.management_areas) AS \"Value\"").SingleAsync(ct))
                return Results.Problem(statusCode: 409, detail: "Hãy chọn loại tủ và kho khu vực để nhập kho.");
            if (input.ApplicationId is Guid legacyId)
            {
                await using var scope = data.CreateCommand("SELECT @id IN (SELECT * FROM flow.area_applications(@actor))");
                scope.Parameters.AddWithValue("actor", actor);
                scope.Parameters.AddWithValue("id", legacyId);
                if (await scope.ExecuteScalarAsync(ct) is not true) return Results.Forbid();
            }
            var application = input.ApplicationId.HasValue
                ? await db.KioskApplications.AsNoTracking().SingleOrDefaultAsync(x => x.Id == input.ApplicationId.Value, ct)
                : null;
            if (input.ApplicationId.HasValue && application is null) return Results.NotFound();
            if (application is not null && input.SlotCount.HasValue && input.SlotCount != application.TotalSlots)
                return Results.Problem(statusCode: 400, detail: "Tổng số ô phải khớp hồ sơ thuê.");
            if (application is null)
            {
                if (!ValidSlotDemand(input.WalkInSlots, input.PreorderSlots))
                    return Results.Problem(statusCode: 400, detail: "Số ô Walk-in và Pre-order phải không âm, tổng từ 1 đến 50.");
                if (input.AnnualRentalPrice is null or <= 0 or > 9_007_199_254_740_991)
                    return Results.Problem(statusCode: 400, detail: "Giá thuê năm do Manager đặt phải là số nguyên dương hợp lệ.");
                if (string.IsNullOrWhiteSpace(input.Address) || input.Address.Trim().Length > 200 || input.Address.Any(char.IsControl))
                    return Results.Problem(statusCode: 400, detail: "Địa chỉ kiosk tối đa 200 ký tự.");
                if (!input.Latitude.HasValue || !input.Longitude.HasValue || input.Latitude.Value is < -90 or > 90
                    || input.Longitude.Value is < -180 or > 180 || double.IsNaN(input.Latitude.Value)
                    || double.IsNaN(input.Longitude.Value) || double.IsInfinity(input.Latitude.Value) || double.IsInfinity(input.Longitude.Value))
                    return Results.Problem(statusCode: 400, detail: "Vui lòng cung cấp tọa độ kiosk hợp lệ.");
            }

            var rawApiKey = KioskConnectionKeys.Generate();
            var keyHash = KioskConnectionKeys.Hash(rawApiKey);

            await using var connection = await data.OpenConnectionAsync(ct);
            await using var transaction = await connection.BeginTransactionAsync(ct);
            await using var command = application is null
                ? new NpgsqlCommand("SELECT flow.enroll_manager_rental_kiosk(@code,@name,@hw,@mqtt,@region,@address,@lat,@lon,@walk,@pre,@price,@keyHash,@actor)", connection, transaction)
                : new NpgsqlCommand("SELECT flow.enroll_requested_kiosk(@application, @code, @name, @hw, @mqtt, @region, @keyHash, @actor)", connection, transaction);
            command.Parameters.AddWithValue("code", input.Code.Trim());
            command.Parameters.AddWithValue("name", input.Name.Trim());
            command.Parameters.AddWithValue("hw", hardware);
            command.Parameters.AddWithValue("mqtt", (object?)mqttClient ?? DBNull.Value);
            command.Parameters.AddWithValue("region", (object?)input.Region?.Trim() ?? "HCM");
            if (application is null)
            {
                command.Parameters.AddWithValue("address", input.Address!.Trim());
                command.Parameters.AddWithValue("lat", input.Latitude!.Value);
                command.Parameters.AddWithValue("lon", input.Longitude!.Value);
                command.Parameters.AddWithValue("walk", input.WalkInSlots!.Value);
                command.Parameters.AddWithValue("pre", input.PreorderSlots!.Value);
                command.Parameters.AddWithValue("price", input.AnnualRentalPrice!.Value);
            }
            else
            {
                command.Parameters.AddWithValue("application", application.Id);
            }
            command.Parameters.AddWithValue("keyHash", keyHash);
            command.Parameters.AddWithValue("actor", actor);

            Guid kioskId;
            try
            {
                kioskId = (Guid)(await command.ExecuteScalarAsync(ct))!;
                await using var assignment = new NpgsqlCommand("""
                    UPDATE kiosk_ops.kiosks SET area_id=(SELECT legacy_area_id FROM kiosk_ops.kiosk_applications WHERE id=@legacy)
                    WHERE id=@kiosk AND @legacy IS NOT NULL;
                    INSERT INTO kiosk_ops.manager_kiosks(manager_id,kiosk_id) VALUES(@actor,@kiosk);
                    SELECT flow.audit(@actor,'KIOSK_MANAGER_AUTO_ASSIGNED','kiosks',@kiosk,'{}'::jsonb);
                    """, connection, transaction);
                assignment.Parameters.AddWithValue("legacy", NpgsqlTypes.NpgsqlDbType.Uuid, (object?)input.ApplicationId ?? DBNull.Value);
                assignment.Parameters.AddWithValue("actor", actor);
                assignment.Parameters.AddWithValue("kiosk", kioskId);
                await assignment.ExecuteNonQueryAsync(ct);
                await KioskConnectionKeys.StoreAsync(connection, transaction, protection, kioskId, rawApiKey, ct);
                if (provisioning.Enabled)
                    await provisioning.EnqueueAsync(connection, transaction, kioskId, actor, ct);
                await transaction.CommitAsync(ct);
            }
            catch (PostgresException ex) when (ex.SqlState == "23505")
            {
                return Results.Problem(statusCode: 409, detail: "Mã kiosk hoặc hardware ID đã tồn tại.");
            }
            catch (PostgresException ex) when (ex.SqlState is "P0001" or "22023" or "42501")
            {
                return Results.Problem(statusCode: ex.SqlState == "42501" ? 403 : 409, detail: ex.MessageText);
            }

            var slotCount = application?.TotalSlots ?? input.WalkInSlots!.Value + input.PreorderSlots!.Value;
            var walkIn = application?.WalkInSlots ?? input.WalkInSlots!.Value;
            var preorder = application?.PreorderSlots ?? input.PreorderSlots!.Value;
            return Results.Created($"/api/kiosks/{kioskId}", new EnrollKioskResponse(kioskId, input.Code.Trim(), input.Name.Trim(),
                slotCount, "OFFLINE", rawApiKey, walkIn, preorder, application?.Id,
                provisioning.Enabled ? new Esp32ProvisioningStatus("PENDING", null, 0, null) : null,
                application?.AnnualFee ?? input.AnnualRentalPrice));
        }).RequireAuthorization("OperationsManager").WithTags("KioskOnboarding").Produces<EnrollKioskResponse>(201)
          .WithDescription("Manager tạo kiosk mở cho thuê bằng address, coordinates, walkInSlots, preorderSlots và annualRentalPrice; giá là giá tổng năm riêng cho kiosk. Có thể tiếp tục enroll theo applicationId trong luồng cũ. Manager tạo tủ được tự gán quyền xem cấu hình ESP32. Kiosk được tạo OFFLINE. Phản hồi no-store chứa khóa màn hình kiosk, có thể xem lại qua endpoint kiểm tra phân công hiện tại.");

        // Operations Manager: update an unassigned rental kiosk offer. Physical identities stay immutable.
        app.MapPut("/api/operations/kiosks/{id:guid}", async (
            Guid id,
            UpdateManagerKioskRequest input,
            HttpContext http,
            NpgsqlDataSource data,
            FloraDbContext db,
            CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(input.Name) || input.Name.Trim().Length is < 2 or > 120 || input.Name.Any(char.IsControl) ||
                string.IsNullOrWhiteSpace(input.Address) || input.Address.Trim().Length > 200 || input.Address.Any(char.IsControl) ||
                string.IsNullOrWhiteSpace(input.Region) || input.Region.Trim().Length > 50 || input.Region.Any(char.IsControl))
                return Results.Problem(statusCode: 400, detail: "Tên, địa chỉ hoặc khu vực kiosk không hợp lệ.");
            if (double.IsNaN(input.Latitude) || double.IsInfinity(input.Latitude) || input.Latitude is < -90 or > 90 ||
                double.IsNaN(input.Longitude) || double.IsInfinity(input.Longitude) || input.Longitude is < -180 or > 180)
                return Results.Problem(statusCode: 400, detail: "Tọa độ kiosk không hợp lệ.");
            if (!ValidSlotDemand(input.WalkInSlots, input.PreorderSlots))
                return Results.Problem(statusCode: 400, detail: "Số ô Walk-in và Pre-order phải không âm, tổng từ 1 đến 50.");
            if (input.AnnualRentalPrice is <= 0 or > 9_007_199_254_740_991)
                return Results.Problem(statusCode: 400, detail: "Giá thuê năm phải là số nguyên dương hợp lệ.");

            await using var typed = data.CreateCommand("SELECT rental_type_id IS NOT NULL OR area_id IS NOT NULL FROM kiosk_ops.kiosks WHERE id=@id");
            typed.Parameters.AddWithValue("id", id);
            if (await typed.ExecuteScalarAsync(ct) is true)
                return Results.Problem(statusCode: 409, detail: "Vui lòng chỉnh sửa trong mục Loại tủ.");
            await using var command = data.CreateCommand("SELECT flow.update_manager_rental_kiosk(@id,@name,@address,@region,@lat,@lon,@walk,@pre,@price,@actor)");
            command.Parameters.AddWithValue("id", id);
            command.Parameters.AddWithValue("name", input.Name.Trim());
            command.Parameters.AddWithValue("address", input.Address.Trim());
            command.Parameters.AddWithValue("region", input.Region.Trim());
            command.Parameters.AddWithValue("lat", input.Latitude);
            command.Parameters.AddWithValue("lon", input.Longitude);
            command.Parameters.AddWithValue("walk", input.WalkInSlots);
            command.Parameters.AddWithValue("pre", input.PreorderSlots);
            command.Parameters.AddWithValue("price", input.AnnualRentalPrice);
            command.Parameters.AddWithValue("actor", Actor(http));
            try
            {
                await command.ExecuteScalarAsync(ct);
            }
            catch (PostgresException ex) when (ex.SqlState is "P0001" or "22023" or "42501" or "P0002" or "23505")
            {
                var status = ex.SqlState switch
                {
                    "42501" => 403,
                    "P0002" => 404,
                    "22023" => 400,
                    _ => 409
                };
                return Results.Problem(statusCode: status, detail: ex.MessageText);
            }

            var updated = await db.Kiosks.IgnoreQueryFilters().AsNoTracking()
                .Where(k => k.Id == id)
                .Select(k => new UpdateManagerKioskResponse(k.Id, k.Code, k.Name, k.Address, k.Region, k.Status,
                    k.Slots.Count, k.Slots.Count(s => s.Zone == "WALK_IN"), k.Slots.Count(s => s.Zone == "PREORDER"),
                    k.AnnualRentalPrice ?? 0, k.Latitude, k.Longitude, k.UpdatedAt))
                .SingleOrDefaultAsync(ct);
            return updated is null ? Results.NotFound() : Results.Ok(updated);
        }).RequireAuthorization("OperationsManager").WithTags("KioskOnboarding")
          .WithSummary("Manager cập nhật thông tin, giá thuê và layout kiosk chưa được thuê")
          .WithDescription("Không đổi code, Hardware ID hoặc MQTT Client ID. Tổng số ô được suy ra bằng Walk-in + Pre-order; chỉ được giữ nguyên hoặc tăng tối đa 50 ô, không giảm. Kiosk phải chưa có Seller, chưa bị giữ chỗ và tất cả ô hiện có đều trống. Ô mới được cấp relay channel kế tiếp; phải cấu hình và kiểm tra phần cứng/firmware trước khi đưa kiosk vào vận hành.")
          .Produces<UpdateManagerKioskResponse>(200).ProducesProblem(400).ProducesProblem(403).ProducesProblem(404).ProducesProblem(409);

        // Operations Manager: archive an offline kiosk after its rental, stock and pending work have ended.
        app.MapDelete("/api/operations/kiosks/{id:guid}", async (
            Guid id,
            HttpContext http,
            NpgsqlDataSource data,
            IMqttDeviceProvisioner mqttProvisioner,
            IServiceProvider services,
            CancellationToken ct) =>
        {
            await using var connection = await data.OpenConnectionAsync(ct);
            await using var transaction = await connection.BeginTransactionAsync(ct);
            await using var command = new NpgsqlCommand("SELECT flow.archive_kiosk(@id, @actor)", connection, transaction);
            command.Parameters.AddWithValue("id", id);
            command.Parameters.AddWithValue("actor", Actor(http));

            try
            {
                // Serialize against retries/creation. NOWAIT on the job prevents a lock cycle
                // against a worker claiming that job while it resolves the kiosk identity.
                await using (var kioskLock = new NpgsqlCommand("SELECT id FROM kiosk_ops.kiosks WHERE id=@id FOR UPDATE", connection, transaction))
                {
                    kioskLock.Parameters.AddWithValue("id", id);
                    await kioskLock.ExecuteScalarAsync(ct);
                }
                string? provisionedHardware = null;
                await using (var job = new NpgsqlCommand("SELECT hardware_id,state FROM kiosk_ops.esp32_provisioning_jobs WHERE kiosk_id=@id FOR UPDATE NOWAIT", connection, transaction))
                {
                    job.Parameters.AddWithValue("id", id);
                    await using var reader = await job.ExecuteReaderAsync(ct);
                    if (await reader.ReadAsync(ct))
                    {
                        if (reader.GetString(1) == "PROVISIONING")
                            return Results.Problem(statusCode: 409, detail: "Thiết bị đang được cấp cấu hình. Hãy chờ hoàn tất rồi thử lưu trữ lại.");
                        provisionedHardware = reader.GetString(0);
                    }
                }
                var archived = (bool)(await command.ExecuteScalarAsync(ct))!;
                if (archived && provisionedHardware is not null)
                    await mqttProvisioner.DisableAsync(id, provisionedHardware, ct);
                await transaction.CommitAsync(ct);
                if (archived && provisionedHardware is not null)
                    services.GetService<DeviceKeyRing>()?.RemoveDynamic(provisionedHardware);
                return archived
                    ? Results.NoContent()
                    : Results.NotFound(new ProblemDetails { Title = "Không tìm thấy", Detail = "Kiosk không tồn tại." });
            }
            catch (PostgresException ex) when (ex.SqlState == "P0001")
            {
                return Results.Problem(
                    statusCode: 409,
                    title: "Kiosk chưa đủ điều kiện lưu trữ",
                    detail: ex.MessageText switch
                    {
                        "KIOSK_ARCHIVE_MUST_BE_OFFLINE" => "Chỉ lưu trữ được kiosk đang OFFLINE.",
                        "KIOSK_ARCHIVE_SELLER_STILL_ASSIGNED" => "Kiosk vẫn còn Seller hoặc ô đang được gán. Hãy hoàn tất chấm dứt hợp đồng trước.",
                        "KIOSK_ARCHIVE_SLOTS_NOT_EMPTY" => "Kiosk còn hoa, đơn giữ hoặc ô đang cần xử lý. Hãy làm trống và giải phóng tất cả ô trước.",
                        "KIOSK_ARCHIVE_LEASE_STILL_ACTIVE" => "Kiosk còn kỳ thuê đang hoạt động hoặc chờ thanh toán.",
                        "KIOSK_ARCHIVE_PENDING_PAYMENT" => "Kiosk còn khoản thanh toán thuê đang chờ xử lý.",
                        "KIOSK_ARCHIVE_ONBOARDING_IN_PROGRESS" => "Kiosk còn hồ sơ đăng ký hoặc lắp đặt đang xử lý.",
                        "KIOSK_ARCHIVE_TERMINATION_IN_PROGRESS" => "Yêu cầu chấm dứt hợp đồng của kiosk chưa hoàn tất.",
                        "KIOSK_ARCHIVE_ACCESSORY_STOCK_REMAINS" => "Kiosk vẫn còn phụ kiện trong kho.",
                        "KIOSK_ARCHIVE_PENDING_WORK" => "Kiosk còn sự cố hoặc công việc nhân viên chưa hoàn tất.",
                        "KIOSK_ARCHIVE_PENDING_ORDER" => "Kiosk còn đơn hàng, đơn đặt trước hoặc thanh toán đang chờ.",
                        "KIOSK_ARCHIVE_DEVICE_COMMAND_PENDING" => "Kiosk còn lệnh mở cửa đang xử lý.",
                        _ => "Hãy xử lý các hợp đồng, hàng tồn, đơn hàng và công việc chưa hoàn tất rồi thử lại."
                    });
            }
            catch (PostgresException ex) when (ex.SqlState == "42501")
            {
                return Results.Problem(statusCode: 403, title: "Không có quyền lưu trữ kiosk",
                    detail: "Chỉ Operations Manager đang hoạt động mới được lưu trữ kiosk.");
            }
            catch (PostgresException ex) when (ex.SqlState is "55P03" or "40P01")
            {
                return Results.Problem(statusCode: 409, detail: "Kiosk đang được xử lý. Hãy tải lại rồi thử lưu trữ lại.");
            }
            catch (Esp32ProvisioningException ex)
            {
                return Results.Problem(statusCode: 409, title: "Chưa thu hồi được tài khoản MQTT của kiosk",
                    extensions: new Dictionary<string, object?> { ["code"] = ex.Code });
            }
        })
        .RequireAuthorization("OperationsManager")
        .WithTags("KioskOnboarding")
        .WithSummary("Lưu trữ kiosk OFFLINE đã kết thúc thuê")
        .WithDescription("Lưu trữ mềm: chỉ Operations Manager được thao tác khi kiosk OFFLINE, không còn Seller/lease, tồn kho, đơn hàng hoặc công việc đang chờ. Kiosk được chuyển sang DISABLED; dữ liệu, đơn hàng, thanh toán và nhật ký lịch sử được giữ nguyên. Trả 409 nếu còn điều kiện chưa hoàn tất.")
        .Produces(204)
        .ProducesProblem(401)
        .ProducesProblem(403)
        .ProducesProblem(404)
        .ProducesProblem(409);

        // Explicit physical removal is separate from the existing archive endpoint.
        app.MapDelete("/api/operations/kiosks/{id:guid}/hard-delete", async (
            Guid id,
            HttpContext http,
            NpgsqlDataSource data,
            IMqttDeviceProvisioner mqttProvisioner,
            IServiceProvider services,
            CancellationToken ct) =>
        {
            await using var connection = await data.OpenConnectionAsync(ct);
            await using var transaction = await connection.BeginTransactionAsync(ct);
            string? provisionedHardware = null;
            try
            {
                await using (var kioskLock = new NpgsqlCommand(
                    "SELECT id FROM kiosk_ops.kiosks WHERE id=@id FOR UPDATE", connection, transaction))
                {
                    kioskLock.Parameters.AddWithValue("id", id);
                    if (await kioskLock.ExecuteScalarAsync(ct) is null) return Results.NotFound();
                }

                await using (var job = new NpgsqlCommand("""
                    SELECT hardware_id,state FROM kiosk_ops.esp32_provisioning_jobs
                    WHERE kiosk_id=@id FOR UPDATE NOWAIT
                    """, connection, transaction))
                {
                    job.Parameters.AddWithValue("id", id);
                    await using var reader = await job.ExecuteReaderAsync(ct);
                    if (await reader.ReadAsync(ct))
                    {
                        if (reader.GetString(1) == "PROVISIONING")
                            return Results.Problem(statusCode: 409,
                                detail: "Thiết bị đang được cấp cấu hình. Hãy chờ hoàn tất rồi thử xóa lại.");
                        provisionedHardware = reader.GetString(0);
                    }
                }

                await using var command = new NpgsqlCommand(
                    "SELECT flow.hard_delete_managed_kiosk(@id,@actor)", connection, transaction);
                command.Parameters.AddWithValue("id", id);
                command.Parameters.AddWithValue("actor", Actor(http));
                var deleted = (bool)(await command.ExecuteScalarAsync(ct))!;
                if (!deleted) return Results.NotFound();

                if (provisionedHardware is not null)
                    await mqttProvisioner.DisableAsync(id, provisionedHardware, ct);
                await transaction.CommitAsync(ct);
                if (provisionedHardware is not null)
                    services.GetService<DeviceKeyRing>()?.RemoveDynamic(provisionedHardware);
                return Results.NoContent();
            }
            catch (PostgresException ex) when (ex.SqlState == "P0001")
            {
                return Results.Problem(statusCode: 409, title: "Chưa đủ điều kiện xóa cứng kiosk",
                    detail: ex.MessageText switch
                    {
                        "KIOSK_HARD_DELETE_MUST_BE_OFFLINE" => "Chỉ xóa kiosk đang OFFLINE hoặc đã lưu trữ.",
                        "KIOSK_HARD_DELETE_SELLER_ASSIGNED" => "Kiosk vẫn còn Seller đang thuê. Hãy hoàn tất chấm dứt hợp đồng trước.",
                        "KIOSK_HARD_DELETE_LEASE_REMAINS" => "Kiosk còn hợp đồng thuê đang hoạt động hoặc chờ thanh toán.",
                        "KIOSK_HARD_DELETE_ONBOARDING_IN_PROGRESS" => "Hồ sơ thuê hoặc lắp đặt kiosk vẫn đang xử lý.",
                        "KIOSK_HARD_DELETE_SLOTS_NOT_EMPTY" => "Kiosk còn hoa, ô đang gán hoặc phụ kiện tồn kho. Hãy xử lý hết trước khi xóa.",
                        "KIOSK_HARD_DELETE_HAS_HISTORY" => "Kiosk còn dữ liệu lịch sử đang tham chiếu. API không xóa các đơn hàng, thanh toán hoặc lịch sử liên quan.",
                        _ => ex.MessageText
                    });
            }
            catch (PostgresException ex) when (ex.SqlState == "42501")
            {
                return Results.Problem(statusCode: 403, title: "Không có quyền xóa kiosk",
                    detail: "Chỉ Manager được giao quản lý kiosk này mới được xóa cứng.");
            }
            catch (PostgresException ex) when (ex.SqlState is "55P03" or "40P01")
            {
                return Results.Problem(statusCode: 409,
                    detail: "Kiosk đang được xử lý. Tải lại trạng thái rồi thử lại.");
            }
            catch (Esp32ProvisioningException ex)
            {
                return Results.Problem(statusCode: 409, title: "Chưa thu hồi được tài khoản MQTT của kiosk",
                    extensions: new Dictionary<string, object?> { ["code"] = ex.Code });
            }
        })
        .RequireAuthorization("OperationsManager")
        .WithTags("KioskOnboarding")
        .WithSummary("Xóa cứng kiosk do Manager quản lý sau khi kết thúc thuê")
        .WithDescription("Xóa kiosk và các ô trống không còn dữ liệu tham chiếu. Không xóa đơn hàng, thanh toán hoặc lịch sử; trả 409 nếu còn Seller, hợp đồng đang hoạt động, hồ sơ đang xử lý hoặc dữ liệu lịch sử phụ thuộc. API lưu trữ mềm hiện tại không thay đổi.")
        .Produces(204).ProducesProblem(403).ProducesProblem(404).ProducesProblem(409);

        // 15b. Operations Manager: Provision / Rotate kiosk screen API key
        app.MapPost("/api/operations/kiosks/{id:guid}/provision-key", async (
            Guid id,
            HttpContext http,
            NpgsqlDataSource data,
            IDataProtectionProvider protection,
            CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            var actor = Actor(http);
            var rawApiKey = KioskConnectionKeys.Generate();
            var keyHash = KioskConnectionKeys.Hash(rawApiKey);

            await using var connection = await data.OpenConnectionAsync(ct);
            await using var transaction = await connection.BeginTransactionAsync(ct);
            var access = await Esp32ConfigurationSessions.ResolveAsync(connection, transaction, id, actor,
                "OPERATIONS_MANAGER", ct, lockForUpdate: true);
            if (!access.ActorActive) return Results.Forbid();
            if (access.Kiosk is not { Status: not "DISABLED" }) return Results.NotFound();
            await using var command = new NpgsqlCommand("SELECT flow.kiosk_provision_key(@id, @keyHash, @actor)",
                connection, transaction);
            command.Parameters.AddWithValue("id", id);
            command.Parameters.AddWithValue("keyHash", keyHash);
            command.Parameters.AddWithValue("actor", actor);

            try
            {
                await command.ExecuteScalarAsync(ct);
                await KioskConnectionKeys.StoreAsync(connection, transaction, protection, id, rawApiKey, ct);
                await transaction.CommitAsync(ct);
                return Results.Ok(new ProvisionKioskKeyResponse(id, rawApiKey));
            }
            catch (PostgresException ex) when (ex.SqlState == "P0001")
            {
                return Results.Problem(statusCode: 409, detail: ex.MessageText);
            }
        }).RequireAuthorization("OperationsManager").WithTags("KioskOnboarding").Produces<ProvisionKioskKeyResponse>()
          .ProducesProblem(403).ProducesProblem(404).ProducesProblem(409);

        // 16. Technician: List assigned installation jobs, including handed-over and returned history
        app.MapGet("/api/staff/kiosk-installations", async (
            int? page,
            int? pageSize,
            HttpContext http,
            FloraDbContext db,
            NpgsqlDataSource data,
            CancellationToken ct) =>
        {
            var actor = Actor(http);
            var paging = PageRequest.Create(page, pageSize);
            var list = await db.KioskApplications.AsNoTracking()
                .Where(x => x.AssignedTechnicianId == actor && (x.Status == "SCHEDULED" || x.Status == "INSTALLING" || x.Status == "AWAITING_HANDOVER" || x.Status == "ACTIVE" || x.Status == "RETURNED"))
                .OrderBy(x => x.ScheduledDate).ThenBy(x => x.Id)
                .Skip(paging.Offset).Take(paging.PageSize + 1).ToListAsync(ct);
            var hasMore = list.Count > paging.PageSize;
            list = list.Take(paging.PageSize).ToList();

            var kioskIds = list.Where(x => x.AssignedKioskId.HasValue).Select(x => x.AssignedKioskId!.Value).Distinct().ToArray();
            var kioskCodes = await ResolveKioskCodes(data, kioskIds, ct);

            var items = list.Select(x => new TechnicianInstallationSummary(
                x.Id,
                x.ShopName,
                x.Phone,
                x.ContactEmail,
                x.InstallationAddress,
                x.Latitude,
                x.Longitude,
                x.AssignedKioskId.HasValue ? kioskCodes.GetValueOrDefault(x.AssignedKioskId.Value) : null,
                x.ScheduledDate,
                x.TimeWindow,
                x.Status,
                x.ReworkReason
            )).ToList();

            return Results.Ok(new PagedListResponse<TechnicianInstallationSummary>(items, paging.Page, paging.PageSize, hasMore));
        }).RequireAuthorization("Technician").WithTags("KioskOnboarding").Produces<PagedListResponse<TechnicianInstallationSummary>>();

        // 17. Technician: Get installation job detail
        app.MapGet("/api/staff/kiosk-installations/{id:guid}", async (
            Guid id,
            int? evidencePage,
            int? evidencePageSize,
            HttpContext http,
            FloraDbContext db,
            NpgsqlDataSource data,
            CancellationToken ct) =>
        {
            var actor = Actor(http);
            var appRow = await db.KioskApplications.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct);
            if (appRow is null || appRow.AssignedTechnicianId != actor) return Results.NotFound();

            var kioskCode = appRow.AssignedKioskId.HasValue
                ? (await ResolveKioskCodes(data, [appRow.AssignedKioskId.Value], ct)).GetValueOrDefault(appRow.AssignedKioskId.Value)
                : null;

            var evidence = await ReadEvidenceItems(data, id, PageRequest.Create(evidencePage, evidencePageSize), ct);

            return Results.Ok(new TechnicianInstallationDetail(
                appRow.Id,
                appRow.ShopName,
                appRow.Phone,
                appRow.ContactEmail,
                appRow.InstallationAddress,
                appRow.Latitude,
                appRow.Longitude,
                appRow.AssignedKioskId,
                kioskCode,
                appRow.ScheduledDate,
                appRow.TimeWindow,
                appRow.Status,
                appRow.TechnicianReport,
                appRow.ReworkReason,
                evidence.Items.ToList(), evidence.Page, evidence.PageSize, evidence.HasMore
            ));
        }).RequireAuthorization("Technician").WithTags("KioskOnboarding").Produces<TechnicianInstallationDetail>();

        // 18. Technician: Start installation visit (atomic SQL flow)
        app.MapPost("/api/staff/kiosk-installations/{id:guid}/start", async (
            Guid id,
            HttpContext http,
            FloraDbContext db,
            NpgsqlDataSource data,
            CancellationToken ct) =>
        {
            var actor = Actor(http);
            await using var command = data.CreateCommand("SELECT flow.kiosk_application_start(@id, @actor)");
            command.Parameters.AddWithValue("id", id);
            command.Parameters.AddWithValue("actor", actor);

            try
            {
                await command.ExecuteScalarAsync(ct);
            }
            catch (PostgresException ex) when (ex.SqlState == "42501")
            {
                return Results.Problem(statusCode: 403, detail: ex.MessageText);
            }
            catch (PostgresException ex) when (ex.SqlState == "P0001")
            {
                return Results.Problem(statusCode: 409, detail: ex.MessageText);
            }

            var appRow = await db.KioskApplications.AsNoTracking().SingleAsync(x => x.Id == id, ct);
            var kioskCode = appRow.AssignedKioskId.HasValue
                ? (await ResolveKioskCodes(data, [appRow.AssignedKioskId.Value], ct)).GetValueOrDefault(appRow.AssignedKioskId.Value)
                : null;

            return Results.Ok(new TechnicianInstallationDetail(
                appRow.Id, appRow.ShopName, appRow.Phone, appRow.ContactEmail, appRow.InstallationAddress,
                appRow.Latitude, appRow.Longitude, appRow.AssignedKioskId, kioskCode,
                appRow.ScheduledDate, appRow.TimeWindow, appRow.Status, appRow.TechnicianReport, appRow.ReworkReason, []
            ));
        }).RequireAuthorization("Technician").WithTags("KioskOnboarding").Produces<TechnicianInstallationDetail>();

        // 19. Technician: Upload private installation photo evidence
        PrivateEvidence.DescribeUpload(app.MapPost("/api/staff/kiosk-installations/{id:guid}/evidence/upload", async (
            Guid id,
            HttpContext http,
            FloraDbContext db,
            CloudinaryMedia media,
            PrivateEvidence tickets,
            CancellationToken ct) =>
        {
            var actor = Actor(http);
            var appRow = await db.KioskApplications.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct);
            if (appRow is null || appRow.AssignedTechnicianId != actor) return Results.NotFound();
            if (appRow.Status != "INSTALLING")
                return Results.Problem(statusCode: 409, detail: "Chỉ tải ảnh khi công việc đang thực hiện (INSTALLING).");

            return await PrivateEvidence.UploadAsync(http, media, tickets, "kiosk_installation", TechEvidenceBinding(actor, id), ct);
        }).RequireAuthorization("Technician").WithMetadata(new RequestSizeLimitAttribute(CloudinaryMedia.MaximumBytes)).Produces<EvidenceUploadResponse>());

        // 20. Technician: Attach uploaded evidence ticket
        app.MapPost("/api/staff/kiosk-installations/{id:guid}/evidence", async (
            Guid id,
            AttachKioskEvidenceRequest input,
            HttpContext http,
            FloraDbContext db,
            NpgsqlDataSource data,
            PrivateEvidence tickets,
            CancellationToken ct) =>
        {
            var actor = Actor(http);
            var appRow = await db.KioskApplications.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct);
            if (appRow is null || appRow.AssignedTechnicianId != actor) return Results.NotFound();
            if (appRow.Status != "INSTALLING")
                return Results.Problem(statusCode: 409, detail: "Chỉ đính kèm ảnh khi công việc đang thực hiện (INSTALLING).");

            VerifiedMedia verified;
            try
            {
                verified = tickets.Resolve(input.Reference, "kiosk_installation", TechEvidenceBinding(actor, id));
            }
            catch (ArgumentException ex)
            {
                return Results.Problem(statusCode: 400, detail: ex.Message);
            }

            await using var connection = await data.OpenConnectionAsync(ct);
            await using var transaction = await connection.BeginTransactionAsync(ct);

            if (!await PrivateEvidence.LockUnusedAsync(connection, transaction, verified.Url, ct))
                return Results.Problem(statusCode: 409, detail: "Ảnh đã được gắn vào hồ sơ.");

            await using var insert = new NpgsqlCommand("SELECT flow.attach_kiosk_evidence(@id, @appId, @url, @mime, @size, @hash, @actor)", connection, transaction);
            insert.Parameters.AddWithValue("id", input.Id);
            insert.Parameters.AddWithValue("appId", id);
            insert.Parameters.AddWithValue("url", verified.Url);
            insert.Parameters.AddWithValue("mime", verified.MimeType);
            insert.Parameters.AddWithValue("size", verified.SizeBytes);
            insert.Parameters.AddWithValue("hash", verified.Sha256);
            insert.Parameters.AddWithValue("actor", actor);

            DateTime created;
            try
            {
                created = (DateTime)(await insert.ExecuteScalarAsync(ct))!;
            }
            catch (PostgresException ex) when (ex.SqlState == "23505")
            {
                return Results.Conflict();
            }
            catch (PostgresException ex) when (ex.SqlState == "P0002")
            {
                return Results.NotFound();
            }
            catch (PostgresException ex) when (ex.SqlState == "42501")
            {
                return Results.Problem(statusCode: 403, detail: ex.MessageText);
            }
            catch (PostgresException ex) when (ex.SqlState == "P0001")
            {
                return Results.Problem(statusCode: 409, detail: ex.MessageText);
            }

            await transaction.CommitAsync(ct);
            return Results.Ok(new StaffEvidenceItem(input.Id, created));
        }).RequireAuthorization("Technician").WithTags("KioskOnboarding").Produces<StaffEvidenceItem>();

        // 21. Technician: List evidence
        app.MapGet("/api/staff/kiosk-installations/{id:guid}/evidence", async (
            Guid id,
            int? page,
            int? pageSize,
            HttpContext http,
            FloraDbContext db,
            NpgsqlDataSource data,
            CancellationToken ct) =>
        {
            var actor = Actor(http);
            var appRow = await db.KioskApplications.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct);
            if (appRow is null || appRow.AssignedTechnicianId != actor) return Results.NotFound();

            var items = await ReadEvidenceItems(data, id, PageRequest.Create(page, pageSize), ct);
            return Results.Ok(items);
        }).RequireAuthorization("Technician").WithTags("KioskOnboarding").Produces<PagedListResponse<StaffEvidenceItem>>();

        // 21b. Technician: Private binary fetch for installation evidence
        app.MapGet("/api/staff/kiosk-installations/{id:guid}/evidence/{attachmentId:guid}", async (
            Guid id,
            Guid attachmentId,
            HttpContext http,
            FloraDbContext db,
            NpgsqlDataSource data,
            CloudinaryMedia media,
            CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            var actor = Actor(http);
            var appRow = await db.KioskApplications.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct);
            if (appRow is null || appRow.AssignedTechnicianId != actor) return Results.NotFound();

            return await ServeAttachmentFile(data, media, id, attachmentId, "EVIDENCE", ct);
        }).RequireAuthorization("Technician").WithTags("KioskOnboarding");

        // 21c. Operations Manager / Admin: Private binary fetch for installation evidence
        app.MapGet("/api/operations/kiosk-applications/{id:guid}/evidence/{attachmentId:guid}", async (
            Guid id,
            Guid attachmentId,
            HttpContext http,
            FloraDbContext db,
            NpgsqlDataSource data,
            CloudinaryMedia media,
            CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            var appRow = await db.KioskApplications.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct);
            if (appRow is null) return Results.NotFound();

            return await ServeAttachmentFile(data, media, id, attachmentId, "EVIDENCE", ct);
        }).RequireAuthorization("OperationsManagerOrAdmin").WithTags("KioskOnboarding");

        // 22. Technician: Submit installation report (atomic SQL flow)
        app.MapPost("/api/staff/kiosk-installations/{id:guid}/submit", async (
            Guid id,
            SubmitInstallationReportRequest input,
            HttpContext http,
            FloraDbContext db,
            NpgsqlDataSource data,
            CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(input.Report) || input.Report.Trim().Length < 10)
                return Results.Problem(statusCode: 400, detail: "Báo cáo nghiệm thu lắp đặt tối thiểu 10 ký tự.");

            var actor = Actor(http);
            await using var command = data.CreateCommand("SELECT flow.kiosk_application_submit(@id, @actor, @report)");
            command.Parameters.AddWithValue("id", id);
            command.Parameters.AddWithValue("actor", actor);
            command.Parameters.AddWithValue("report", input.Report.Trim());

            try
            {
                await command.ExecuteScalarAsync(ct);
            }
            catch (PostgresException ex) when (ex.SqlState == "42501")
            {
                return Results.Problem(statusCode: 403, detail: ex.MessageText);
            }
            catch (PostgresException ex) when (ex.SqlState == "P0001")
            {
                return Results.Problem(statusCode: 409, detail: ex.MessageText);
            }

            var appRow = await db.KioskApplications.AsNoTracking().SingleAsync(x => x.Id == id, ct);
            var kioskCode = appRow.AssignedKioskId.HasValue
                ? (await ResolveKioskCodes(data, [appRow.AssignedKioskId.Value], ct)).GetValueOrDefault(appRow.AssignedKioskId.Value)
                : null;

            return Results.Ok(new TechnicianInstallationDetail(
                appRow.Id, appRow.ShopName, appRow.Phone, appRow.ContactEmail, appRow.InstallationAddress,
                appRow.Latitude, appRow.Longitude, appRow.AssignedKioskId, kioskCode,
                appRow.ScheduledDate, appRow.TimeWindow, appRow.Status, appRow.TechnicianReport, appRow.ReworkReason, []
            ));
        }).RequireAuthorization("Technician").WithTags("KioskOnboarding").Produces<TechnicianInstallationDetail>();

        // 23. Operations Manager: List refund-pending kiosk applications
        app.MapGet("/api/operations/kiosk-applications/refunds", async (
            HttpContext http,
            int? page,
            int? pageSize,
            FloraDbContext db,
            IDataProtectionProvider protection,
            CancellationToken ct) =>
        {
            var paging = PageRequest.Create(page, pageSize);
            var ids = db.Database.SqlQuery<Guid>($"SELECT flow.area_applications({Actor(http)}) AS \"Value\"");
            var apps = await db.KioskApplications.AsNoTracking()
                .Where(x => x.Status == "REFUND_PENDING" && ids.Contains(x.Id))
                .OrderBy(x => x.CreatedAt).ThenBy(x => x.Id)
                .Skip(paging.Offset).Take(paging.PageSize + 1).ToListAsync(ct);
            var hasMore = apps.Count > paging.PageSize;
            apps = apps.Take(paging.PageSize).ToList();

            var sellerOwnerIds = apps.Where(x => UsesPersonalRefund(x) && !x.RefundApprovedBy.HasValue)
                .Select(x => x.CustomerId).Distinct().ToArray();
            var sellerOwners = await db.Users.AsNoTracking().Include(x => x.Profile)
                .Where(x => sellerOwnerIds.Contains(x.Id))
                .ToDictionaryAsync(x => x.Id, ct);

            var items = apps.Select(x =>
            {
                sellerOwners.TryGetValue(x.CustomerId, out var owner);
                var personal = UsesPersonalRefund(x) && !x.RefundApprovedBy.HasValue
                    ? ReadPersonalRefundDestination(owner, x.SellerId, protection)
                    : null;
                var bankName = personal?.BankName ?? (UsesPersonalRefund(x) ? x.RefundBankName : x.BankName);
                var bankHolder = personal?.Holder ?? (UsesPersonalRefund(x) ? x.RefundBankHolder : x.BankHolder);
                var suffix = personal?.Account[^4..] ?? MaskAccount(
                    UsesPersonalRefund(x) ? x.RefundBankAccountNoEnc : x.BankAccountNoEnc, protection);
                var ready = UsesPersonalRefund(x)
                    ? x.RefundApprovedBy.HasValue
                        ? x.RefundBankName is not null && x.RefundBankHolder is not null
                          && CanReadProtectedAccount(x.RefundBankAccountNoEnc, protection)
                          && x.RefundContactPhone is not null && PhoneRegex().IsMatch(x.RefundContactPhone)
                        : RefundIssue(owner, x.SellerId, personal) is null
                    : x.BankName is not null && x.BankHolder is not null
                      && CanReadProtectedAccount(x.BankAccountNoEnc, protection);
                return new AdminKioskRefundSummary(
                x.Id,
                x.ShopName,
                x.AnnualFee.GetValueOrDefault(),
                ready || personal is not null ? bankName : null,
                ready || personal is not null ? bankHolder : null,
                ready || personal is not null ? suffix : null,
                ready,
                x.ReviewNote ?? x.ReworkReason,
                x.Status,
                x.RefundApprovedBy,
                x.CreatedAt,
                ready ? null : UsesPersonalRefund(x) && !x.RefundApprovedBy.HasValue
                    ? RefundIssue(owner, x.SellerId, personal) : "Hãy kiểm tra thông tin nhận tiền đã lưu trong hồ sơ hoàn."
                );
            }).ToList();

            return Results.Ok(new PagedListResponse<AdminKioskRefundSummary>(items, paging.Page, paging.PageSize, hasMore));
        }).RequireAuthorization("OperationsManager").WithTags("KioskOnboarding").Produces<PagedListResponse<AdminKioskRefundSummary>>();

        // 23b. Operations Manager: Reveal the refund account after approval and audit the access.
        app.MapPost("/api/operations/kiosk-applications/{id:guid}/refund/bank-details", async (
            Guid id,
            HttpContext http,
            FloraDbContext db,
            NpgsqlDataSource data,
            IDataProtectionProvider protection,
            CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            var actor = Actor(http);

            await using var checkManager = data.CreateCommand("SELECT flow.require_operations_manager(@actor)");
            checkManager.Parameters.AddWithValue("actor", actor);
            await checkManager.ExecuteNonQueryAsync(ct);

            var appRow = await db.KioskApplications.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct);
            if (appRow is null) return Results.NotFound();
            if (appRow.Status != "REFUND_PENDING")
                return Results.Problem(statusCode: 409, detail: "Khoản hoàn không ở trạng thái chờ chi.");

            if (!appRow.RefundApprovedBy.HasValue)
                return Results.Problem(statusCode: 409, detail: "Khoản hoàn cần được quản lý vận hành duyệt trước khi chi.");

            var refundBankName = UsesPersonalRefund(appRow) ? appRow.RefundBankName : appRow.BankName;
            var refundBankHolder = UsesPersonalRefund(appRow) ? appRow.RefundBankHolder : appRow.BankHolder;
            var refundAccountEnc = UsesPersonalRefund(appRow) ? appRow.RefundBankAccountNoEnc : appRow.BankAccountNoEnc;
            var refundContactPhone = UsesPersonalRefund(appRow) ? appRow.RefundContactPhone : appRow.Phone;
            if (string.IsNullOrWhiteSpace(refundBankName) || string.IsNullOrWhiteSpace(refundBankHolder)
                || string.IsNullOrWhiteSpace(refundAccountEnc) || string.IsNullOrWhiteSpace(refundContactPhone))
                return Results.Problem(statusCode: 409, detail: "Đích hoàn tiền đã duyệt chưa đầy đủ.");

            string clearAccount;
            try
            {
                clearAccount = protection.CreateProtector("bank-account-v1").Unprotect(refundAccountEnc);
            }
            catch (CryptographicException)
            {
                return Results.Problem(statusCode: 500, detail: "Không thể giải mã số tài khoản ngân hàng.");
            }

            await using var audit = data.CreateCommand("SELECT flow.audit(@actor, 'KIOSK_REFUND_BANK_REVEALED', 'kiosk_applications', @id)");
            audit.Parameters.AddWithValue("actor", actor);
            audit.Parameters.AddWithValue("id", id);
            await audit.ExecuteNonQueryAsync(ct);

            return Results.Ok(new KioskRefundBankResponse(refundBankName, refundBankHolder, clearAccount, refundContactPhone));
        }).RequireAuthorization("OperationsManager").WithTags("KioskOnboarding").Produces<KioskRefundBankResponse>();

        // 23c. Operations Manager: Upload manual refund transfer proof
        PrivateEvidence.DescribeUpload(app.MapPost("/api/operations/kiosk-applications/{id:guid}/refund/evidence/upload", async (
            Guid id,
            HttpContext http,
            FloraDbContext db,
            CloudinaryMedia media,
            PrivateEvidence tickets,
            CancellationToken ct) =>
        {
            var actor = Actor(http);
            var appRow = await db.KioskApplications.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct);
            if (appRow is null) return Results.NotFound();
            if (appRow.Status != "REFUND_PENDING")
                return Results.Problem(statusCode: 409, detail: "Chỉ tải chứng từ khi khoản hoàn đang chờ chi.");

            return await PrivateEvidence.UploadAsync(http, media, tickets, "confirm_refund", PrivateEvidence.AdminBinding(actor.ToString(), id), ct);
        }).RequireAuthorization("OperationsManager").WithMetadata(new RequestSizeLimitAttribute(CloudinaryMedia.MaximumBytes)).Produces<EvidenceUploadResponse>());

        // 23d. Operations Manager: Fetch refund payout proof image
        app.MapGet("/api/operations/kiosk-applications/{id:guid}/refund/proof/{attachmentId:guid}", async (
            Guid id,
            Guid attachmentId,
            HttpContext http,
            FloraDbContext db,
            NpgsqlDataSource data,
            CloudinaryMedia media,
            CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            var appRow = await db.KioskApplications.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct);
            if (appRow is null) return Results.NotFound();

            return await ServeAttachmentFile(data, media, id, attachmentId, "PROOF", ct);
        }).RequireAuthorization("OperationsManager").WithTags("KioskOnboarding");

        // 24. Operations Manager: Approve refund
        app.MapPost("/api/operations/kiosk-applications/{id:guid}/refund/approve", async (
            Guid id,
            HttpContext http,
            FloraDbContext db,
            NpgsqlDataSource data,
            IDataProtectionProvider protection,
            CancellationToken ct) =>
        {
            var appRow = await db.KioskApplications.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct);
            if (appRow is null) return Results.NotFound();
            PersonalRefundDestination? personal = null;
            if (UsesPersonalRefund(appRow))
            {
                var owner = await db.Users.AsNoTracking().Include(x => x.Profile)
                    .SingleOrDefaultAsync(x => x.Id == appRow.CustomerId, ct);
                personal = ReadPersonalRefundDestination(owner, appRow.SellerId, protection);
                if (RefundIssue(owner, appRow.SellerId, personal) is string issue)
                    return Results.Problem(statusCode: 409, detail: issue);
            }

            var actor = Actor(http);
            await using var command = data.CreateCommand("SELECT flow.kiosk_application_refund_approve(@id, @actor, @bank, @holder, @personalCipher, @phone, @snapshotCipher)");
            command.Parameters.AddWithValue("id", id);
            command.Parameters.AddWithValue("actor", actor);
            command.Parameters.Add("bank", NpgsqlTypes.NpgsqlDbType.Text).Value = (object?)personal?.BankName ?? DBNull.Value;
            command.Parameters.Add("holder", NpgsqlTypes.NpgsqlDbType.Text).Value = (object?)personal?.Holder ?? DBNull.Value;
            command.Parameters.Add("personalCipher", NpgsqlTypes.NpgsqlDbType.Text).Value = (object?)personal?.PersonalCipher ?? DBNull.Value;
            command.Parameters.Add("phone", NpgsqlTypes.NpgsqlDbType.Text).Value = (object?)personal?.Phone ?? DBNull.Value;
            command.Parameters.Add("snapshotCipher", NpgsqlTypes.NpgsqlDbType.Text).Value = personal is null
                ? DBNull.Value : protection.CreateProtector("bank-account-v1").Protect(personal.Account);

            try
            {
                await command.ExecuteScalarAsync(ct);
                return Results.Ok(new { success = true });
            }
            catch (PostgresException ex) when (ex.SqlState == "P0001")
            {
                return Results.Problem(statusCode: 409, detail: ex.MessageText);
            }
        }).RequireAuthorization("OperationsManager").WithTags("KioskOnboarding");

        // 25. Operations Manager: Confirm refund payout with proof reference
        app.MapPost("/api/operations/kiosk-applications/{id:guid}/refund/confirm", async (
            Guid id,
            ConfirmKioskRefundRequest input,
            HttpContext http,
            FloraDbContext db,
            NpgsqlDataSource data,
            PrivateEvidence tickets,
            CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(input.Reference) || input.Reference.Trim().Length < 3)
                return Results.Problem(statusCode: 400, detail: "Mã tham chiếu chuyển khoản tối thiểu 3 ký tự.");
            if (string.IsNullOrWhiteSpace(input.EvidenceReference))
                return Results.Problem(statusCode: 400, detail: "Chứng từ chuyển khoản không được để trống.");

            var actor = Actor(http);
            VerifiedMedia verified;
            try
            {
                verified = tickets.Resolve(input.EvidenceReference, "confirm_refund", PrivateEvidence.AdminBinding(actor.ToString(), id));
            }
            catch (ArgumentException ex)
            {
                return Results.Problem(statusCode: 400, detail: ex.Message);
            }

            var appRow = await db.KioskApplications.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct);
            if (appRow is null) return Results.NotFound();
            if (appRow.Status == "REFUNDED")
            {
                if (appRow.RefundReference == input.Reference.Trim())
                    return Results.Ok(new { success = true });
                return Results.Problem(statusCode: 409, detail: "Khoản hoàn đã được chi với mã tham chiếu khác.");
            }
            if (appRow.Status != "REFUND_PENDING")
                return Results.Problem(statusCode: 409, detail: "Đơn đăng ký không ở trạng thái chờ hoàn tiền.");

            await using var connection = await data.OpenConnectionAsync(ct);
            await using var transaction = await connection.BeginTransactionAsync(ct);

            if (!await PrivateEvidence.LockUnusedAsync(connection, transaction, verified.Url, ct))
            {
                await transaction.RollbackAsync(ct);
                return Results.Problem(statusCode: 409, detail: "Chứng từ chuyển khoản đã được sử dụng.");
            }

            var attachmentId = Guid.CreateVersion7();
            await using var insertProof = new NpgsqlCommand("SELECT flow.attach_kiosk_refund_proof(@attId, @appId, @url, @mime, @size, @hash, @actor)", connection, transaction);
            insertProof.Parameters.AddWithValue("attId", attachmentId);
            insertProof.Parameters.AddWithValue("appId", id);
            insertProof.Parameters.AddWithValue("url", verified.Url);
            insertProof.Parameters.AddWithValue("mime", verified.MimeType);
            insertProof.Parameters.AddWithValue("size", verified.SizeBytes);
            insertProof.Parameters.AddWithValue("hash", verified.Sha256);
            insertProof.Parameters.AddWithValue("actor", actor);
            await insertProof.ExecuteNonQueryAsync(ct);

            await using var command = new NpgsqlCommand("SELECT flow.kiosk_application_refund_confirm(@id, @actor, @reference, @attachment)", connection, transaction);
            command.Parameters.AddWithValue("id", id);
            command.Parameters.AddWithValue("actor", actor);
            command.Parameters.AddWithValue("reference", input.Reference.Trim());
            command.Parameters.AddWithValue("attachment", attachmentId);

            try
            {
                await command.ExecuteScalarAsync(ct);
                await transaction.CommitAsync(ct);
                return Results.Ok(new { success = true });
            }
            catch (PostgresException ex) when (ex.SqlState == "P0001")
            {
                await transaction.RollbackAsync(ct);
                return Results.Problem(statusCode: 409, detail: ex.MessageText);
            }
            catch (PostgresException ex) when (ex.SqlState == "22023")
            {
                await transaction.RollbackAsync(ct);
                return Results.Problem(statusCode: 400, detail: ex.MessageText);
            }
        }).RequireAuthorization("OperationsManager").WithTags("KioskOnboarding");
    }

    private static KioskApplicationResponse MapApplication(
        KioskApplication row,
        string? technicianName,
        string? kioskCode,
        string? paymentStatus,
        IDataProtectionProvider protection)
    {
        var canVoluntaryCancel = row.Status is "AWAITING_PAYMENT" or "PAID_REVIEW";
        return new KioskApplicationResponse(
            row.Id,
            row.CustomerId,
            row.AnnualFee.GetValueOrDefault(),
            row.TotalSlots.GetValueOrDefault(2),
            row.ShopName,
            row.Phone,
            row.ContactEmail,
            row.InstallationAddress,
            row.Latitude,
            row.Longitude,
            UsesPersonalRefund(row) ? (row.RefundApprovedBy.HasValue ? row.RefundBankName : null) : row.BankName,
            UsesPersonalRefund(row) ? (row.RefundApprovedBy.HasValue ? row.RefundBankHolder : null) : row.BankHolder,
            UsesPersonalRefund(row)
                ? (row.RefundApprovedBy.HasValue ? MaskAccount(row.RefundBankAccountNoEnc, protection) : null)
                : MaskAccount(row.BankAccountNoEnc, protection),
            row.Status,
            row.CreatedAt,
            row.UpdatedAt,
            row.PaymentId,
            paymentStatus,
            row.ReviewNote,
            row.ConfirmedAt,
            row.AssignedTechnicianId,
            technicianName,
            row.AssignedKioskId,
            kioskCode,
            row.ScheduledDate,
            row.TimeWindow,
            row.TechnicianReport,
            row.ReworkReason,
            row.HandoverAt,
            row.HandoverBy,
            row.SellerId,
            canVoluntaryCancel,
            row.WalkInSlots, row.PreorderSlots, row.PricingMode,
            row.WalkInAnnualPrice, row.PreorderAnnualPrice, row.PricingVersion
        );
    }

    private static bool ValidSlotDemand(int? walk, int? pre) =>
        walk is >= 0 and <= 50 && pre is >= 0 and <= 50 && walk.Value + pre.Value is >= 1 and <= 50;

    private static async Task<(string? TechName, string? KioskCode)> ResolveNames(
        NpgsqlDataSource data,
        Guid? techId,
        Guid? kioskId,
        CancellationToken ct)
    {
        string? techName = null;
        if (techId.HasValue)
        {
            var dict = await StaffIdentityRead.Users(data, [techId.Value], ct);
            techName = dict.GetValueOrDefault(techId.Value);
        }

        string? kioskCode = null;
        if (kioskId.HasValue)
        {
            var dict = await ResolveKioskCodes(data, [kioskId.Value], ct);
            kioskCode = dict.GetValueOrDefault(kioskId.Value);
        }

        return (techName, kioskCode);
    }

    private static async Task<Dictionary<Guid, string>> ResolveKioskCodes(NpgsqlDataSource data, Guid[] ids, CancellationToken ct)
    {
        if (ids.Length == 0) return new();
        await using var command = data.CreateCommand("SELECT id, code FROM kiosk_ops.kiosks WHERE id = ANY(@ids)");
        command.Parameters.AddWithValue("ids", ids);
        await using var reader = await command.ExecuteReaderAsync(ct);
        var result = new Dictionary<Guid, string>();
        while (await reader.ReadAsync(ct))
            result[reader.GetGuid(0)] = reader.GetString(1);
        return result;
    }

    private static async Task<string?> ResolvePaymentStatus(NpgsqlDataSource data, Guid paymentId, CancellationToken ct)
    {
        await using var command = data.CreateCommand("SELECT flow.get_payment_status(@id)");
        command.Parameters.AddWithValue("id", paymentId);
        var obj = await command.ExecuteScalarAsync(ct);
        return obj as string;
    }

    private static async Task<PagedListResponse<IncidentPhoto>> ReadEvidencePhotos(NpgsqlDataSource data, Guid appId, PageRequest paging, CancellationToken ct)
    {
        await using var command = data.CreateCommand("SELECT id, created_at FROM flow.list_kiosk_evidence(@id) ORDER BY created_at DESC,id DESC LIMIT @limit OFFSET @offset");
        command.Parameters.AddWithValue("id", appId);
        command.Parameters.AddWithValue("limit", paging.PageSize + 1);
        command.Parameters.AddWithValue("offset", paging.Offset);
        await using var reader = await command.ExecuteReaderAsync(ct);
        var list = new List<IncidentPhoto>();
        while (await reader.ReadAsync(ct))
            list.Add(new IncidentPhoto(reader.GetGuid(0), $"/api/operations/kiosk-applications/{appId}/evidence/{reader.GetGuid(0)}", reader.GetDateTime(1)));
        return paging.CreateResponse(list);
    }

    private static async Task<PagedListResponse<StaffEvidenceItem>> ReadEvidenceItems(NpgsqlDataSource data, Guid appId, PageRequest paging, CancellationToken ct)
    {
        await using var command = data.CreateCommand("SELECT id, created_at FROM flow.list_kiosk_evidence(@id) ORDER BY created_at DESC,id DESC LIMIT @limit OFFSET @offset");
        command.Parameters.AddWithValue("id", appId);
        command.Parameters.AddWithValue("limit", paging.PageSize + 1);
        command.Parameters.AddWithValue("offset", paging.Offset);
        await using var reader = await command.ExecuteReaderAsync(ct);
        var list = new List<StaffEvidenceItem>();
        while (await reader.ReadAsync(ct))
            list.Add(new StaffEvidenceItem(reader.GetGuid(0), reader.GetDateTime(1)));
        return paging.CreateResponse(list);
    }

    private static async Task<IResult> ServeAttachmentFile(
        NpgsqlDataSource data,
        CloudinaryMedia media,
        Guid appId,
        Guid attachmentId,
        string phase,
        CancellationToken ct)
    {
        await using var command = data.CreateCommand("SELECT file_url, mime_type, size_bytes, sha256 FROM flow.get_kiosk_attachment(@attId, @appId, @phase)");
        command.Parameters.AddWithValue("attId", attachmentId);
        command.Parameters.AddWithValue("appId", appId);
        command.Parameters.AddWithValue("phase", phase);
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return Results.NotFound();

        var url = reader.GetString(0);
        var mime = reader.GetString(1);
        var size = reader.GetInt64(2);
        var hash = reader.GetString(3);
        await reader.DisposeAsync();

        try
        {
            var bytes = await media.ReadPrivateAsync(url, ct);
            if (bytes.Length != size || Convert.ToHexStringLower(SHA256.HashData(bytes)) != hash || CloudinaryMedia.ImageType(bytes) != mime)
                return Results.Problem(statusCode: 503, detail: "Tệp đính kèm không nguyên vẹn.");
            return Results.File(bytes, mime, enableRangeProcessing: false);
        }
        catch (Exception ex) when (ex is MediaUnavailableException or HttpRequestException or JsonException or ArgumentException)
        {
            return Results.Problem(statusCode: 503, detail: "Không thể tải tệp bằng chứng lúc này.");
        }
    }
}
