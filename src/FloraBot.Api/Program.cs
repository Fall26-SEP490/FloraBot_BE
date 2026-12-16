using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Threading.RateLimiting;
using FloraBot.Api.Auth;
using FloraBot.Api.Data;
using FloraBot.Api.Infrastructure;
using FloraBot.Api.Jobs;
using FloraBot.Api.Realtime;
using FloraBot.Api.Modules.Identity;
using FloraBot.Api.Modules.Catalog;
using FloraBot.Api.Modules.KioskOps;
using FloraBot.Api.Modules.Ordering;
using FloraBot.Api.Modules.Payment;
using FloraBot.Api.Modules.Notify;
using FloraBot.Api.Modules.Ai;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using Microsoft.OpenApi;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using StackExchange.Redis;
using DotNetCore.CAP;

if (args.FirstOrDefault() == "provision-user")
{
    if (!Console.IsInputRedirected)
    {
        Console.Error.WriteLine("Use scripts/provision-user.ps1 to enter the password securely, or redirect standard input.");
        Environment.ExitCode = 2;
        return;
    }
    Environment.ExitCode = await PortalProvisioning.RunAsync(args, new ConfigurationBuilder().AddEnvironmentVariables().Build(), Console.In, Console.Out);
    return;
}
var exportIndex = Array.IndexOf(args, "--export-openapi");
if (exportIndex >= 0 && (exportIndex + 1 >= args.Length || string.IsNullOrWhiteSpace(args[exportIndex + 1]) || args[exportIndex + 1].StartsWith("--", StringComparison.Ordinal)))
{
    Console.Error.WriteLine("Usage: --export-openapi <output.json>");
    Environment.ExitCode = 2;
    return;
}
var exportFile = exportIndex >= 0 && exportIndex + 1 < args.Length ? args[exportIndex + 1] : null;
var builder = WebApplication.CreateBuilder(exportFile is null ? args : args.Take(exportIndex).Concat(args.Skip(exportIndex + 2)).ToArray());
if (exportFile is not null)
{
    builder.Configuration["JWT_SIGNING_KEY"] = "openapi-export-only-not-a-production-signing-key";
    builder.Configuration["DATABASE_URL"] = "Host=127.0.0.1;Port=1;Database=openapi_export;Username=unused;Password=unused";
    builder.Configuration["MQTT_ENABLED"] = "false";
    builder.Configuration["MQTT_AUTO_PROVISIONING_ENABLED"] = "false";
    builder.Configuration["JOBS_ENABLED"] = "false";
}
var publicSwaggerEnabled = exportFile is not null || builder.Configuration.GetValue("PUBLIC_SWAGGER_ENABLED", false);
if (string.IsNullOrEmpty(builder.Configuration["JWT_SIGNING_KEY"]) && builder.Environment.IsDevelopment())
    builder.Configuration["JWT_SIGNING_KEY"] = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
var signingKey = builder.Configuration["JWT_SIGNING_KEY"] ?? throw new InvalidOperationException("JWT_SIGNING_KEY is required.");
if (Encoding.UTF8.GetByteCount(signingKey) < 32) throw new InvalidOperationException("JWT_SIGNING_KEY must contain at least 32 bytes.");
var connectionString = builder.Configuration["DATABASE_URL"] ?? throw new InvalidOperationException("DATABASE_URL is required.");
var autoProvisioning = builder.Configuration.GetValue("MQTT_AUTO_PROVISIONING_ENABLED", false);
if (autoProvisioning && !builder.Configuration.GetValue("MQTT_ENABLED", false))
    throw new InvalidOperationException("MQTT_AUTO_PROVISIONING_ENABLED requires MQTT_ENABLED.");
if (autoProvisioning && !builder.Environment.IsDevelopment() && !builder.Environment.IsEnvironment("Testing")
    && string.IsNullOrWhiteSpace(builder.Configuration["DATA_PROTECTION_KEYS_PATH"]))
    throw new InvalidOperationException("Automatic device provisioning requires a persistent DATA_PROTECTION_KEYS_PATH.");
builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(connectionString));
builder.Services.AddCap(options =>
{
    options.DefaultGroupName = "florabot." + new NpgsqlConnectionStringBuilder(connectionString).Database;
    options.UsePostgreSql(connectionString);
    options.UseRabbitMQ(rabbit =>
    {
        rabbit.HostName = builder.Configuration["RABBITMQ_HOST"] ?? "127.0.0.1";
        rabbit.Port = builder.Configuration.GetValue("RABBITMQ_PORT", 55672);
        rabbit.UserName = builder.Configuration["RABBITMQ_USER"] ?? "florabot";
        rabbit.Password = builder.Configuration["RABBITMQ_PASSWORD"] ??
            (builder.Environment.IsDevelopment() || builder.Environment.IsEnvironment("Testing")
                ? "local-florabot-only" : throw new InvalidOperationException("RABBITMQ_PASSWORD is required."));
        rabbit.PublishConfirms = true;
        rabbit.ExchangeName = builder.Configuration["RABBITMQ_EXCHANGE"] ?? "florabot." + new NpgsqlConnectionStringBuilder(connectionString).Database;
    });
});
builder.Services.AddTransient<PaymentEventSubscriber>();
builder.Services.AddTransient<SubscriptionEventSubscriber>();
builder.Services.AddTransient<SellerEmailSubscriber>();
builder.Services.AddScoped<SellerEmailReader>();
builder.Services.AddScoped<EmailDelivery>();
builder.Services.AddScoped<CommunicationDispatch>();
builder.Services.AddHostedService<CommunicationRecovery>();
builder.Services.AddTransient<CommunicationOutcomes>();
builder.Services.AddTransient<OrderEventSubscriber>();
builder.Services.AddTransient<RefundEventSubscriber>();
if (builder.Configuration.GetValue("MQTT_ENABLED", false))
{
    builder.Services.AddSingleton(DeviceKeyRing.Load(builder.Configuration["MQTT_CREDENTIALS_FILE"]
        ?? throw new InvalidOperationException("MQTT_CREDENTIALS_FILE is required."), allowEmpty: autoProvisioning));
    builder.Services.AddScoped<DeviceEventInbox>();
    builder.Services.AddScoped<FlowerPresenceReceiver>();
    builder.Services.AddScoped<DeviceCommandDispatcher>();
    builder.Services.AddScoped<ManualUnlockRetryDispatcher>();
    builder.Services.AddHostedService<MqttEventWorker>();
}
builder.Services.AddScoped<SlotMaintenanceService>();
builder.Services.AddScoped<ManualUnlockRetryService>();
builder.Services.AddEsp32Configuration();
builder.Services.AddSingleton<Esp32ProvisioningStore>();
builder.Services.AddSingleton<IMqttDeviceProvisioner, MosquittoDynamicSecurity>();
if (autoProvisioning) builder.Services.AddHostedService<Esp32ProvisioningWorker>();
builder.Services.AddHttpContextAccessor();
builder.Services.AddScoped(sp =>
{
    var db = new FloraDbContext(new DbContextOptionsBuilder<FloraDbContext>().UseNpgsql(connectionString).Options);
    db.HttpContextAccessor = sp.GetRequiredService<IHttpContextAccessor>();
    return db;
});
builder.Services.AddSingleton<IConnectionMultiplexer>(_ => ConnectionMultiplexer.Connect(builder.Configuration["VALKEY_URL"] ?? "localhost:56379"));
builder.Services.AddScoped<TokenService>();
builder.Services.AddScoped<OtpService>();
builder.Services.AddScoped<RegistrationOtpService>();
builder.Services.AddScoped<ContactEmailOtpService>();
builder.Services.AddSingleton<IAuthorizationHandler, SameSellerHandler>();
builder.Services.AddSingleton<IAuthorizationMiddlewareResultHandler, TenantAuthorizationResultHandler>();
builder.Services.AddHttpClient("sms", client => client.Timeout = TimeSpan.FromSeconds(5));
builder.Services.AddHttpClient<PayOsClient>(client => client.Timeout = TimeSpan.FromSeconds(10))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
builder.Services.AddHttpClient("payos", client => client.Timeout = TimeSpan.FromSeconds(10))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions.TryAddScoped<IPayOsClientResolver, PayOsClientResolver>(builder.Services);
builder.Services.AddScoped<FlowExecutor>();
builder.Services.AddSingleton(TimeProvider.System);
var emailSettings = EmailSettings.Load(builder.Configuration, builder.Environment.IsDevelopment());
if (builder.Configuration.GetValue("COMMUNICATION_BROKER_ENABLED", false) && emailSettings.Provider != EmailProvider.Communication)
    throw new InvalidOperationException("Queued email requires EMAIL_PROVIDER=Communication.");
