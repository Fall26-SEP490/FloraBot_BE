using System.Security.Claims;
using FloraBot.Api.Data;
using FloraBot.Api.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace FloraBot.Api.Modules.Catalog;

public static class CatalogReadEndpoints
{
    public static void MapCatalogReads(this WebApplication app)
    {
        app.MapGet("/api/me/products", async (int? page, int? pageSize, FloraDbContext db, HttpContext http, CancellationToken ct) =>
        {
            if (!Guid.TryParse(http.User.FindFirstValue("seller_id"), out var sellerId)) return Results.Forbid();
            var paging = PageRequest.Create(page, pageSize);
            var rows = await db.FlowerProducts.AsNoTracking().Where(x => x.SellerId == sellerId)
                .OrderBy(x => x.Name).ThenBy(x => x.Id)
                .Skip(paging.Offset).Take(paging.PageSize + 1)
                .Select(x => new ProductResponse(x.Id, x.Name, x.Description, x.Price, x.Tags, x.Status, x.InventoryKind == "ARTIFICIAL" ? null : x.ShelfLifeHours, x.InventoryKind, x.LengthCm, x.WidthCm, x.HeightCm, x.Quantity))
                .ToListAsync(ct);
            return Results.Ok(paging.CreateResponse(rows));
        }).RequireAuthorization("Seller").Produces<PagedListResponse<ProductResponse>>()
          .WithSummary("Danh sách mẫu hoa và tồn bó tại shop")
          .WithDescription("Dùng page (mặc định 1) và pageSize (mặc định 25, tối đa 100). quantity là số bó còn tại shop; không bao gồm các bó đã nạp trong kiosk và không được tính từ số ô tủ.");
    }
}
