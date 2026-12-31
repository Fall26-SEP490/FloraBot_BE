using Microsoft.AspNetCore.TestHost;
using System.Net;
using System.Net.Http.Json;
using FloraBot.Api.Modules.KioskOps;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace FloraBot.Api.Tests;

public sealed class InstallationSensorTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    [Fact]
    public async Task OnlyAssignedStaffCanCommissionTheCorrectSlotDuringInstallation()
    {
        var data = factory.Services.GetRequiredService<NpgsqlDataSource>();
        var tech = Guid.NewGuid();
        var manager = Guid.NewGuid();
        var otherTech = Guid.NewGuid();
        var otherManager = Guid.NewGuid();
        var job = Guid.NewGuid();
        var slot = Guid.NewGuid();
        var kiosk = Guid.NewGuid();
        await using var seed = data.CreateCommand("""
            INSERT INTO identity.users(id,email,password_hash,full_name,role)
            SELECT id,id::text||'@example.invalid','!test-only','Test',role
            FROM (VALUES (@tech,'TECHNICIAN'),(@otherTech,'TECHNICIAN'),(@manager,'OPERATIONS_MANAGER'),
                (@otherManager,'OPERATIONS_MANAGER'),(@customer,'CUSTOMER')) AS actors(id,role);
            INSERT INTO kiosk_ops.management_areas(id,name,manager_id) VALUES(@area,@area::text,@manager);
            INSERT INTO kiosk_ops.area_technicians(area_id,technician_id) VALUES(@area,@tech),(@area,@otherTech);
            INSERT INTO kiosk_ops.kiosks(id,code,name,address,region,hardware_id,mqtt_client_id,status,area_id)
            VALUES(@kiosk,@kiosk::text,'Test kiosk','Test address','HCM',@kiosk::text,@kiosk::text,'OFFLINE',@area);
            INSERT INTO kiosk_ops.manager_kiosks(manager_id,kiosk_id) VALUES(@manager,@kiosk);
            INSERT INTO kiosk_ops.slots(id,kiosk_id,slot_code,zone,relay_channel,status)
            VALUES(@slot,@kiosk,'S01','PREORDER',1,'FREE');
            INSERT INTO kiosk_ops.kiosk_applications(id,customer_id,annual_fee,shop_name,phone,contact_email,installation_address,
                latitude,longitude,bank_name,bank_holder,bank_account_no_enc,status,
                assigned_technician_id,assigned_kiosk_id,scheduled_date,time_window)
            VALUES(@job,@customer,20000,'Test shop','0901234567',@customer::text||'@example.invalid','Test address',
                10.8,106.7,'TEST','TEST','test-only-placeholder','INSTALLING',@tech,@kiosk,CURRENT_DATE,'09:00 - 12:00');
            """);
        seed.Parameters.AddWithValue("tech", tech);
        seed.Parameters.AddWithValue("otherTech", otherTech);
        seed.Parameters.AddWithValue("manager", manager);
        seed.Parameters.AddWithValue("otherManager", otherManager);
        seed.Parameters.AddWithValue("job", job);
        seed.Parameters.AddWithValue("slot", slot);
        seed.Parameters.AddWithValue("kiosk", kiosk);
        foreach (var name in new[] { "area", "customer" })
            seed.Parameters.AddWithValue(name, Guid.NewGuid());
        await seed.ExecuteNonQueryAsync();

        using var server = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.AddSingleton(new DeviceKeyRing(new Dictionary<string, byte[]> { [kiosk.ToString()] = new byte[32] }))));
        using var client = server.CreateClient();
        void Login(string role, Guid id) => client.DefaultRequestHeaders.Authorization = new("Bearer", factory.Token(role, userId: id));
        var staff = $"/api/staff/kiosk-installations/{job}/sensors";
        var ops = $"/api/operations/kiosk-applications/{job}/sensors";
        var valid = new UpdateSensorCapabilityRequest(true, true, true);
        var retry = new ManualUnlockRetryEnrollmentRequest(true, true);
        var staffRetry = $"{staff}/{slot}/manual-unlock-retry";
        var opsRetry = $"{ops}/{slot}/manual-unlock-retry";
        Login("TECHNICIAN", otherTech);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PutAsJsonAsync(staffRetry, retry)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(staff)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PutAsJsonAsync($"{staff}/{slot}", valid)).StatusCode);
        Login("OPERATIONS_MANAGER", otherManager);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync(opsRetry, retry)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(ops)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync($"{ops}/{slot}", valid)).StatusCode);
        Login("TECHNICIAN", tech);
        Assert.False(Assert.Single((await client.GetFromJsonAsync<InstallationSensor[]>(staff))!).Enabled);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PutAsJsonAsync($"{staff}/{slot}", valid with { DoorVerified = false })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PutAsJsonAsync($"{staff}/{Guid.NewGuid()}", valid)).StatusCode);
        (await client.PutAsJsonAsync($"{staff}/{slot}", valid)).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PutAsJsonAsync(staffRetry, retry with { FirmwareVerified = false })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PutAsJsonAsync(staffRetry, retry)).StatusCode);
        await using var online = data.CreateCommand("UPDATE kiosk_ops.kiosks SET status='ONLINE', last_heartbeat_at=now() WHERE id=@id");
        online.Parameters.AddWithValue("id", kiosk);
        await online.ExecuteNonQueryAsync();
        (await client.PutAsJsonAsync(staffRetry, retry)).EnsureSuccessStatusCode();
        Assert.True(Assert.Single((await client.GetFromJsonAsync<InstallationSensor[]>(staff))!).SupportsManualRetry);
        await using var report = data.CreateCommand("UPDATE kiosk_ops.kiosk_applications SET status='AWAITING_HANDOVER' WHERE id=@job");
        report.Parameters.AddWithValue("job", job);
        await report.ExecuteNonQueryAsync();
        var disable = new ManualUnlockRetryEnrollmentRequest(false, false);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PutAsJsonAsync(staffRetry, disable)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PutAsJsonAsync($"{staff}/{slot}", valid)).StatusCode);
        Assert.True(Assert.Single((await client.GetFromJsonAsync<InstallationSensor[]>(staff))!).Enabled);
        Login("OPERATIONS_MANAGER", manager);
        Assert.True(Assert.Single((await client.GetFromJsonAsync<InstallationSensor[]>(ops))!).Enabled);
        (await client.PutAsJsonAsync(opsRetry, disable)).EnsureSuccessStatusCode();
        Assert.False(Assert.Single((await client.GetFromJsonAsync<InstallationSensor[]>(ops))!).SupportsManualRetry);
        (await client.PutAsJsonAsync(opsRetry, retry)).EnsureSuccessStatusCode();
        (await client.PutAsJsonAsync($"{ops}/{slot}", valid)).EnsureSuccessStatusCode();
        // Re-saving an unchanged sensor configuration preserves the firmware verification.
        Assert.True(Assert.Single((await client.GetFromJsonAsync<InstallationSensor[]>(ops))!).SupportsManualRetry);
        report.CommandText = "UPDATE kiosk_ops.kiosk_applications SET status='ACTIVE' WHERE id=@job";
        await report.ExecuteNonQueryAsync();
        Assert.Equal(HttpStatusCode.NotFound, (await client.PutAsJsonAsync(opsRetry, retry)).StatusCode);
    }
}
