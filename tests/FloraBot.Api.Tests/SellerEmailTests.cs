using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DotNetCore.CAP;
using FloraBot.Api.Infrastructure;
using FloraBot.Api.Modules.Identity;
using FloraBot.Api.Modules.Notify;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.AspNetCore.Hosting;
using Npgsql;
using StackExchange.Redis;

namespace FloraBot.Api.Tests;

public sealed class SellerEmailTests(ApiFactory factory) : IClassFixture<ApiFactory>, IAsyncLifetime
{
    public Task InitializeAsync() => AnnualPackageFixture.EnsureAsync(factory);
    public Task DisposeAsync() => Task.CompletedTask;

    private NpgsqlDataSource Data => factory.Services.GetRequiredService<NpgsqlDataSource>();
    private IConnectionMultiplexer Redis => factory.Services.GetRequiredService<IConnectionMultiplexer>();
    private static EmailSettings Settings(string provider = "Brevo") => EmailSettings.Load(new ConfigurationBuilder().AddInMemoryCollection(
        new Dictionary<string, string?> { ["EMAIL_PROVIDER"] = provider, ["EMAIL_SENDER"] = "sender@example.test", ["BREVO_API_KEY"] = "fake" }).Build(), false);

    private async Task<(Guid Seller, Guid User)> FixtureAsync(bool email = true, string status = "APPROVED")
    {
        var seller = Guid.NewGuid(); var user = Guid.NewGuid();
        await using var command = Data.CreateCommand("""
            INSERT INTO identity.sellers(id,shop_name,phone,status,package_id)
            VALUES(@seller,'Tiệm Hoa Thử','0902223344',@status,'20000000-0000-0000-0000-00000000aa17');
            INSERT INTO identity.users(id,email,phone,password_hash,full_name,role,seller_id)
            VALUES(@user,CASE WHEN @email THEN @user::text || '@example.test' ELSE NULL END,@user::text,'!unprovisioned','Chủ shop','SELLER',@seller);
            """);
        command.Parameters.AddWithValue("seller", seller); command.Parameters.AddWithValue("user", user);
        command.Parameters.AddWithValue("email", email); command.Parameters.AddWithValue("status", status);
        await command.ExecuteNonQueryAsync();
        return (seller, user);
    }

