using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace FloraBot.Api.Tests;

public sealed class FlowIntegrationTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    [Fact]
    public async Task ServerTimeAndActorCannotBeOverridden()
    {
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", factory.Token());
        var response = await client.PostAsJsonAsync("/api/sellers/20000000-0000-0000-0000-000000000001/flows/update_product_price",
            new { p_product = "30000000-0000-0000-0000-000000000002", p_price = 417000, p_now = "2099-01-01", p_user = "10000000-0000-0000-0000-000000000001" });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }
    [Fact]
    public async Task FlowBusinessErrorIsMappedToConflict()
    {
        var seller = Guid.NewGuid();
        var actor = Guid.NewGuid();
        var product = Guid.NewGuid();
        using var scope = factory.Services.CreateScope();
        var data = scope.ServiceProvider.GetRequiredService<NpgsqlDataSource>();
        await using var setup = data.CreateCommand("""
            INSERT INTO identity.sellers(id,shop_name,phone,status,package_id,package_expires_at)
            VALUES(@seller,'Expired shop','0901234567','ACTIVE',@package,CURRENT_DATE-1);
            INSERT INTO identity.users(id,email,password_hash,full_name,role,seller_id)
            VALUES(@actor,@actor::text || '@example.invalid','!unprovisioned','Expired seller','SELLER',@seller);
            INSERT INTO catalog.flower_products(id,seller_id,name,price,shelf_life_hours,status)
            VALUES(@product,@seller,'Test bouquet',350000,48,'ACTIVE');
            """);
        setup.Parameters.AddWithValue("seller", seller);
        setup.Parameters.AddWithValue("actor", actor);
        setup.Parameters.AddWithValue("product", product);
        setup.Parameters.AddWithValue("package", Guid.Parse(CurrentMainKioskFixture.DefaultPackageId));
        await setup.ExecuteNonQueryAsync();

        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", factory.Token(userId: actor, sellerId: seller));
        var response = await client.PostAsJsonAsync($"/api/sellers/{seller}/flows/update_product_price", new { p_product = product, p_price = 417000 });
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Contains("Shop cần gói đang hoạt động", await response.Content.ReadAsStringAsync());
    }
    [Fact]
    public async Task AdminCanChangeCatalogWithAuditAttribution()
    {
        const string product = "30000000-0000-0000-0000-000000000002";
        const string route = "/api/sellers/20000000-0000-0000-0000-000000000001/flows/";
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", factory.Token("ADMIN"));
        var price = await client.PostAsJsonAsync(route + "update_product_price", new { p_product = product, p_price = 417000 });
        Assert.Equal(HttpStatusCode.OK, price.StatusCode);
        var status = await client.PostAsJsonAsync("/api/me/flows/set_product_status", new { productId = product, status = "ACTIVE" });
        Assert.Equal(HttpStatusCode.OK, status.StatusCode);
        using var scope = factory.Services.CreateScope();
        var data = scope.ServiceProvider.GetRequiredService<NpgsqlDataSource>();
        await using var check = data.CreateCommand("SELECT price=417000 AND status='ACTIVE' FROM catalog.flower_products WHERE id=@id");
        check.Parameters.AddWithValue("id", Guid.Parse(product));
        Assert.Equal(true, await check.ExecuteScalarAsync());
        await using var audit = data.CreateCommand("SELECT count(DISTINCT action) FROM notify.audit_logs WHERE actor_id='10000000-0000-0000-0000-000000000001' AND entity_id=@id AND action IN ('PRODUCT_PRICE_CHANGED','PRODUCT_STATUS_CHANGED')");
        audit.Parameters.AddWithValue("id", Guid.Parse(product));
        Assert.Equal(2L, await audit.ExecuteScalarAsync());
    }

    [Fact]
    public async Task SellerCannotChangeForeignProductStatus()
    {
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", factory.Token());
        var response = await client.PostAsJsonAsync("/api/me/flows/set_product_status",
            new { productId = "30000000-0000-0000-0000-000000000003", status = "ACTIVE" });
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task RegistrationStoresContactWithoutInventedEmailOrPassword()
    {
        using var client = factory.CreateClient();
        var phone = "09" + Random.Shared.Next(10000000, 99999999);
        var response = await client.PostAsJsonAsync("/api/sellers", new { shopName = "Tiệm kiểm thử", phone, area = "Thủ Đức", packageId = "20000000-0000-0000-0000-00000000000d" });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        using var scope = factory.Services.CreateScope();
        var data = scope.ServiceProvider.GetRequiredService<NpgsqlDataSource>();
        await using var check = data.CreateCommand("SELECT email IS NULL AND password_hash='!unprovisioned' FROM identity.users WHERE seller_id=@id");
        check.Parameters.AddWithValue("id", body.GetProperty("id").GetGuid());
        Assert.Equal(true, await check.ExecuteScalarAsync());
    }
    [Fact]
    public async Task OpenApiIsProducedFromActualEndpoints()
    {
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", factory.Token("ADMIN"));
        var response = await client.GetAsync("/openapi/v1.json");
        response.EnsureSuccessStatusCode();
        var document = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(document.GetProperty("paths").TryGetProperty("/api/sellers/{sellerId}/flows/update_product_price", out _));
        Assert.True(document.GetProperty("paths").TryGetProperty("/api/me/products", out _));
        Assert.True(document.GetProperty("paths").TryGetProperty("/api/me/kiosks/{kioskId}/slots", out _));
        var schema = document.GetProperty("components").GetProperty("schemas").GetProperty("UpdateProductPriceRequest");
        Assert.False(schema.GetProperty("properties").TryGetProperty("p_now", out _));
        var exportPath = Environment.GetEnvironmentVariable("EXPORT_OPENAPI_PATH");
        if (!string.IsNullOrEmpty(exportPath)) await File.WriteAllTextAsync(exportPath, document.GetRawText());
    }
}
