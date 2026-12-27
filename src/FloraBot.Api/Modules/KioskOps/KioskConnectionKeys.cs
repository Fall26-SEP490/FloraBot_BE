using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.DataProtection;
using Npgsql;
using NpgsqlTypes;

namespace FloraBot.Api.Modules.KioskOps;

internal static class KioskConnectionKeys
{
    public static string Generate() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));

    public static string Hash(string key) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)));

    private static IDataProtector Protector(IDataProtectionProvider protection, Guid kioskId) =>
        protection.CreateProtector("florabot-kiosk-screen-api-key-v1", kioskId.ToString("D"));

    public static async Task StoreAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        IDataProtectionProvider protection, Guid kioskId, string key, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand("""
            UPDATE kiosk_ops.kiosks SET api_key_hash=@hash, api_key_protected=@protected WHERE id=@kiosk
            """, connection, transaction);
        command.Parameters.AddWithValue("hash", Hash(key));
        command.Parameters.AddWithValue("protected", Protector(protection, kioskId).Protect(key));
        command.Parameters.AddWithValue("kiosk", kioskId);
        if (await command.ExecuteNonQueryAsync(ct) != 1)
            throw new InvalidOperationException("Kiosk credential could not be saved.");
    }

    private static async Task<string?> ReadAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        IDataProtectionProvider protection, Guid kioskId, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand("""
            SELECT api_key_protected, api_key_hash FROM kiosk_ops.kiosks WHERE id=@kiosk
            """, connection, transaction);
        command.Parameters.AddWithValue("kiosk", kioskId);
        await using var row = await command.ExecuteReaderAsync(ct);
        if (!await row.ReadAsync(ct) || row.IsDBNull(0) || row.IsDBNull(1)) return null;
        try
        {
            var key = Protector(protection, kioskId).Unprotect(row.GetString(0));
            return CryptographicOperations.FixedTimeEquals(
                Encoding.UTF8.GetBytes(Hash(key)), Encoding.UTF8.GetBytes(row.GetString(1))) ? key : null;
        }
        catch (CryptographicException)
        {
            return null;
        }
    }

    public static void MapKioskConnectionKeys(this WebApplication app)
    {
        Describe(app.MapPost("/api/operations/kiosks/{id:guid}/connection-key",
            (Guid id, HttpContext http, NpgsqlDataSource data,
                IDataProtectionProvider protection, CancellationToken ct) =>
                RevealAsync(id, "OPERATIONS_MANAGER", http, data, protection, ct)),
            "OperationsManager");
        Describe(app.MapPost("/api/staff/kiosk-installations/{installationId:guid}/connection-key",
            (Guid installationId, HttpContext http, NpgsqlDataSource data,
                IDataProtectionProvider protection, CancellationToken ct) =>
                RevealAsync(installationId, "TECHNICIAN", http, data, protection, ct)),
            "Technician");
    }

    private static void Describe(RouteHandlerBuilder route, string policy) => route
        .RequireAuthorization(policy).RequireRateLimiting("auth").WithTags("KioskOnboarding")
        .WithSummary("Xem khóa API hiện tại của màn hình kiosk")
        .WithDescription("Dùng phiên đăng nhập hiện tại. Chỉ Manager quản lý tủ hoặc Technical được giao phiếu lắp đặt đang mở. Phản hồi no-store. Khóa cũ chỉ có bản băm hoặc không còn giải mã được trả 409. Không cấp lại khóa.")
        .Produces<ProvisionKioskKeyResponse>()
        .ProducesProblem(401).ProducesProblem(403).ProducesProblem(404).ProducesProblem(409).ProducesProblem(429);

    private static async Task<IResult> RevealAsync(Guid resource, string role,
        HttpContext http, NpgsqlDataSource data, IDataProtectionProvider protection, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        http.Response.Headers.Pragma = "no-cache";
        if (http.User.HasClaim(c => c.Type == "kiosk_id") ||
            !Guid.TryParse(http.User.FindFirstValue("sub"), out var actor)) return Results.Unauthorized();
        await using var connection = await data.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        var access = await Esp32ConfigurationSessions.ResolveAsync(connection, transaction, resource, actor, role, ct);
        if (!access.ActorActive) return Results.Forbid();
        if (access.Kiosk is not { Status: not "DISABLED" } kiosk) return Results.NotFound();

        var key = await ReadAsync(connection, transaction, protection, kiosk.Id, ct);
        var result = key is null ? "NOT_AVAILABLE" : "SUCCESS";
        await using var audit = new NpgsqlCommand("""
            SELECT flow.audit(@actor,@action,'kiosks',@kiosk,
                jsonb_build_object('result',@result::text,'installationId',@installation::uuid))
            """, connection, transaction);
        audit.Parameters.AddWithValue("actor", actor);
        audit.Parameters.AddWithValue("action", key is null ? "KIOSK_CONNECTION_KEY_VIEW_DENIED" : "KIOSK_CONNECTION_KEY_VIEWED");
        audit.Parameters.AddWithValue("kiosk", kiosk.Id);
        audit.Parameters.AddWithValue("result", result);
        audit.Parameters.Add("installation", NpgsqlDbType.Uuid).Value =
            role == "TECHNICIAN" ? (object)resource : DBNull.Value;
        await audit.ExecuteNonQueryAsync(ct);
        await transaction.CommitAsync(ct);

        if (key is null)
            return Results.Problem(statusCode: 409, detail: "Khóa hiện tại chưa thể xem lại. Manager có thể cấp lại khóa API cho tủ.");
        return Results.Ok(new ProvisionKioskKeyResponse(kiosk.Id, key));
    }
}
