using Npgsql;

namespace FloraBot.Api.ReadModels;

public sealed record WebCatalogItem(Guid ProductId, Guid SellerId, string ShopName, string Name, string? Description, long Price, Guid KioskId, string KioskName, string Address, string? Zone, string? Photo, Guid[] Bouquets, bool PreorderAvailable, string[]? Tags = null, bool PreorderFull = false);
public sealed record WebCatalogPage(List<WebCatalogItem> Items, int Page, bool HasMore);
public static class WebCatalog
{
    public static void MapWebCatalog(this WebApplication app)
    {
        app.MapGet("/api/shop/catalog", async (int? page, string? search, bool? availablePreorderOnly, NpgsqlDataSource source, HttpContext http, CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            const int pageSize = 100;
            var number = page ?? 1; if (number is < 1 or > 100000 || search?.Length > 100) return Results.BadRequest();
            await using var command = source.CreateCommand("""
                WITH available_kiosks AS MATERIALIZED (
                    SELECT k.id, k.seller_id, a.is_available,
                           bool_or(a.is_available) OVER (PARTITION BY k.seller_id) AS shop_available
                    FROM kiosk_ops.kiosks k
                    CROSS JOIN LATERAL flow.get_kiosk_preorder_availability(k.id) a
                    WHERE a.status_code IN ('AVAILABLE','CAPACITY_EXHAUSTED')
                      AND EXISTS (SELECT FROM kiosk_ops.slots s WHERE s.kiosk_id=k.id
                          AND s.zone='PREORDER' AND flow.slot_sellable(s.id,k.seller_id))
                )
                SELECT v.product_id, v.seller_id, v.shop_name, v.name, v.description, v.price,
                       v.kiosk_id, v.kiosk_name, v.address,
                       (SELECT CASE WHEN bool_or(sl.zone = 'PREORDER') THEN 'PREORDER' END
                        FROM kiosk_ops.slots sl
                        WHERE sl.kiosk_id = v.kiosk_id AND sl.current_seller_id = v.seller_id
                          AND flow.slot_sellable(sl.id, v.seller_id) AND (sl.zone IS NULL OR sl.zone = 'PREORDER')),
                       v.photo, v.bouquets, COALESCE(fp.quantity > 0, false),
                       COALESCE(fp.tags, ARRAY[]::text[]), NOT a.shop_available
                FROM screen.v_web_catalog v
                JOIN available_kiosks a ON a.id=v.kiosk_id AND a.seller_id=v.seller_id
                LEFT JOIN catalog.flower_products fp ON fp.id = v.product_id AND fp.seller_id = v.seller_id
                WHERE (v.name ILIKE @search OR v.shop_name ILIKE @search OR v.kiosk_name ILIKE @search)
                  AND (NOT @available_preorder_only OR (fp.quantity > 0 AND a.is_available))
                  ORDER BY v.name, v.product_id, a.is_available DESC, v.kiosk_id LIMIT @limit OFFSET @offset
                """);
            command.Parameters.AddWithValue("available_preorder_only", availablePreorderOnly == true);
            command.Parameters.AddWithValue("search", "%" + (search?.Trim() ?? "") + "%");
            command.Parameters.AddWithValue("limit", pageSize + 1);
            command.Parameters.AddWithValue("offset", (number - 1) * pageSize);
            await using var reader = await command.ExecuteReaderAsync(ct); var items = new List<WebCatalogItem>();
            while (await reader.ReadAsync(ct)) items.Add(new(reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2), reader.GetString(3), reader.IsDBNull(4) ? null : reader.GetString(4), reader.GetInt64(5), reader.GetGuid(6), reader.GetString(7), reader.GetString(8), reader.IsDBNull(9) ? null : reader.GetString(9), reader.IsDBNull(10) ? null : reader.GetString(10), reader.GetFieldValue<Guid[]>(11), reader.GetBoolean(12), reader.GetFieldValue<string[]>(13), reader.GetBoolean(14)));
            return Results.Ok(new WebCatalogPage(items.Take(pageSize).ToList(), number, items.Count > pageSize));
        }).AllowAnonymous().Produces<WebCatalogPage>()
          .WithDescription("Mỗi trang trả tối đa 100 dòng; preorderAvailable cho biết mẫu còn hàng tại shop. availablePreorderOnly lọc thêm theo sức chứa của kiosk.");
    }
}
