using System.Security.Claims;
using Npgsql;

namespace FloraBot.Api.Modules.KioskOps;

public sealed record InstallationSensor(Guid SlotId, string SlotCode, bool DoorVerified,
    bool PresenceVerified, bool Enabled, bool SupportsManualRetry);

internal sealed record InstallationScope(Guid ApplicationId, bool Technician);

public sealed partial class SlotMaintenanceService
{
    // Recheck the current assignment under lock in the same transaction as the sensor write.
    internal static async Task<Guid?> InstallationKioskAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, InstallationScope scope, Guid actor, bool writing, CancellationToken ct)
    {
        var assignment = scope.Technician
            ? """
              AND a.assigned_technician_id = @actor AND u.role = 'TECHNICIAN'
              AND (k.area_id IS NULL OR EXISTS (
                  SELECT 1 FROM kiosk_ops.area_technicians t
                  WHERE t.area_id=k.area_id AND t.technician_id=@actor FOR SHARE))
              AND (NOT @writing OR a.status='INSTALLING')
              """
            : """
              AND u.role='OPERATIONS_MANAGER'
              AND ((k.area_id IS NOT NULL AND EXISTS (
                  SELECT 1 FROM kiosk_ops.management_areas m
                  WHERE m.id=k.area_id AND m.manager_id=@actor FOR SHARE))
                OR (k.area_id IS NULL AND EXISTS (
                  SELECT 1 FROM kiosk_ops.manager_kiosks m
                  WHERE m.kiosk_id=k.id AND m.manager_id=@actor FOR SHARE)))
              """;
        await using var cmd = new NpgsqlCommand($"""
            SELECT k.id FROM kiosk_ops.kiosk_applications a
            JOIN kiosk_ops.kiosks k ON k.id=a.assigned_kiosk_id
            JOIN identity.users u ON u.id=@actor AND u.status='ACTIVE'
            WHERE a.id=@application AND a.status IN ('INSTALLING','AWAITING_HANDOVER')
            {assignment}
            FOR SHARE OF a,k,u
            """, connection, transaction);
        cmd.Parameters.AddWithValue("application", scope.ApplicationId);
        cmd.Parameters.AddWithValue("actor", actor);
        cmd.Parameters.AddWithValue("writing", writing);
        return await cmd.ExecuteScalarAsync(ct) as Guid?;
    }

    internal async Task<IResult> InstallationSensorsAsync(InstallationScope scope, Guid actor, CancellationToken ct)
    {
        await using var connection = await data.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        var kiosk = await InstallationKioskAsync(connection, transaction, scope, actor, false, ct);
        if (kiosk is null) return Results.NotFound();
        await using var cmd = new NpgsqlCommand("""
            SELECT s.id,s.slot_code,coalesce(c.door_verified,false),coalesce(c.presence_verified,false),
                   coalesce(c.enabled,false),coalesce(c.supports_manual_retry,false)
            FROM kiosk_ops.slots s LEFT JOIN kiosk_ops.slot_sensor_capabilities c
              ON c.slot_id=s.id AND c.kiosk_id=s.kiosk_id AND c.relay_channel=s.relay_channel
            WHERE s.kiosk_id=@kiosk ORDER BY s.slot_code
            """, connection, transaction);
        cmd.Parameters.AddWithValue("kiosk", kiosk.Value);
        var rows = new List<InstallationSensor>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            rows.Add(new(reader.GetGuid(0), reader.GetString(1), reader.GetBoolean(2), reader.GetBoolean(3),
                reader.GetBoolean(4), reader.GetBoolean(5)));
        return Results.Ok(rows);
    }
}

internal static class InstallationSensorEndpoints
{
    internal static void MapInstallationSensors(this WebApplication app)
    {
        foreach (var technician in new[] { true, false })
        {
            var prefix = technician ? "/api/staff/kiosk-installations" : "/api/operations/kiosk-applications";
            var group = app.MapGroup(prefix + "/{id:guid}/sensors")
                .RequireAuthorization(technician ? "Technician" : "OperationsManager").WithTags("KioskOnboarding");
            group.MapPut("/{slotId:guid}/manual-unlock-retry", (Guid id, Guid slotId,
                ManualUnlockRetryEnrollmentRequest input, HttpContext http, NpgsqlDataSource data,
                DotNetCore.CAP.ICapPublisher publisher, ILoggerFactory loggerFactory, CancellationToken ct) =>
                ManualUnlockRetryEnrollment.UpdateAsync(Guid.Empty, slotId, input, http, data, publisher,
                    loggerFactory, ct, new InstallationScope(id, technician)))
                .Produces<SlotSensorCapabilityResponse>().Produces(404).ProducesProblem(400).ProducesProblem(409);
            group.MapGet("", async (Guid id, HttpContext http, SlotMaintenanceService service, CancellationToken ct) =>
            {
                http.Response.Headers.CacheControl = "no-store";
                if (!Guid.TryParse(http.User.FindFirstValue("sub"), out var actor)) return Results.Unauthorized();
                return await service.InstallationSensorsAsync(new(id, technician), actor, ct);
            }).Produces<InstallationSensor[]>().Produces(404);
            group.MapPut("/{slotId:guid}", async (Guid id, Guid slotId, UpdateSensorCapabilityRequest input,
                HttpContext http, SlotMaintenanceService service, CancellationToken ct) =>
            {
                if (!Guid.TryParse(http.User.FindFirstValue("sub"), out var actor)) return Results.Unauthorized();
                if (!input.Enabled || !input.DoorVerified || !input.PresenceVerified)
                    return Results.Problem(statusCode:400, detail:"Hãy kiểm tra cả hai cảm biến trước khi bật giám sát.");
                return await service.UpdateSensorCapabilityAsync(Guid.Empty, slotId, actor, input, ct,
                    installation: new(id, technician));
            }).Produces<SlotSensorCapabilityResponse>().Produces(404).ProducesProblem(400).ProducesProblem(409);
        }
    }
}
