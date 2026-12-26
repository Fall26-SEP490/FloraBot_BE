using System.Security.Claims;
using System.Text.Json;
using FloraBot.Api.Infrastructure;
using Npgsql;

namespace FloraBot.Api.ReadModels;

public static class ScreenReadEndpoints
{
    public static void MapScreenReads(this WebApplication app)
    {
        app.MapAdminRevenueReports();
        foreach (var view in new[] { "v_admin_queue", "v_refund_queue", "v_revenue_daily", "v_platform_revenue", "v_ai_effectiveness" })
        {
            var safeView = view;
            app.MapGet("/api/admin/reports/" + view, async (int? page, int? pageSize, NpgsqlDataSource data, CancellationToken ct) =>
            {
                var paging = PageRequest.Create(page, pageSize);
                var rows = await QueryRows(data,
                    $"SELECT row_to_json(r) FROM (SELECT v.* FROM screen.{safeView} v ORDER BY to_jsonb(v)::text LIMIT @limit OFFSET @offset) r",
                    null, ct, paging.PageSize + 1, paging.Offset);
                return Results.Ok(paging.CreateResponse(rows));
            }).RequireAuthorization("Admin").Produces<PagedListResponse<JsonElement>>();
        }
        app.MapGet("/api/kiosks/{kioskId:guid}/catalog", async (Guid kioskId, int? page, int? pageSize, HttpContext http, NpgsqlDataSource data, CancellationToken ct) =>
        {
            if (http.User.FindFirstValue("kiosk_id") != kioskId.ToString()) return Results.Forbid();
            var paging = PageRequest.Create(page, pageSize);
            var rows = await QueryRows(data,
                "SELECT row_to_json(r) FROM (SELECT v.* FROM screen.v_kiosk_catalog v WHERE v.kiosk_id=@id ORDER BY v.slot_code,v.bouquet_id LIMIT @limit OFFSET @offset) r",
                kioskId, ct, paging.PageSize + 1, paging.Offset);
            return Results.Ok(paging.CreateResponse(rows));
        }).RequireAuthorization("Shopping").Produces<PagedListResponse<JsonElement>>();
        app.MapGet("/api/kiosks/{kioskId:guid}/catalog/items", async (Guid kioskId, int? page, int? pageSize, HttpContext http, NpgsqlDataSource data, CancellationToken ct) =>
        {
            if (http.User.FindFirstValue("kiosk_id") != kioskId.ToString()) return Results.Forbid();
            var paging = PageRequest.Create(page, pageSize);
            await using var command = data.CreateCommand("""
                SELECT c.bouquet_id,c.name,c.gia,c.slot_code,c.shop_name,
                  (SELECT a.file_url FROM notify.attachments a
                   WHERE a.owner_service='catalog' AND a.owner_type='flower_product'
                     AND a.owner_id=c.product_id AND a.phase='PRODUCT' AND NOT a.is_hidden
                   ORDER BY a.is_cover DESC,a.sort_order,a.created_at,a.id LIMIT 1), c.tags
                FROM screen.v_kiosk_catalog c
                WHERE c.kiosk_id=@id
                ORDER BY c.slot_code,c.bouquet_id LIMIT @limit OFFSET @offset
                """);
            command.Parameters.AddWithValue("id", kioskId);
            command.Parameters.AddWithValue("limit", paging.PageSize + 1);
            command.Parameters.AddWithValue("offset", paging.Offset);
            await using var reader = await command.ExecuteReaderAsync(ct);
            var items = new List<KioskCatalogResponse>();
            while (await reader.ReadAsync(ct)) items.Add(new(reader.GetGuid(0), reader.GetString(1), reader.GetInt64(2), reader.GetString(3), reader.GetString(4), reader.IsDBNull(5) ? null : reader.GetString(5), reader.GetFieldValue<string[]>(6)));
            http.Response.Headers.CacheControl = "no-store";
            return Results.Ok(paging.CreateResponse(items));
        }).RequireAuthorization("Shopping").Produces<PagedListResponse<KioskCatalogResponse>>();
    }
    private static async Task<List<JsonElement>> QueryRows(NpgsqlDataSource data, string sql, Guid? id, CancellationToken ct,
        int? limit = null, int? offset = null)
    {
        await using var command = data.CreateCommand(sql);
        if (id is not null) command.Parameters.AddWithValue("id", id.Value);
        if (limit is not null) command.Parameters.AddWithValue("limit", limit.Value);
        if (offset is not null) command.Parameters.AddWithValue("offset", offset.Value);
        await using var reader = await command.ExecuteReaderAsync(ct);
        var rows = new List<JsonElement>();
        while (await reader.ReadAsync(ct)) rows.Add(JsonSerializer.Deserialize<JsonElement>(reader.GetString(0)));
        return rows;
    }
}