builder.Services.AddSingleton(emailSettings);
builder.Services.AddHttpClient<TransactionalEmailSender>(client => client.Timeout = TimeSpan.FromSeconds(15))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
builder.Services.AddHttpClient<CommunicationEmailSender>(client => client.Timeout = TimeSpan.FromSeconds(20))
    .RemoveAllLoggers()
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
builder.Services.AddHttpClient("communication-control", client => client.Timeout = TimeSpan.FromSeconds(10))
    .RemoveAllLoggers().ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
builder.Services.AddTransient<ITransactionalEmailSender>(sp =>
    sp.GetRequiredService<EmailSettings>().Provider == EmailProvider.Communication
        ? sp.GetRequiredService<CommunicationEmailSender>()
        : sp.GetRequiredService<TransactionalEmailSender>());
builder.Services.AddScoped<PreorderPickupOtp>();
builder.Services.AddSingleton<IGoogleIdentityValidator, GoogleIdentityValidator>();
builder.Services.AddHttpClient<CloudinaryMedia>(client => client.Timeout = TimeSpan.FromSeconds(30))
    .RemoveAllLoggers()
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
builder.Services.AddScoped<PrivateEvidence>();
builder.Services.AddHttpClient<AdvisorClient>(client => client.Timeout = TimeSpan.FromMilliseconds(1800))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
builder.Services.AddScoped<AiAdvisor>();
builder.Services.AddHttpClient<FlowerChat>(client => client.Timeout = TimeSpan.FromSeconds(22))
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });
builder.Services.AddScoped<AdvisorCache>();
builder.Services.AddHttpClient<SeasonalForecastClient>(client => client.Timeout = TimeSpan.FromSeconds(24))
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });
builder.Services.AddSignalR(options => { options.MaximumReceiveMessageSize = 4096; options.EnableDetailedErrors = false; });
builder.Services.AddSingleton<IUserIdProvider, JwtSubjectUserIdProvider>();
builder.Services.AddSingleton<PortalConnections>();
builder.Services.AddScoped<PortalAudience>();
builder.Services.AddScoped<PortalNotifier>();
builder.Services.AddScoped<CustomerSellerChatNotifier>();
builder.Services.AddSingleton<JobRunner>();
if (builder.Configuration.GetValue("JOBS_ENABLED", !builder.Environment.IsEnvironment("Testing")))
{
    builder.Services.AddHostedService<FloraJobs>();
    builder.Services.AddHostedService<RentalExpiry>();
}
var protection = builder.Services.AddDataProtection();
// Versioned publish directories change ContentRootPath. Keep the Data Protection
// application discriminator configurable so deployments can pin the legacy value
// before switching folders; changing it blindly makes existing protected payloads
// (bank accounts, device secrets, evidence tokens) unreadable.
var dataProtectionApplicationName = builder.Configuration["DATA_PROTECTION_APPLICATION_NAME"];
if (!string.IsNullOrWhiteSpace(dataProtectionApplicationName))
    protection.SetApplicationName(dataProtectionApplicationName.Trim());
if (!string.IsNullOrWhiteSpace(builder.Configuration["DATA_PROTECTION_KEYS_PATH"]))
    protection.PersistKeysToFileSystem(new DirectoryInfo(builder.Configuration["DATA_PROTECTION_KEYS_PATH"]!));
builder.Services.AddSingleton(new MaintenanceAccessStore(HMACSHA256.HashData(Encoding.UTF8.GetBytes(signingKey), "florabot:maintenance-otp:v1"u8)));
builder.Services.AddProblemDetails();
builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = 65536);
builder.Services.ConfigureHttpJsonOptions(options => options.SerializerOptions.UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow);
builder.Services.AddOpenApi(options =>
    options.AddDocumentTransformer((document, _, _) =>
    {
        // Keep Swagger requests on the same origin and scheme as the UI behind the IIS/YARP proxy.
        document.Servers = [new OpenApiServer { Url = "/" }];
        return Task.CompletedTask;
    }));
