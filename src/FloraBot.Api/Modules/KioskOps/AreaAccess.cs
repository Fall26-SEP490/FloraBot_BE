using Npgsql;

namespace FloraBot.Api.Modules.KioskOps;

internal static class AreaAccess
{
    internal static async Task<bool> CanAssignAsync(NpgsqlDataSource data, Guid manager, Guid technician,
        CancellationToken ct, Guid? kiosk = null, Guid? task = null, Guid? termination = null)
    {
        await using var cmd = data.CreateCommand("""
            SELECT EXISTS (
                SELECT FROM kiosk_ops.manager_kiosks k
                JOIN identity.users u ON u.id=@tech AND u.role='TECHNICIAN' AND u.status='ACTIVE'
                WHERE k.manager_id=@manager AND u.id IN (SELECT * FROM flow.manager_team(@manager))
                AND k.kiosk_id=coalesce(@kiosk, (SELECT kiosk_id FROM kiosk_ops.staff_tasks WHERE id=@task),
                    (SELECT kiosk_id FROM kiosk_ops.kiosk_terminations WHERE id=@termination)))
            """);
        cmd.Parameters.AddWithValue("manager", manager);
        cmd.Parameters.AddWithValue("tech", technician);
        cmd.Parameters.AddWithValue("kiosk", NpgsqlTypes.NpgsqlDbType.Uuid, (object?)kiosk ?? DBNull.Value);
        cmd.Parameters.AddWithValue("task", NpgsqlTypes.NpgsqlDbType.Uuid, (object?)task ?? DBNull.Value);
        cmd.Parameters.AddWithValue("termination", NpgsqlTypes.NpgsqlDbType.Uuid, (object?)termination ?? DBNull.Value);
        return await cmd.ExecuteScalarAsync(ct) is true;
    }

    internal static async Task CheckAsync(HttpContext http, RequestDelegate next)
    {
        if (!http.User.IsInRole("OPERATIONS_MANAGER") ||
            !http.Request.Path.StartsWithSegments("/api/operations", out var rest))
        {
            await next(http);
            return;
        }
        var parts = rest.Value?.Trim('/').Split('/') ?? [];
        if (parts.Length < 2 || !Guid.TryParse(parts[1], out var id))
        {
            await next(http);
            return;
        }
        var resource = parts[0].ToLowerInvariant();
        var target = resource switch
        {
            "kiosks" => "SELECT @id::uuid",
            "kiosk-applications" => "SELECT 1 WHERE @id IN (SELECT * FROM flow.area_applications(@actor))",
            "technicians" => "SELECT 1 WHERE @id IN (SELECT * FROM flow.manager_team(@actor))",
            "kiosk-termination-requests" => "SELECT kiosk_id FROM kiosk_ops.kiosk_terminations WHERE id=@id",
            _ => null
        };
        if (target is not null)
        {
            var db = http.RequestServices.GetRequiredService<NpgsqlDataSource>();
            await using var cmd = db.CreateCommand(
                resource is "kiosk-applications" or "technicians" ? target :
                $"SELECT 1 FROM kiosk_ops.manager_kiosks WHERE kiosk_id=({target}) AND manager_id=@actor");
            cmd.Parameters.AddWithValue("id", id);
            cmd.Parameters.AddWithValue("actor", Guid.Parse(http.User.FindFirst("sub")!.Value));
            if (await cmd.ExecuteScalarAsync(http.RequestAborted) is null)
            {
                http.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }
        }
        await next(http);
    }
}
