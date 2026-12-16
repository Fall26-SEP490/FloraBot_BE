using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using FloraBot.Api.Modules.Identity;
using FloraBot.Api.Modules.Notify;
using Microsoft.AspNetCore.DataProtection;
using Npgsql;
using NpgsqlTypes;

namespace FloraBot.Api.Modules.KioskOps;

public sealed record RentalActionResponse(Guid Id)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid[]? Ids { get; init; }
}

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
        }).Produces<JsonObject>()
          .WithDescription("Each unit includes managedByMe, true only when the current Operations Manager is assigned to that kiosk. Inventory visibility remains unchanged; use managedByMe to show ESP32 configuration actions.");

        group.MapPost("", async (JsonObject input, HttpContext http, NpgsqlDataSource data,
            IDataProtectionProvider protection, Esp32ProvisioningStore provisioning, CancellationToken ct) =>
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
            try
            {
                if (Field("action") == "add")
                {
                    if (!Guid.TryParse(Field("id"), out var typeId) || !int.TryParse(Field("count"), out var count))
                        return Results.BadRequest();
                    await using var connection = await data.OpenConnectionAsync(ct);
                    await using var transaction = await connection.BeginTransactionAsync(ct);
                    await using var add = new NpgsqlCommand("SELECT flow.create_manager_rental_stock(@actor,@type,@count)", connection, transaction);
                    add.Parameters.AddWithValue("actor", Actor(http));
                    add.Parameters.AddWithValue("type", typeId);
                    add.Parameters.AddWithValue("count", count);
                    var kiosks = (Guid[]?)await add.ExecuteScalarAsync(ct);
                    if (kiosks is not { Length: > 0 }) throw new InvalidOperationException("Warehouse creation returned no kiosks.");
                    if (provisioning.Enabled)
                        foreach (var kioskId in kiosks)
                            await provisioning.EnqueueAsync(connection, transaction, kioskId, Actor(http), ct);
                    await transaction.CommitAsync(ct);
                    return Results.Ok(new RentalActionResponse(kiosks[^1]) { Ids = kiosks });
                }
                await using var cmd = data.CreateCommand("SELECT flow.rental_action(@actor,@body)");
                cmd.Parameters.AddWithValue("actor", Actor(http));
                cmd.Parameters.AddWithValue("body", NpgsqlDbType.Jsonb, input.ToJsonString());
                return Results.Ok(new RentalActionResponse((Guid)(await cmd.ExecuteScalarAsync(ct))!));
            }
            catch (PostgresException ex) when (ex.SqlState == "42501") { return Results.Forbid(); }
            catch (PostgresException ex) when (ex.SqlState is "23505" or "P0002" or "40P01" or "40001")
            { return Results.Problem(statusCode: 409, detail: "Thông tin đã thay đổi hoặc bị trùng. Vui lòng tải lại."); }
            catch (PostgresException ex) when (ex.SqlState == "P0001")
            { return Results.Problem(statusCode: 409, detail: ex.MessageText); }
            catch (PostgresException ex) when (ex.SqlState.StartsWith("22") || ex.SqlState.StartsWith("23"))
            { return Results.Problem(statusCode: 400, detail: "Kiểm tra số ô, giá, vị trí và thông tin liên hệ."); }
        }).Produces<RentalActionResponse>(200).ProducesProblem(409)
          .WithDescription("When action=add, the response contains id (the final kiosk, for compatibility) and ids (every created kiosk). Each is assigned to the creating Operations Manager and queued for MQTT provisioning when enabled, in the same transaction. The assigned Manager can use the existing ESP32 configuration endpoints; downloading still requires reauthentication and completed MQTT provisioning.");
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