    [Fact]
    public async Task ApprovalEndpointPublishesOnlyIdsOnceAndUnauthorizedRequestDoesNotPublish()
    {
        var fixture = await FixtureAsync(status: "PENDING");
        using var client = factory.CreateClient();
        var input = new { p_seller = fixture.Seller, p_package = Guid.Parse("20000000-0000-0000-0000-00000000aa17") };
        client.DefaultRequestHeaders.Authorization = new("Bearer", factory.Token());
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync("/api/admin/flows/approve_seller", input)).StatusCode);
        Assert.Empty(await EventsAsync(fixture.Seller));
        client.DefaultRequestHeaders.Authorization = new("Bearer", factory.Token("ADMIN"));
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync("/api/admin/flows/approve_seller", input)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync("/api/admin/flows/approve_seller", input)).StatusCode);
        var payload = Assert.Single(await EventsAsync(fixture.Seller));
        Assert.Equal(SellerEmailEvents.Approval, payload.GetProperty("kind").GetString());
        Assert.Equal(fixture.Seller, payload.GetProperty("seller_id").GetGuid());
        Assert.DoesNotContain("@", payload.GetRawText());
        Assert.DoesNotContain("Tiệm", payload.GetRawText());
    }

    [Fact]
    public async Task RolledBackApprovalDoesNotPersistEmailOrSellerApproval()
    {
        var fixture = await FixtureAsync(status: "PENDING");
        using var scope = factory.Services.CreateScope();
        var publisher = scope.ServiceProvider.GetRequiredService<ICapPublisher>();
        await using var connection = await Data.OpenConnectionAsync();
        using var outbox = await connection.BeginTransactionAsync(publisher);
        var transaction = (NpgsqlTransaction)outbox.DbTransaction!;
        var watermark = await TransactionChanges.WatermarkAsync(connection, transaction, default);
        await using var command = new NpgsqlCommand("SELECT flow.approve_seller(@seller,'10000000-0000-0000-0000-000000000001','20000000-0000-0000-0000-00000000aa17')", connection, transaction);
        command.Parameters.AddWithValue("seller", fixture.Seller);
        await command.ExecuteNonQueryAsync();
        await DomainChanges.PublishAsync(connection, transaction, publisher, watermark, default);
        await outbox.RollbackAsync();
        Assert.Empty(await EventsAsync(fixture.Seller));
        await using var check = Data.CreateCommand("SELECT status FROM identity.sellers WHERE id=@id");
        check.Parameters.AddWithValue("id", fixture.Seller);
        Assert.Equal("PENDING", await check.ExecuteScalarAsync());
    }

    [Fact]
    public async Task RecipientLookupExcludesOtherShopAndInactiveAccountsAndCanRecoverAfterProvisioning()
    {
        var fixture = await FixtureAsync(email: false);
        var other = await FixtureAsync();
        var reader = new SellerEmailReader(Data);
        var message = new SellerEmailRequested(fixture.Seller, SellerEmailEvents.Approval);
        await Assert.ThrowsAsync<InvalidOperationException>(() => reader.ReadAsync(message, default));
        await using var update = Data.CreateCommand("UPDATE identity.users SET email=@email WHERE id=@id");
        update.Parameters.AddWithValue("email", fixture.User + "@example.test"); update.Parameters.AddWithValue("id", fixture.User);
        await update.ExecuteNonQueryAsync();
        var content = await reader.ReadAsync(message, default);
        Assert.NotNull(content);
        Assert.Equal(fixture.User, Assert.Single(content.Recipients).UserId);
        Assert.DoesNotContain(other.User.ToString(), content.Text);
        update.CommandText = "UPDATE identity.users SET status='LOCKED' WHERE id=@id";
        await update.ExecuteNonQueryAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => reader.ReadAsync(message, default));
        update.CommandText = "UPDATE identity.sellers SET status='CLOSED' WHERE id=@seller";
        update.Parameters.AddWithValue("seller", fixture.Seller);
        await update.ExecuteNonQueryAsync();
        Assert.Null(await reader.ReadAsync(message, default));
    }

    [Fact]
    public async Task PaidSubscriptionUsesSourceAmountAndPeriodAndRejectsForeignSeller()
    {
        var fixture = await FixtureAsync();
        var subscription = Guid.NewGuid();
        var payment = Guid.NewGuid();
        await using var command = Data.CreateCommand("""
            INSERT INTO identity.subscriptions(id,seller_id,package_id,period_from,period_to,price,status)
            VALUES(@subscription,@seller,'20000000-0000-0000-0000-00000000aa17',
                   CURRENT_DATE,(CURRENT_DATE+interval '1 year')::date,4800000,'PENDING_PAYMENT');
            INSERT INTO payment.payments(id,seller_id,subscription_id,kind,purpose,gateway,idempotency_key,amount,status)
            VALUES(@payment,@seller,@subscription,'CHARGE','SUBSCRIPTION','MANUAL',@payment::text,4800000,'PENDING');
            UPDATE identity.subscriptions SET payment_id=@payment WHERE id=@subscription;
            """);
        command.Parameters.AddWithValue("seller", fixture.Seller);
        command.Parameters.AddWithValue("payment", payment);
        command.Parameters.AddWithValue("subscription", subscription);
        await command.ExecuteNonQueryAsync();
        var reader = new SellerEmailReader(Data);
        var message = new SellerEmailRequested(fixture.Seller, SellerEmailEvents.Receipt, subscription);
        await Assert.ThrowsAsync<InvalidOperationException>(() => reader.ReadAsync(message, default));
        command.CommandText = "SELECT flow.subscription_paid(@subscription,@txn)";
        command.Parameters.AddWithValue("txn", Guid.NewGuid().ToString());
        await command.ExecuteNonQueryAsync();
        var content = await reader.ReadAsync(message, default);
        Assert.NotNull(content);
        Assert.Contains("4.800.000 đ", content.Text);
        Assert.Contains(subscription.ToString(), content.Text);
        Assert.Contains("đến trước ngày", content.Text);
        var other = await FixtureAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => reader.ReadAsync(message with { SellerId = other.Seller }, default));
    }

    [Fact]
    public async Task SubscriberDeduplicatesRecipientsAndDoesNotMarkFailedDeliveryAccepted()
    {
        var fixture = await FixtureAsync();
        var settings = Settings();
        using var handler = new Provider();
        using var http = new HttpClient(handler);
        var delivery = new EmailDelivery(Redis, Data, new TransactionalEmailSender(http, settings));
        var subscriber = new SellerEmailSubscriber(settings, new SellerEmailReader(Data), delivery, Data, NullLogger<SellerEmailSubscriber>.Instance);
        var message = new SellerEmailRequested(fixture.Seller, SellerEmailEvents.Approval);
        handler.Fail = true;
        await Assert.ThrowsAsync<EmailUnavailableException>(() => subscriber.HandleAsync(message));
        var deliveryId = $"approval:{fixture.Seller}:{fixture.User}";
        Assert.False(await Redis.GetDatabase().KeyExistsAsync(delivery.Key(deliveryId) + ":accepted"));
        handler.Fail = false;
        await subscriber.HandleAsync(message);
        await subscriber.HandleAsync(message);
        Assert.Equal(2, handler.Calls);
        Assert.Equal(fixture.User + "@example.test", handler.Recipient);
        Assert.True(await Redis.GetDatabase().KeyExistsAsync(delivery.Key(deliveryId) + ":accepted"));
        var disabled = new SellerEmailSubscriber(Settings("Disabled"), new SellerEmailReader(Data), delivery, Data, NullLogger<SellerEmailSubscriber>.Instance);
        await disabled.HandleAsync(message with { SellerId = Guid.NewGuid() });
        Assert.Equal(2, handler.Calls);
    }

    [Fact]
    public async Task HeldDeliveryLeasePreventsConcurrentProviderAttempt()
    {
        using var handler = new Provider();
        using var http = new HttpClient(handler);
        var delivery = new EmailDelivery(Redis, Data, new TransactionalEmailSender(http, Settings()));
        var id = Guid.NewGuid().ToString();
        var key = delivery.Key(id) + ":lock";
        await Redis.GetDatabase().StringSetAsync(key, "another-worker", TimeSpan.FromMinutes(1));
        try
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => delivery.SendOnceAsync(id, new("one@example.test", "Subject", "Text"), default));
            Assert.Equal(0, handler.Calls);
            Assert.Equal("another-worker", (string?)await Redis.GetDatabase().StringGetAsync(key));
        }
        finally { await Redis.GetDatabase().KeyDeleteAsync(key); }
    }

    [Fact]
    public async Task RemindersUseSevenDayWindowAndDeduplicateByKioskLease()
    {
        var fixture = await FixtureAsync();
        var leases = new[] { Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid() };
        var kiosks = new[] { Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid() };
        await using var seed = Data.CreateCommand("""
            UPDATE identity.sellers SET status='ACTIVE',package_expires_at=current_date+40 WHERE id=@seller;
            INSERT INTO kiosk_ops.kiosks(id,code,name,address,region,hardware_id,mqtt_client_id,status,seller_id)
            SELECT id,id::text,'Tủ nhắc hạn','Test address','HCM',id::text,id::text,'OFFLINE',@seller
            FROM unnest(@kiosks) x(id);
            INSERT INTO identity.subscriptions(id,seller_id,kiosk_id,package_id,status,period_from,period_to,
                period_from_ts,period_to_ts,price,payment_id)
            SELECT id,@seller,kiosk,'20000000-0000-0000-0000-00000000aa17','ACTIVE',
                current_date+days-365,current_date+days,now()+make_interval(days=>days-365),
                now()+make_interval(days=>days),600000,gen_random_uuid()
            FROM unnest(@leases,@kiosks,ARRAY[6,7,8]) x(id,kiosk,days);
            """);
        seed.Parameters.AddWithValue("seller", fixture.Seller);
        seed.Parameters.AddWithValue("leases", leases);
        seed.Parameters.AddWithValue("kiosks", kiosks);
        await seed.ExecuteNonQueryAsync();
        using var scope = factory.Services.CreateScope();
        var publisher = scope.ServiceProvider.GetRequiredService<ICapPublisher>();
        async Task Enqueue(bool commit)
        {
            await using var connection = await Data.OpenConnectionAsync();
            using var outbox = await connection.BeginTransactionAsync(publisher);
            await SubscriptionReminders.EnqueueAsync(connection, (NpgsqlTransaction)outbox.DbTransaction!, publisher, default);
            if (commit) await outbox.CommitAsync(); else await outbox.RollbackAsync();
        }
        await Enqueue(false);
        Assert.Empty(await EventsAsync(fixture.Seller));
        await Enqueue(true);
        await Enqueue(true);
        var events = await EventsAsync(fixture.Seller);
        Assert.Equal(2, events.Count);
        Assert.All(events, item => Assert.Equal(SellerEmailEvents.Reminder, item.GetProperty("kind").GetString()));
        Assert.Equal(leases.Take(2).OrderBy(x => x),
            events.Select(item => item.GetProperty("subscription_id").GetGuid()).OrderBy(x => x));
        var reader = new SellerEmailReader(Data);
        var message = new SellerEmailRequested(fixture.Seller, SellerEmailEvents.Reminder, leases[0]);
        Assert.Contains("Tủ nhắc hạn", (await reader.ReadAsync(message, default))!.Text);
        using var admin = factory.CreateClient();
        admin.DefaultRequestHeaders.Authorization = new("Bearer", factory.Token("ADMIN"));
        string? reminderStatus = null;
        for (var attempt = 0; attempt < 30 && reminderStatus != "SUBSCRIPTION_REMINDER_SENT"; attempt++)
        {
            using var result = await admin.GetFromJsonAsync<JsonDocument>(
                $"/api/sellers/{fixture.Seller}/subscriptions?page=1&kioskId={kiosks[0]}");
            var row = Assert.Single(result!.RootElement.GetProperty("subscriptions").EnumerateArray());
            Assert.Equal("Tủ nhắc hạn", row.GetProperty("kioskName").GetString());
            reminderStatus = row.GetProperty("reminderStatus").GetString();
            if (reminderStatus != "SUBSCRIPTION_REMINDER_SENT") await Task.Delay(200);
        }
        Assert.Equal("SUBSCRIPTION_REMINDER_SENT", reminderStatus);
        await using var cancel = Data.CreateCommand("UPDATE identity.sellers SET status='SUSPENDED' WHERE id=@seller");
        cancel.Parameters.AddWithValue("seller", fixture.Seller);
        await cancel.ExecuteNonQueryAsync();
        Assert.Null(await reader.ReadAsync(message, default));
    }


    private async Task<List<JsonElement>> EventsAsync(Guid seller)
    {
        await using var query = Data.CreateCommand("""
            SELECT "Content"::jsonb->'Value' FROM cap.published
            WHERE "Name"=@name AND "Content"::jsonb->'Value'->>'seller_id'=@id
            """);
        query.Parameters.AddWithValue("name", SellerEmailEvents.Requested); query.Parameters.AddWithValue("id", seller.ToString());
        await using var reader = await query.ExecuteReaderAsync();
        var result = new List<JsonElement>();
        while (await reader.ReadAsync()) result.Add(JsonSerializer.Deserialize<JsonElement>(reader.GetString(0)));
        return result;
    }

    [Fact]
    public async Task CommittedApprovalTravelsThroughBrokerToEnabledSubscriberWithFakeProvider()
    {
        var fixture = await FixtureAsync(status: "PENDING");
        var schema = "cap_email_" + Guid.NewGuid().ToString("N");
        using var handler = new Provider();
        using var isolated = factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("EMAIL_PROVIDER", "Brevo");
            builder.UseSetting("EMAIL_SENDER", "sender@example.test");
            builder.UseSetting("BREVO_API_KEY", "fake");
            builder.ConfigureServices(services =>
            {
                services.PostConfigure<PostgreSqlOptions>(options => options.Schema = schema);
                services.PostConfigure<CapOptions>(options => options.DefaultGroupName = schema);
                services.PostConfigure<RabbitMQOptions>(options => options.ExchangeName = schema);
                services.AddHttpClient<TransactionalEmailSender>().ConfigurePrimaryHttpMessageHandler(() => handler);
                services.AddTransient<ITransactionalEmailSender>(sp => sp.GetRequiredService<TransactionalEmailSender>());
            });
        });
        using var client = isolated.CreateClient();
        await CapConsumerReadiness.WaitAsync(isolated.Services);
        client.DefaultRequestHeaders.Authorization = new("Bearer", factory.Token("ADMIN"));
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync("/api/admin/flows/approve_seller",
            new { p_seller = fixture.Seller, p_package = Guid.Parse("20000000-0000-0000-0000-00000000aa17") })).StatusCode);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var received = Data.CreateCommand($"SELECT count(*) FROM {schema}.received WHERE \"Name\"=@name AND \"StatusName\"='Succeeded'");
        received.Parameters.AddWithValue("name", SellerEmailEvents.Requested);
        while ((long)(await received.ExecuteScalarAsync(deadline.Token))! == 0) await Task.Delay(100, deadline.Token);
        Assert.Equal(1, handler.Calls);
        Assert.Equal(fixture.User + "@example.test", handler.Recipient);
    }

    private sealed class Provider : HttpMessageHandler
    {
        public bool Fail { get; set; }
        public int Calls { get; private set; }
        public string? Recipient { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            Recipient = json.RootElement.GetProperty("to")[0].GetProperty("email").GetString();
            return new(Fail ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.Created) { Content = new StringContent("{\"messageId\":\"fake\"}") };
        }
    }
}
