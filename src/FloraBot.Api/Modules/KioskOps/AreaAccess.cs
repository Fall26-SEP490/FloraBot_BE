using Npgsql;

namespace FloraBot.Api.Modules.KioskOps;

internal static class AreaAccess
{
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
            "technicians" => "SELECT 1 WHERE NOT EXISTS(SELECT FROM kiosk_ops.management_areas) OR EXISTS(SELECT FROM kiosk_ops.area_technicians t JOIN kiosk_ops.management_areas a ON a.id=t.area_id WHERE a.manager_id=@actor AND t.technician_id=@id)",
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
