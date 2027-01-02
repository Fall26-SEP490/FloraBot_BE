using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace FloraBot.Api.Tests;

public sealed class AreaAssignmentTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    [Fact]
    public async Task ManagerCanOnlyHoldOneAreaAndCanBeReplaced()
    {
        var db = factory.Services.GetRequiredService<NpgsqlDataSource>();
        var admin = Guid.NewGuid();
        var manager = Guid.NewGuid();
        var other = Guid.NewGuid();
        var replacement = Guid.NewGuid();
        var tech = Guid.NewGuid();
        var kiosk = Guid.NewGuid();
        var ids = new[] { Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid() }.Order().ToArray();
        await using var seed = db.CreateCommand("""
            INSERT INTO identity.users(id,email,password_hash,full_name,role)
            SELECT id,id::text||'@example.invalid','!test-only','Test',role FROM
            (VALUES (@admin,'ADMIN'),(@manager,'OPERATIONS_MANAGER'),(@other,'OPERATIONS_MANAGER'),(@replacement,'OPERATIONS_MANAGER'),(@tech,'TECHNICIAN')) AS actors(id,role);
            INSERT INTO kiosk_ops.management_areas(id,name,manager_id)
            VALUES (@a,@a::text,@other),(@b,@b::text,NULL),(@c,@c::text,@manager);
            INSERT INTO kiosk_ops.area_technicians VALUES (@a,@tech);
            INSERT INTO kiosk_ops.kiosks(id,code,name,address,region,hardware_id,mqtt_client_id,status,area_id)
            VALUES(@k,@k::text,'Test kiosk','Test address','HCM',@k::text,@k::text,'OFFLINE',@a);
            INSERT INTO kiosk_ops.manager_kiosks(manager_id,kiosk_id) VALUES(@other,@k);
            """);
        foreach (var (key, val) in new[] { ("admin",admin),("manager",manager),("other",other),("replacement",replacement),("tech",tech),
            ("a",ids[0]),("b",ids[1]),("c",ids[2]),("k",kiosk) }) seed.Parameters.AddWithValue(key, val);
        await seed.ExecuteNonQueryAsync();
        using var client = factory.CreateClient();
        const string path = "/api/kiosk-rentals";
        object Assign(Guid id, Guid owner, Guid? previous = null) => new
        {
            action = "area", id, name = id.ToString(), previousManagerId = previous, managerId = owner
        };
        client.DefaultRequestHeaders.Authorization = new("Bearer", factory.Token("OPERATIONS_MANAGER", userId: manager));
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync(path, Assign(ids[1], manager))).StatusCode);
        client.DefaultRequestHeaders.Authorization = new("Bearer", factory.Token("ADMIN", userId: admin));
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync(path, Assign(ids[1], manager))).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync(path, Assign(ids[0], manager, other))).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync(path,
            new { action = "area", name = Guid.NewGuid().ToString(), managerId = manager })).StatusCode);
        var name = "Test " + kiosk;
        (await client.PostAsJsonAsync(path, new { action = "area", id = ids[0], name, previousName = ids[0].ToString(),
            previousManagerId = other, managerId = other })).EnsureSuccessStatusCode();
        await using var read = db.CreateCommand("SELECT name FROM kiosk_ops.management_areas WHERE id=@id AND manager_id=@other");
        read.Parameters.AddWithValue("id", ids[0]);
        read.Parameters.AddWithValue("other", other);
        Assert.Equal(name, await read.ExecuteScalarAsync());
        (await client.PostAsJsonAsync(path, Assign(ids[0], replacement, other))).EnsureSuccessStatusCode();
        await using var check = db.CreateCommand("""
            SELECT 1 FROM kiosk_ops.manager_kiosks WHERE kiosk_id=@k AND manager_id=@m
            AND EXISTS(SELECT FROM kiosk_ops.area_technicians WHERE area_id=@a AND technician_id=@t)
            """);
        check.Parameters.AddWithValue("m", replacement);
        check.Parameters.AddWithValue("k", kiosk);
        check.Parameters.AddWithValue("a", ids[0]);
        check.Parameters.AddWithValue("t", tech);
        Assert.Equal(1, await check.ExecuteScalarAsync());
        var competing = await Task.WhenAll(client.PostAsJsonAsync(path, Assign(ids[1], other)),
            client.PostAsJsonAsync(path, new { action = "area", name = Guid.NewGuid().ToString(), managerId = other }));
        Assert.Single(competing, res => res.StatusCode == HttpStatusCode.OK);
        Assert.Single(competing, res => res.StatusCode == HttpStatusCode.Conflict);
        var extra = Guid.NewGuid();
        await using var legacy = db.CreateCommand("INSERT INTO kiosk_ops.management_areas(id,name,manager_id) VALUES(@id,@id::text,@m)");
        legacy.Parameters.AddWithValue("id", extra);
        legacy.Parameters.AddWithValue("m", manager);
        await legacy.ExecuteNonQueryAsync();
        Task<HttpResponseMessage> Remove(Guid area, Guid owner) =>
            client.PostAsJsonAsync(path, new { action = "unassignArea", id = area, previousName = area.ToString(), previousManagerId = owner });
        client.DefaultRequestHeaders.Authorization = new("Bearer", factory.Token("OPERATIONS_MANAGER", userId: manager));
        Assert.Equal(HttpStatusCode.Forbidden, (await Remove(extra, manager)).StatusCode);
        client.DefaultRequestHeaders.Authorization = new("Bearer", factory.Token("ADMIN", userId: admin));
        Assert.Equal(HttpStatusCode.Conflict, (await Remove(extra, other)).StatusCode);
        (await Remove(extra, manager)).EnsureSuccessStatusCode();
        Assert.False((await client.PostAsJsonAsync(path, new { action = "deleteArea", id = extra, previousName = extra.ToString() })).IsSuccessStatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await Remove(ids[0], other)).StatusCode);
        await using var reserve = db.CreateCommand("UPDATE kiosk_ops.kiosks SET warehouse_state='RESERVED' WHERE id=@k");
        reserve.Parameters.AddWithValue("k", kiosk);
        await reserve.ExecuteNonQueryAsync();
        Assert.Equal(HttpStatusCode.Conflict, (await Remove(ids[0], replacement)).StatusCode);
        Assert.Equal(1, await check.ExecuteScalarAsync());
        reserve.CommandText = "UPDATE kiosk_ops.kiosks SET warehouse_state='STOCK' WHERE id=@k";
        await reserve.ExecuteNonQueryAsync();
        (await Remove(ids[0], replacement)).EnsureSuccessStatusCode();
        Assert.Null(await check.ExecuteScalarAsync());
        await using var verify = db.CreateCommand("""
            SELECT 1 FROM kiosk_ops.management_areas WHERE id=@c AND manager_id=@manager
              AND EXISTS(SELECT FROM kiosk_ops.management_areas WHERE id=@extra AND manager_id IS NULL)
              AND EXISTS(SELECT FROM kiosk_ops.area_technicians WHERE area_id=@a AND technician_id=@tech)
            """);
        verify.Parameters.AddWithValue("c", ids[2]);
        verify.Parameters.AddWithValue("manager", manager);
        verify.Parameters.AddWithValue("extra", extra);
        verify.Parameters.AddWithValue("a", ids[0]);
        verify.Parameters.AddWithValue("tech", tech);
        Assert.Equal(1, await verify.ExecuteScalarAsync());
    }
}