builder.Services.AddAuthentication("selector")
    .AddPolicyScheme("selector", "Device or session", options => options.ForwardDefaultSelector = http =>
        http.Request.Headers.ContainsKey("X-Kiosk-Key") && !http.Request.Headers.ContainsKey("Authorization") ? "kiosk" : "bearer")
    .AddScheme<AuthenticationSchemeOptions, KioskAuthentication>("kiosk", _ => { })
    .AddJwtBearer("bearer", options =>
    {
        options.MapInboundClaims = false;
        options.TokenValidationParameters = new()
        {
            ValidateIssuerSigningKey = true,
            IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(signingKey)),
            ValidateIssuer = true,
            ValidIssuer = TokenService.Issuer,
            ValidateAudience = true,
            ValidAudience = TokenService.Issuer,
            ValidateLifetime = true,
            ClockSkew = TimeSpan.Zero,
            RoleClaimType = "role",
            NameClaimType = "name"
        };
        options.Events = new JwtBearerEvents
        {
            OnMessageReceived = context => { if (!context.Request.Headers.ContainsKey("Authorization")) context.Token = context.Request.Cookies["florabot_access"]; return Task.CompletedTask; },
            OnTokenValidated = async context =>
            {
                var db = context.HttpContext.RequestServices.GetRequiredService<FloraDbContext>();
                if (!Guid.TryParse(context.Principal?.FindFirstValue("sub"), out var id)) { context.Fail("Invalid session."); return; }
                var user = await db.Users.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id && x.Status == "ACTIVE");
                if (user is null || user.Role != context.Principal?.FindFirstValue("role") || user.SellerId?.ToString() != context.Principal?.FindFirstValue("seller_id")) context.Fail("Session revoked.");
                else if (user.Role == "STAFF" || context.Principal?.FindFirstValue("role") == "STAFF") context.Fail("Legacy staff account is retired.");
                else if (user.Role == "SELLER_STAFF" && user.SellerId is null) context.Fail("Session revoked.");
                else if (context.Principal?.FindFirstValue("credential_version") is { } version && version != TokenService.CredentialVersion(user)) context.Fail("Credentials changed.");
            }
        };
    });
