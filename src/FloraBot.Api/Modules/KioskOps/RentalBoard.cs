using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using FloraBot.Api.Modules.Identity;
using FloraBot.Api.Modules.Notify;
using Microsoft.AspNetCore.DataProtection;
using Npgsql;
using NpgsqlTypes;

namespace FloraBot.Api.Modules.KioskOps;

public static partial class KioskApplications
{
    private static void RentalBoard(WebApplication app)
    {
        var group = app.MapGroup("/api/kiosk-rentals").WithTags("KioskOnboarding")
            .RequireAuthorization(policy => policy.RequireRole("SELLER", "CUSTOMER", "ADMIN", "OPERATIONS_MANAGER")
                .RequireAssertion(c => !c.User.HasClaim(x => x.Type == "kiosk_id")));

        group.MapGet("", async (HttpContext http, NpgsqlDataSource data, CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            await using var cmd = data.CreateCommand("SELECT flow.rental_board(@actor)::text");
            cmd.Parameters.AddWithValue("actor", Actor(http));
            try { return Results.Text((string)(await cmd.ExecuteScalarAsync(ct))!, "application/json"); }
            catch (PostgresException ex) when (ex.SqlState is "42501" or "P0002") { return Results.Forbid(); }
        }).Produces<JsonObject>();

        group.MapPost("", async (JsonObject input, HttpContext http, NpgsqlDataSource data,
            IDataProtectionProvider protection, CancellationToken ct) =>
        {
            string Field(string key) => input[key]?.ToString().Trim() ?? "";
            if (input.ToJsonString().Length > 6000) return Results.BadRequest();
            input.Remove("encrypted");
            if (Field("action") == "request" && http.User.IsInRole("CUSTOMER"))
            {
                if (Field("shop").Length is < 2 or > 120 || Field("holder").Length is < 1 or > 120
                    || Field("bank").Length is < 1 or > 120 || !EmailSettings.IsAddress(Field("email"))
                    || !SellerBankInput.ValidAccount(Field("account")))
                    return Results.Problem(statusCode: 400, detail: "Kiểm tra thông tin shop, email và tài khoản ngân hàng.");
                input["encrypted"] = protection.CreateProtector("bank-account-v1").Protect(Field("account"));
            }
            input.Remove("account");
            await using var cmd = data.CreateCommand("SELECT flow.rental_action(@actor,@body)");
            cmd.Parameters.AddWithValue("actor", Actor(http));
            cmd.Parameters.AddWithValue("body", NpgsqlDbType.Jsonb, input.ToJsonString());
            try { return Results.Ok(new { id = (Guid)(await cmd.ExecuteScalarAsync(ct))! }); }
            catch (PostgresException ex) when (ex.SqlState == "42501") { return Results.Forbid(); }
            catch (PostgresException ex) when (ex.SqlState is "23505" or "P0002" or "40P01" or "40001")
            { return Results.Problem(statusCode: 409, detail: "Thông tin đã thay đổi hoặc bị trùng. Vui lòng tải lại."); }
            catch (PostgresException ex) when (ex.SqlState == "P0001")
            { return Results.Problem(statusCode: 409, detail: ex.MessageText); }
            catch (PostgresException ex) when (ex.SqlState.StartsWith("22") || ex.SqlState.StartsWith("23"))
            { return Results.Problem(statusCode: 400, detail: "Kiểm tra số ô, giá, vị trí và thông tin liên hệ."); }
        }).Produces(200).ProducesProblem(409);
    }
}

internal sealed class RentalExpiry(NpgsqlDataSource data, ILogger<RentalExpiry> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await using var cmd = data.CreateCommand("SELECT flow.expire_rentals()");
                await cmd.ExecuteNonQueryAsync(stoppingToken);
            }
            catch (NpgsqlException ex) { log.LogWarning("Rental expiration unavailable ({State})", ex.SqlState); }
        }
    }
}