builder.Services.AddAuthorizationBuilder()
    .SetFallbackPolicy(new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build())
    .AddPolicy("Admin", p => p.RequireRole("ADMIN"))
    .AddPolicy("Seller", p => p.RequireRole("SELLER").RequireAssertion(c => !c.User.HasClaim(claim => claim.Type == "kiosk_id")))
    .AddPolicy("SameSeller", p => p.RequireAuthenticatedUser().AddRequirements(new SameSellerRequirement()))
    .AddPolicy("Merchant", p => p.RequireRole("ADMIN", "SELLER").RequireAssertion(c => !c.User.HasClaim(claim => claim.Type == "kiosk_id")))
    .AddPolicy("Portal", p => p.RequireRole("ADMIN", "SELLER").RequireAssertion(c => !c.User.HasClaim(claim => claim.Type == "kiosk_id")))
    .AddPolicy("Account", p => p.RequireRole("ADMIN", "SELLER", "CUSTOMER", "OPERATIONS_MANAGER", "TECHNICIAN", "SELLER_STAFF").RequireAssertion(c => !c.User.HasClaim(claim => claim.Type == "kiosk_id")))
    .AddPolicy("Staff", p => p.RequireRole("TECHNICIAN", "SELLER_STAFF").RequireAssertion(c => !c.User.HasClaim(claim => claim.Type == "kiosk_id")))
    .AddPolicy("StaffWorker", p => p.RequireRole("TECHNICIAN", "SELLER_STAFF").RequireAssertion(c => !c.User.HasClaim(claim => claim.Type == "kiosk_id")))
    .AddPolicy("OperationsManager", p => p.RequireRole("OPERATIONS_MANAGER").RequireAssertion(c => !c.User.HasClaim(claim => claim.Type == "kiosk_id")))
    .AddPolicy("OperationsManagerOrAdmin", p => p.RequireRole("OPERATIONS_MANAGER", "ADMIN").RequireAssertion(c => !c.User.HasClaim(claim => claim.Type == "kiosk_id")))
    .AddPolicy("Technician", p => p.RequireRole("TECHNICIAN").RequireAssertion(c => !c.User.HasClaim(claim => claim.Type == "kiosk_id")))
    .AddPolicy("SellerStaff", p => p.RequireRole("SELLER_STAFF").RequireAssertion(c => !c.User.HasClaim(claim => claim.Type == "kiosk_id")))
    .AddPolicy("SellerStaffChatParticipant", p => p.RequireRole("SELLER", "SELLER_STAFF").RequireAssertion(c => !c.User.HasClaim(claim => claim.Type == "kiosk_id")))
    .AddPolicy("ChatParticipant", p => p.RequireRole("CUSTOMER", "SELLER", "SELLER_STAFF").RequireAssertion(c => !c.User.HasClaim(claim => claim.Type == "kiosk_id")))
    .AddPolicy("MemberIdentity", p => p.RequireRole("CUSTOMER", "SELLER").RequireAssertion(c => !c.User.HasClaim(claim => claim.Type == "kiosk_id")))
    .AddPolicy("Member", p => p.RequireRole("CUSTOMER", "SELLER").RequireAssertion(c => !c.User.HasClaim(claim => claim.Type == "kiosk_id")))
    .AddPolicy("KioskReconcile", p => p.RequireRole("CUSTOMER", "SELLER", "ADMIN").RequireAssertion(c => !c.User.HasClaim(claim => claim.Type == "kiosk_id")))
    .AddPolicy("PreorderCustomer", p => p.RequireRole("CUSTOMER").RequireAssertion(c => !c.User.HasClaim(claim => claim.Type == "kiosk_id")))
    .AddPolicy("KioskApplicationOwner", p => p.RequireRole("CUSTOMER", "SELLER").RequireAssertion(c => !c.User.HasClaim(claim => claim.Type == "kiosk_id")))
    .AddPolicy("Kiosk", p => p.RequireRole("KIOSK"))
    .AddPolicy("Customer", p => p.RequireRole("CUSTOMER").RequireClaim("kiosk_id"))
    .AddPolicy("KioskMember", p => p.RequireRole("CUSTOMER", "SELLER").RequireClaim("kiosk_id"))
    .AddPolicy("Shopping", p => p.RequireRole("KIOSK", "CUSTOMER", "SELLER").RequireClaim("kiosk_id"));
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = 429;
    options.AddPolicy("kiosk-support", http => RateLimitPartition.GetFixedWindowLimiter(http.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 3, Window = TimeSpan.FromMinutes(10), QueueLimit = 0 }));
    options.AddPolicy("pickup-otp", http => RateLimitPartition.GetFixedWindowLimiter(http.User.FindFirstValue("kiosk_id") ?? "unknown",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 10, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
    options.AddPolicy("maintenance-code-issue", http => RateLimitPartition.GetFixedWindowLimiter(http.User.FindFirstValue("sub") ?? "unknown",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 10, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
    options.AddPolicy("maintenance-code-verify", http => RateLimitPartition.GetFixedWindowLimiter(
        http.User.FindFirstValue("kiosk_id") is { } kioskIdentity ? $"kiosk:{kioskIdentity}" : $"user:{http.User.FindFirstValue("sub") ?? "unknown"}",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 15, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
    options.AddPolicy("advisor", http => RateLimitPartition.GetFixedWindowLimiter(http.User.FindFirstValue("kiosk_id") ?? "unknown",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 10, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
    options.AddPolicy("flower-review", http => RateLimitPartition.GetFixedWindowLimiter(
        http.User.FindFirstValue("sub") ?? "unknown",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 10, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
    options.AddPolicy("flower-advisor", http => RateLimitPartition.GetFixedWindowLimiter(
        http.User.FindFirstValue("sub") ?? http.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 12, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
    foreach (var name in new[] { "auth", "receipt" })
        options.AddPolicy(name, http => RateLimitPartition.GetFixedWindowLimiter(http.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            _ => new FixedWindowRateLimiterOptions { PermitLimit = name == "auth" ? 10 : 30, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
    options.AddPolicy("chat", http => RateLimitPartition.GetFixedWindowLimiter(
        http.User.FindFirstValue("sub") ?? http.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 60, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
    options.AddPolicy("contact-email", http => RateLimitPartition.GetFixedWindowLimiter(
        http.User.FindFirstValue("sub") ?? http.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 10, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
});
var origins = (builder.Configuration["ALLOWED_ORIGINS"] ?? (builder.Environment.IsDevelopment() || builder.Environment.IsEnvironment("Testing")
    ? "http://localhost:3010,http://localhost:4321,http://localhost:5173,http://localhost:5174,http://127.0.0.1:3010,http://127.0.0.1:4321,http://127.0.0.1:5173,http://127.0.0.1:5174"
    : "")).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
builder.Services.AddCors(options => options.AddDefaultPolicy(policy => policy.WithOrigins(origins).AllowAnyHeader().AllowAnyMethod().AllowCredentials()));
// Schema export resolves endpoint descriptions only, with no DB initialization or background jobs.
if (exportFile is not null) builder.Services.RemoveAll<IHostedService>();
var app = builder.Build();
var dataProtectionDiscriminator = app.Services
    .GetRequiredService<Microsoft.Extensions.Options.IOptions<DataProtectionOptions>>()
    .Value.ApplicationDiscriminator;
app.Logger.LogInformation("Data Protection application discriminator: {ApplicationDiscriminator}", dataProtectionDiscriminator);
app.Use(async (http, next) =>
{
    // A 5,000-row statement can exceed the default 64 KiB even after field normalization.
    if (string.Equals(http.Request.Path.Value?.TrimEnd('/'), "/api/admin/flows/reconcile_gateway", StringComparison.OrdinalIgnoreCase) &&
        http.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } bodyLimit)
        bodyLimit.MaxRequestBodySize = 8 * 1024 * 1024;
    http.Response.Headers["X-Content-Type-Options"] = "nosniff";
    http.Response.Headers["Referrer-Policy"] = "no-referrer";
    if (http.Request.Path.StartsWithSegments("/api/auth") || http.Request.Path.StartsWithSegments("/api/account") || http.Request.Path.StartsWithSegments("/api/member") || http.Request.Path.StartsWithSegments("/api/kiosks") || http.Request.Path.StartsWithSegments("/api/receipts") || http.Request.Path.StartsWithSegments("/api/operations/refunds") || http.Request.Path.StartsWithSegments("/api/operations/kiosk-applications") ||
        http.Request.Path.StartsWithSegments("/api/operations/flows/admin_refund") || http.Request.Path.StartsWithSegments("/api/operations/flows/create_refund") || http.Request.Path.StartsWithSegments("/api/operations/flows/approve_refund") || http.Request.Path.StartsWithSegments("/api/operations/flows/confirm_refund") ||
        http.Request.Path.StartsWithSegments("/api/admin/flows/reconcile_gateway") || http.Request.Path.StartsWithSegments("/api/admin/flows/reconcile_daily"))
        http.Response.Headers.CacheControl = "no-store";
    if (http.Request.Path.StartsWithSegments("/hub") && http.Request.Headers.Origin.Count > 0)
    {
        var origin = http.Request.Headers.Origin.ToString();
        if (origin != $"{http.Request.Scheme}://{http.Request.Host}" && !origins.Contains(origin))
        {
            http.Response.StatusCode = 403;
            return;
        }
    }
    if (http.Request.Method is not ("GET" or "HEAD" or "OPTIONS") &&
        (http.Request.Cookies.ContainsKey("florabot_access") || http.Request.Cookies.ContainsKey("florabot_refresh")))
    {
        var origin = http.Request.Headers.Origin.ToString();
        var sameOrigin = $"{http.Request.Scheme}://{http.Request.Host}";
        if (origin != sameOrigin && !origins.Contains(origin)) { http.Response.StatusCode = 403; return; }
    }
    try { await next(); }
    catch (PostgresException ex)
    {
        var status = ex.SqlState switch { "P0001" or "40001" => 409, "23505" => 409, "23503" or "23514" or "22P02" or "22023" => 400, _ => 500 };
        var detail = ex.SqlState is "P0001" or "40001" ? ex.MessageText : status == 500 ? "Không thể xử lý yêu cầu lúc này." : "Dữ liệu không hợp lệ hoặc bị trùng.";
        await Results.Problem(statusCode: status, title: "Yêu cầu chưa được thực hiện", detail: detail).ExecuteAsync(http);
    }
});
app.UseCors();
if (app.Environment.IsDevelopment() || publicSwaggerEnabled)
{
    // Documentation may be public when explicitly enabled; API endpoint authorization remains unchanged.
    app.UseSwaggerUI(options =>
    {
        options.RoutePrefix = "openapi/ui";
        options.SwaggerEndpoint("/openapi/v1.json", "FloraBot API v1");
    });
}
app.UseAuthentication();
app.UseAuthorization();
app.UseRateLimiter();

app.MapHub<PortalHub>("/hub/portal", options => options.CloseOnAuthenticationExpiration = true).RequireAuthorization("Portal");
app.MapHub<CustomerSellerChatHub>("/hub/chat", options => options.CloseOnAuthenticationExpiration = true)
    .RequireAuthorization("ChatParticipant");
app.MapGet("/health", () => Results.Ok(new { status = "ok" })).AllowAnonymous();
if (app.Environment.IsDevelopment() || publicSwaggerEnabled)
    app.MapOpenApi().AllowAnonymous();
else
    app.MapOpenApi().RequireAuthorization("Admin");
app.MapAuth();
app.MapCommunication();
app.MapMobileAuth();
app.MapAccountHierarchy();
app.MapAdminAccounts();
app.MapOperationsSellers();
app.MapSellerStaffProfiles();
app.MapPersonalProfile();
app.MapCustomerAccountClosure();
app.MapSellerShopProfile();

app.MapMembers();
app.MapWebOrders();
app.MapStaffPreorders();
app.MapPreorderRetrievals();
app.MapPreorderPickupOtp();
app.MapCustomerSellerChat();
app.MapSellerStaffChat();
app.MapWebPaymentLinks();
FloraBot.Api.ReadModels.WebCatalog.MapWebCatalog(app);
FloraBot.Api.ReadModels.FlowerReviews.MapFlowerReviews(app);
app.MapOtp();
app.MapKioskCustomerFlows();
app.MapReads();
app.MapWalletRead();
app.MapSellerBankRead();
app.MapAdminIncidentsRead();
app.MapStaffTasks();
app.MapManagerKioskAssignments();
app.MapAdminAuditRead();
app.MapSellerInventoryHistory();
app.MapStaffStock();
app.MapStaffTaskDetails();
app.MapTechnicianTaskTelemetry();
app.MapStaffEvidence();
app.MapStaffIncidentResolution();
app.MapAdminComplaintsRead();
app.MapQualityComplaints();
app.MapAdminWithdrawalsRead();
app.MapAdminRefundsRead();
app.MapReceiptRead();
app.MapCustomerHistory();
app.MapCustomerPoints();
app.MapAccessoryCatalog();
app.MapSellerAccessories();
app.MapKioskLocations();
app.MapKioskLocationChange();
app.MapFlowerPresence();
app.MapProductPhotos();
app.MapProducts();
PrivateEvidence.MapPrivateEvidence(app);
app.MapRegistration();
app.MapOnboardingPackages();
app.MapKioskApplications();
app.MapEsp32Configuration();
app.MapEsp32Provisioning();
app.MapSlotLayoutRequests();
app.MapSellerSlotBouquets();
app.MapSellerSlotMaintenance();
app.MapMaintenanceAccess();
app.MapPreorderLoadingAccess();
app.MapStaffInventoryTasks();
app.MapTechnicalRepairAccess();
app.MapManualUnlockRetryEnrollment();
app.MapManualUnlockRetries();
app.MapPayOs();
app.MapSellerPaymentChannels();
app.MapSellerPayments();
app.MapShopLoyalty();
app.MapSellerRefunds();
app.MapKioskTerminations();
app.MapPreorderCapacity();
app.MapPaymentLinks();
app.MapKioskRenewals();
app.MapKioskPaymentLinks();
AiAdvisor.MapReads(app);
FlowerChat.Map(app);
app.MapSeasonalSales();
app.MapIdentity(); app.MapCatalog(); app.MapKioskOps(); app.MapOrdering(); app.MapPayment(); app.MapNotify(); app.MapAi();
if (exportFile is not null)
{
    app.Urls.Clear(); app.Urls.Add("http://127.0.0.1:0");
    await app.StartAsync();
    using var client = new HttpClient();
    try
    {
        var output = Path.GetFullPath(exportFile);
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);
        await File.WriteAllTextAsync(output, await client.GetStringAsync(app.Urls.Single() + "/openapi/v1.json"));
    }
    finally { await app.StopAsync(); }
    return;
}
// CAP bootstraps in the background; accept requests only after its outbox tables exist.
// Serialize first-time DDL across processes sharing a database.
await using (var initialization = await app.Services.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync())
await using (var initializationLock = await initialization.BeginTransactionAsync())
{
    await using var command = new NpgsqlCommand("SELECT pg_advisory_xact_lock(hashtextextended('florabot:cap-initialize',0))", initialization, initializationLock);
    await command.ExecuteNonQueryAsync();
    await app.Services.GetRequiredService<DotNetCore.CAP.Persistence.IStorageInitializer>().InitializeAsync(CancellationToken.None);
    await initializationLock.CommitAsync();
}
app.Run();
public partial class Program { }
