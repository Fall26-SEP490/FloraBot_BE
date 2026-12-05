using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.RegularExpressions;
using FloraBot.Api.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace FloraBot.Api.Tests;

public sealed class CustomEndpointAccessTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    private const string Seller = "20000000-0000-0000-0000-000000000001";
    private const string ForeignSeller = "20000000-0000-0000-0000-000000000002";
    private const string Kiosk = "40000000-0000-0000-0000-000000000001";
    private const string ForeignKiosk = "40000000-0000-0000-0000-000000000002";
    private sealed record Access(string Method, string Template, string[] Roles)
    {
        public string Key => Method + " " + Template;
    }

    // Expected permissions are independent of endpoint metadata and the flow generator.
    private static readonly Access[] Matrix = BuildMatrix();
    internal static IEnumerable<string> AnonymousRoutes => Matrix.Where(entry => entry.Roles.Length == 0).Select(entry => entry.Template);

    [Fact]
    public async Task EveryCustomHttpEndpointHasExactlyTheExpectedPublicOrRoleAccess()
    {
        using var client = factory.CreateClient();
        using var scope = factory.Services.CreateScope();
        var provider = scope.ServiceProvider.GetRequiredService<IAuthorizationPolicyProvider>();
        var authorization = scope.ServiceProvider.GetRequiredService<IAuthorizationService>();
        var endpoints = factory.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .Where(endpoint => IsCustomHttpEndpoint(endpoint))
            .SelectMany(endpoint => (endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods ?? ["*"])
                .Select(method => (Key: method + " " + endpoint.RoutePattern.RawText!.TrimEnd('/'), Endpoint: endpoint)))
            .ToDictionary(entry => entry.Key, entry => entry.Endpoint);
        var expectedKeys = Matrix.Select(entry => entry.Key).ToHashSet();
        var missing = expectedKeys.Except(endpoints.Keys).Order();
        var unexpected = endpoints.Keys.Except(expectedKeys).Order();
        Assert.True(expectedKeys.SetEquals(endpoints.Keys),
            $"Unmapped expected routes: {string.Join(", ", missing)}; routes missing from explicit matrix: {string.Join(", ", unexpected)}");
        Assert.Equal(expectedKeys.Order(), endpoints.Keys.Order());

        var accessMismatches = new List<string>();
        foreach (var expected in Matrix)
        {
            var endpoint = endpoints[expected.Key];
            var isPublic = endpoint.Metadata.GetMetadata<IAllowAnonymous>() is not null;
            Assert.True(isPublic == (expected.Roles.Length == 0), $"Public access changed: {expected.Key}");
            if (isPublic) continue;
            var policy = await AuthorizationPolicy.CombineAsync(provider,
                endpoint.Metadata.GetOrderedMetadata<IAuthorizeData>(),
                endpoint.Metadata.GetOrderedMetadata<AuthorizationPolicy>());
            Assert.NotNull(policy);
            foreach (var role in new[] { "ADMIN", "STAFF", "SELLER", "CUSTOMER", "OPERATIONS_MANAGER", "TECHNICIAN", "SELLER_STAFF", "KIOSK", "SYSTEM", "ANONYMOUS" })
            {
                var http = new DefaultHttpContext();
                http.Request.RouteValues["sellerId"] = Seller;
                http.Request.RouteValues["kioskId"] = Kiosk;
                http.User = role == "ANONYMOUS" ? new(new ClaimsIdentity()) : new(new ClaimsIdentity(
                    [new("sub", Guid.NewGuid().ToString()), new("role", role), new("seller_id", Seller),
                        new("seller_status", "ACTIVE"), new(expected.Template.StartsWith("/api/kiosks/") && expected.Template != "/api/kiosks/{id:guid}/flower-presence" ? "kiosk_id" : "test_kiosk", Kiosk)], "test", "sub", "role"));
                var result = await authorization.AuthorizeAsync(http.User, http, policy);
                if (result.Succeeded != expected.Roles.Contains(role))
                    accessMismatches.Add($"Unexpected {role} access: {expected.Key}; allowed={result.Succeeded}");
            }
        }
        Assert.True(accessMismatches.Count == 0, string.Join(Environment.NewLine, accessMismatches));
    }

    [Fact]
    public async Task AnonymousRequestsCannotReachAnyPrivateCustomHttpEndpoint()
    {
        using var client = factory.CreateClient();
        foreach (var endpoint in Matrix.Where(entry => entry.Roles.Length > 0))
        {
            using var request = Request(endpoint);
            using var response = await client.SendAsync(request);
            Assert.True(response.StatusCode == HttpStatusCode.Unauthorized,
                $"Expected anonymous 401: {endpoint.Key}; received {(int)response.StatusCode}");
        }
    }

    [Fact]
    public async Task EveryCustomSellerRouteHidesForeignAndMissingTenants()
    {
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", factory.Token());
        var missing = Guid.NewGuid().ToString();
        foreach (var endpoint in Matrix.Where(entry => entry.Roles.Contains("SELLER") && entry.Template.StartsWith("/api/sellers/{sellerId:guid}", StringComparison.Ordinal)))
        {
            string? foreignBody = null;
            foreach (var seller in new[] { ForeignSeller, missing })
            {
                using var request = Request(endpoint, seller: seller);
                using var response = await client.SendAsync(request);
                Assert.True(response.StatusCode == HttpStatusCode.NotFound,
                    $"Expected cross-tenant 404: {endpoint.Key}; received {(int)response.StatusCode}");
                var body = await response.Content.ReadAsStringAsync();
                if (foreignBody is not null) Assert.Equal(foreignBody, body);
                foreignBody = body;
            }
        }
    }

    [Fact]
    public async Task EveryDeviceAccessibleCustomRouteRejectsAnotherKiosk()
    {
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Kiosk-Key", "demo-key-q1");
        foreach (var endpoint in Matrix.Where(entry => entry.Template.Contains("{kioskId:guid}") && entry.Roles.Contains("KIOSK")))
        {
            using var request = Request(endpoint, kiosk: ForeignKiosk);
            using var response = await client.SendAsync(request);
            Assert.True(response.StatusCode == HttpStatusCode.Forbidden,
                $"Expected foreign-device 403: {endpoint.Key}; received {(int)response.StatusCode}");
        }
    }

    private static bool IsCustomHttpEndpoint(RouteEndpoint endpoint)
    {
        var path = endpoint.RoutePattern.RawText ?? "";
        var name = endpoint.Metadata.GetMetadata<IEndpointNameMetadata>()?.EndpointName;
        return (path.StartsWith("/api/", StringComparison.Ordinal) || path.StartsWith("/openapi/", StringComparison.Ordinal) || path == "/health")
            && (name is null || !FlowExecutor.Definitions.ContainsKey(name));
    }

    private static HttpRequestMessage Request(Access endpoint, string seller = Seller, string kiosk = Kiosk)
    {
        var path = Regex.Replace(endpoint.Template, @"\{([^}:]+)(?::[^}]+)?\}", match => match.Groups[1].Value switch
        {
            "sellerId" => seller,
            "kioskId" => kiosk,
            "documentName" => "v1",
            _ => "99999999-9999-4999-8999-999999999999"
        });
        var request = new HttpRequestMessage(new HttpMethod(endpoint.Method), path);
        if (endpoint.Method is "POST" or "PUT" or "PATCH")
        {
            if (endpoint.Template.EndsWith("/photos", StringComparison.Ordinal) || endpoint.Template.Contains("/evidence", StringComparison.Ordinal))
            {
                request.Content = new ByteArrayContent(Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+jN1sAAAAASUVORK5CYII="));
                request.Content.Headers.ContentType = new("image/png");
                return request;
            }
            if (endpoint.Template.Contains("/quality-replacements/", StringComparison.Ordinal))
            {
                request.Content = System.Net.Http.Json.JsonContent.Create(new
                {
                    complaintId = Guid.NewGuid(),
                    orderId = Guid.NewGuid(),
                    trackingToken = "test-tracking-token",
                    attemptId = Guid.NewGuid()
                });
                return request;
            }
            var json = endpoint.Template.EndsWith("/otp/request", StringComparison.Ordinal) ? "{\"phone\":\"0901234567\"}" :
                endpoint.Template.EndsWith("/otp/verify", StringComparison.Ordinal) ? "{\"phone\":\"0901234567\",\"code\":\"123456\"}" :
                endpoint.Template.EndsWith("/status", StringComparison.Ordinal) ? "{\"status\":\"ACTIVE\"}" : "{}";
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        }
        return request;
    }

    private static Access[] BuildMatrix()
    {
        var entries = new List<Access>();
        // Independently maintained permissions for the current portal read/control endpoints.
        Add(["ADMIN"], "GET", "/api/admin/audit-logs", "/api/admin/audit-logs/{id:long}",
            "/api/admin/kiosk-manager-assignments", "/api/admin/revenue/{kind}",
            "/api/admin/sellers/{sellerId:guid}/report-kiosks",
            "/api/admin/incidents/{incidentId:guid}/evidence/{attachmentId:guid}",
            "/api/admin/quality-complaints", "/api/admin/quality-complaints/{complaintId:guid}",
            "/api/admin/quality-complaints/{complaintId:guid}/evidence/{attachmentId:guid}");
        Add(["ADMIN"], "PUT", "/api/admin/kiosks/{kioskId:guid}/operations-manager");
        Add(["SELLER"], "GET", "/api/me/complaints", "/api/me/complaints/{complaintId:guid}",
            "/api/me/complaints/{complaintId:guid}/evidence/{attachmentId:guid}", "/api/me/inventory-history", "/api/me/shop",
            "/api/sellers/{sellerId:guid}/accessories/{id:guid}", "/api/sellers/{sellerId:guid}/staff/{staffId:guid}",
            "/api/sellers/{sellerId:guid}/kiosks/{kioskId:guid}/location-requests");
        Add(["SELLER"], "PUT", "/api/sellers/{sellerId:guid}/accessories/{id:guid}", "/api/sellers/{sellerId:guid}/staff/{staffId:guid}");
        Add(["SELLER"], "POST", "/api/sellers/{sellerId:guid}/accessories",
            "/api/sellers/{sellerId:guid}/kiosks/{kioskId:guid}/termination-requests/{id:guid}/withdraw");
        Add(["ADMIN", "SELLER"], "GET", "/api/me/kiosks/{kioskId:guid}/layout-requests");
        Add(["ADMIN", "SELLER"], "PUT", "/api/me/products/{productId:guid}/photos/order");
        Add(["ADMIN", "SELLER"], "DELETE", "/api/me/products/{productId:guid}/photos/{photoId:guid}");
        Add(["OPERATIONS_MANAGER"], "GET", "/api/operations/kiosk-layout-requests", "/api/operations/kiosk-location-requests",
            "/api/operations/maintenance-recoveries", "/api/operations/kiosks/{kioskId:guid}/slots/{slotId:guid}/maintenance-recovery",
            "/api/operations/staff-tasks/{taskId:guid}/repair-readiness");
        Add(["TECHNICIAN"], "GET", "/api/staff/tasks/{taskId:guid}/repair-readiness");
        Add(["SELLER_STAFF"], "POST", "/api/staff/tasks/{taskId:guid}/inventory-maintenance/open");
        // These routes perform installation/manager assignment checks inside the handler.
        string[] account = ["ADMIN", "SELLER", "CUSTOMER", "OPERATIONS_MANAGER", "TECHNICIAN", "SELLER_STAFF"];
        Add(account, "GET", "/api/admin/kiosks/{id:guid}/esp32-config", "/api/operations/kiosks/{id:guid}/esp32-config",
            "/api/staff/kiosk-installations/{installationId:guid}/esp32-config");
        Add(account, "POST", "/api/staff/kiosk-installations/{installationId:guid}/esp32-config/download",
            "/api/staff/kiosk-installations/{installationId:guid}/esp32-config/provision");
        Add(["SELLER_STAFF"], "GET", "/api/staff/quality-complaints/{complaintId:guid}/evidence/{attachmentId:guid}", "/api/staff/tasks/{taskId:guid}/quality");
        Add(["ADMIN"], "PATCH", "/api/admin/staff-tasks/{taskId:guid}");
        Add(["OPERATIONS_MANAGER"], "PATCH", "/api/operations/staff-tasks/{taskId:guid}");
        Add(["SELLER"], "PATCH", "/api/me/shop", "/api/me/staff-tasks/{taskId:guid}", "/api/sellers/{sellerId:guid}/accessories/{id:guid}/status");
        Add(["CUSTOMER"], "POST", "/api/account/close");
        Add(["ADMIN"], "POST", "/api/admin/refunds/{refundId:guid}/seller-submission/reject");
        Add(["KIOSK"], "POST", "/api/kiosks/{kioskId:guid}/quality-replacements/open", "/api/kiosks/{kioskId:guid}/quality-replacements/status");
        Add(["SELLER"], "POST", "/api/me/complaints/{complaintId:guid}/accept", "/api/me/complaints/{complaintId:guid}/assignment",
            "/api/me/complaints/{complaintId:guid}/replacement-plan", "/api/me/complaints/{complaintId:guid}/replacement/cancel",
            "/api/me/complaints/{complaintId:guid}/review", "/api/me/maintenance-open");
        Add(["ADMIN", "SELLER"], "POST", "/api/me/kiosks/{kioskId:guid}/layout-requests", "/api/me/kiosks/{kioskId:guid}/renewals");
        Add(["ADMIN", "SELLER"], "POST", "/api/sellers/{sellerId:guid}/subscriptions/{subscriptionId:guid}/cancel");
        Add([], "POST", "/api/mobile/auth/admin/login", "/api/mobile/auth/login", "/api/mobile/auth/logout", "/api/mobile/auth/refresh",
            "/api/receipts/complaints/{complaintId:guid}/evidence/{attachmentId:guid}", "/api/receipts/complaints/lookup");
        Add(account, "POST", "/api/mobile/auth/password", "/api/operations/kiosks/{id:guid}/esp32-config/download",
            "/api/operations/kiosks/{id:guid}/esp32-config/provision");
        Add(["OPERATIONS_MANAGER"], "POST", "/api/operations/kiosk-layout-requests/{requestId:guid}/review",
            "/api/operations/kiosk-location-requests/{id:guid}/review", "/api/operations/kiosk-termination-requests/{id:guid}/assign",
            "/api/operations/kiosks/{kioskId:guid}/slots/{slotId:guid}/maintenance-recovery/{sessionId:guid}");
        Add(["ADMIN"], "GET", "/api/admin/communication/email-deliveries");
        Add(["ADMIN"], "POST", "/api/admin/communication/email-deliveries/reconcile");
        Add(["SELLER"], "POST", "/api/me/maintenance-access", "/api/me/inventory-tasks", "/api/me/technical-repairs/{taskId:guid}/approve");
        Add(["SELLER"], "GET", "/api/me/technical-repairs");
        Add(["SELLER_STAFF"], "GET", "/api/staff/tasks/{taskId:guid}/inventory-maintenance");
        Add(["SELLER_STAFF"], "POST", "/api/staff/tasks/{taskId:guid}/inventory-maintenance/access");
        Add(["TECHNICIAN"], "POST", "/api/staff/tasks/{taskId:guid}/repair-access");
        Add(["SELLER", "SELLER_STAFF", "TECHNICIAN"], "POST", "/api/me/maintenance-access/{id:guid}/confirm");
        Add(["TECHNICIAN"], "GET", "/api/staff/tasks/{taskId:guid}/iot-health");
        Add(["TECHNICIAN"], "GET", "/api/staff/kiosk-health", "/api/staff/kiosk-health/{kioskId:guid}");
        Add(["KIOSK"], "GET", "/api/kiosks/{kioskId:guid}/maintenance-access/pending");
        Add(["KIOSK"], "POST", "/api/kiosks/{kioskId:guid}/maintenance-access/{id:guid}/confirm");
        const string maintenance = "/api/me/kiosks/{kioskId:guid}/slots/{slotId:guid}/maintenance-sessions";
        const string session = maintenance + "/{sessionId:guid}";
        Add(["SELLER"], "POST", maintenance, session + "/check", session + "/open-next",
            session + "/open-for-check", session + "/report-issue", session + "/retry-unlock");
        Add(["SELLER"], "GET", session, maintenance + "/active");
        Add(["SELLER"], "PUT", "/api/me/kiosks/{kioskId:guid}/slots/{slotId:guid}/sensor-capabilities");
        Add(["ADMIN"], "GET", "/api/admin/kiosks/{kioskId:guid}/slots/{slotId:guid}/sensor-capabilities");
        Add(["ADMIN"], "PUT", "/api/admin/kiosks/{kioskId:guid}/slots/{slotId:guid}/sensor-capabilities",
            "/api/admin/kiosks/{kioskId:guid}/slots/{slotId:guid}/manual-unlock-retry");
        Add(["KIOSK", "CUSTOMER", "SELLER"], "POST",
            "/api/kiosks/{kioskId:guid}/pickup/orders/{orderId:guid}/commands/{cmdId:guid}/retry-unlock");
        Add(["SELLER"], "POST", "/api/me/preorders/{requestId:guid}/pickup-otp");
        Add(["KIOSK"], "POST", "/api/kiosks/{kioskId:guid}/preorders/pickup-otp/open");
        Add(["KIOSK"], "GET", "/api/kiosks/{kioskId:guid}/preorders/pickup-otp/attempts/{attemptId:guid}");
        Add([], "GET", "/api/shop/catalog", "/api/shop/sellers/{sellerId:guid}/reviews");
        Add([], "POST", "/api/shop/flower-chat");
        Add([], "GET", "/api/shop/products/{productId:guid}/reviews", "/api/shop/products/{productId:guid}/reviews/{reviewId:guid}/photo");
        Add(["CUSTOMER"], "GET", "/api/shop/products/{productId:guid}/review-eligibility");
        Add(["CUSTOMER"], "POST", "/api/shop/products/{productId:guid}/reviews");
        Add([], "GET", "/api/kiosk-locations");
        Add(["SELLER"], "GET", "/api/sellers/{sellerId:guid}/kiosks");
        Add(["SELLER"], "PUT", "/api/sellers/{sellerId:guid}/kiosks/{kioskId:guid}/location");
        Add(["TECHNICIAN"], "POST", "/api/staff/tasks/{taskId:guid}/resolve-incident");
        Add(["TECHNICIAN", "SELLER_STAFF"], "POST", "/api/staff/tasks/{taskId:guid}/evidence/upload", "/api/staff/tasks/{taskId:guid}/evidence");
        Add(["TECHNICIAN", "SELLER_STAFF"], "GET", "/api/staff/tasks/{taskId:guid}/evidence", "/api/staff/tasks/{taskId:guid}/evidence/{attachmentId:guid}");
        Add(["ADMIN"], "GET", "/api/admin/staff-tasks/{taskId:guid}/evidence", "/api/admin/staff-tasks/{taskId:guid}/evidence/{attachmentId:guid}");
        Add(["OPERATIONS_MANAGER"], "GET", "/api/operations/staff-tasks/{taskId:guid}/evidence", "/api/operations/staff-tasks/{taskId:guid}/evidence/{attachmentId:guid}");
        Add(["ADMIN", "SELLER"], "GET", "/api/sellers/{sellerId:guid}/staff-tasks/{taskId:guid}/evidence", "/api/sellers/{sellerId:guid}/staff-tasks/{taskId:guid}/evidence/{attachmentId:guid}");
        Add(["ADMIN"], "GET", "/api/admin/staff", "/api/admin/staff-tasks", "/api/admin/staff-delivery-scopes", "/api/admin/managers");
        Add(["ADMIN"], "POST", "/api/admin/managers");
        Add(["ADMIN"], "PATCH", "/api/admin/managers/{id:guid}/status");
        Add(["OPERATIONS_MANAGER"], "GET", "/api/operations/staff", "/api/operations/incidents", "/api/operations/staff-tasks", "/api/operations/technicians");
        Add(["OPERATIONS_MANAGER"], "POST", "/api/operations/technicians");
        Add(["OPERATIONS_MANAGER"], "PATCH", "/api/operations/technicians/{id:guid}/status");
        Add(["ADMIN", "SELLER"], "GET", "/api/sellers/{sellerId:guid}/staff", "/api/sellers/{sellerId:guid}/staff-delivery-scopes", "/api/sellers/{sellerId:guid}/staff-tasks");
        Add(["SELLER"], "GET", "/api/sellers/{sellerId:guid}/staff/accounts");
        Add(["SELLER"], "POST", "/api/sellers/{sellerId:guid}/staff");
        Add(["SELLER"], "PATCH", "/api/sellers/{sellerId:guid}/staff/{staffId:guid}/status");
        Add(["ADMIN"], "POST", "/api/admin/staff-tasks", "/api/admin/staff-tasks/{taskId:guid}/transition", "/api/admin/staff-tasks/{taskId:guid}/reassign");
        Add(["OPERATIONS_MANAGER"], "POST", "/api/operations/staff-tasks", "/api/operations/staff-tasks/{taskId:guid}/transition", "/api/operations/staff-tasks/{taskId:guid}/reassign");
        Add(["SELLER"], "POST", "/api/me/staff-tasks");
        Add(["ADMIN", "SELLER"], "POST", "/api/sellers/{sellerId:guid}/staff-tasks/{taskId:guid}/transition", "/api/sellers/{sellerId:guid}/staff-tasks/{taskId:guid}/reassign");
        Add(["TECHNICIAN", "SELLER_STAFF"], "GET", "/api/staff/tasks", "/api/staff/tasks/{taskId:guid}");
        Add(["ADMIN"], "GET", "/api/admin/staff-tasks/{taskId:guid}");
        Add(["OPERATIONS_MANAGER"], "GET", "/api/operations/staff-tasks/{taskId:guid}");
        Add(["ADMIN", "SELLER"], "GET", "/api/sellers/{sellerId:guid}/staff-tasks/{taskId:guid}");
        Add(["TECHNICIAN", "SELLER_STAFF"], "POST", "/api/staff/tasks/{taskId:guid}/transition");
        Add(["SELLER_STAFF"], "GET", "/api/staff/tasks/{taskId:guid}/stock");
        Add(["SELLER_STAFF"], "POST", "/api/staff/tasks/{taskId:guid}/stock");
        Add([], "POST", "/api/auth/register", "/api/auth/register/verify", "/api/auth/google", "/api/auth/forgot-password", "/api/auth/reset-password");
        Add(["ADMIN", "SELLER", "CUSTOMER", "OPERATIONS_MANAGER", "TECHNICIAN", "SELLER_STAFF"], "GET", "/api/auth/me", "/api/account/profile");
        Add(["ADMIN", "SELLER", "CUSTOMER", "OPERATIONS_MANAGER", "TECHNICIAN", "SELLER_STAFF"], "PUT", "/api/account/profile");
        Add(["ADMIN", "SELLER", "CUSTOMER", "OPERATIONS_MANAGER", "TECHNICIAN", "SELLER_STAFF"], "POST",
            "/api/account/profile/bank/reveal",
            "/api/account/contact-email",
            "/api/account/contact-email/verify",
            "/api/account/contact-email/reset");
        Add(["CUSTOMER"], "POST", "/api/member/chats/open");
        Add(["CUSTOMER"], "GET", "/api/member/chats");
        Add(["SELLER"], "GET", "/api/sellers/{sellerId:guid}/chats");
        Add(["ADMIN", "STAFF", "SELLER", "CUSTOMER", "OPERATIONS_MANAGER", "TECHNICIAN", "SELLER_STAFF", "KIOSK", "SYSTEM"], "GET",
            "/api/chats/{chatId:guid}/messages",
            "/api/chats/{chatId:guid}/messages/{messageId:guid}/image");
        Add(["ADMIN", "STAFF", "SELLER", "CUSTOMER", "OPERATIONS_MANAGER", "TECHNICIAN", "SELLER_STAFF", "KIOSK", "SYSTEM"], "POST",
            "/api/chats/{chatId:guid}/messages",
            "/api/chats/{chatId:guid}/images",
            "/api/chats/{chatId:guid}/read");
        Add(["CUSTOMER", "SELLER"], "GET", "/api/member/profile");
        Add(["CUSTOMER", "SELLER"], "POST", "/api/member/profile", "/api/member/password", "/api/member/shop", "/api/member/google/link");
        Add(["CUSTOMER", "SELLER"], "GET", "/api/member/history");
        Add(["CUSTOMER"], "GET", "/api/member/preorders", "/api/member/kiosks/{kioskId:guid}/catalog/accessories", "/api/member/sellers/{sellerId:guid}/catalog/accessories");
        Add(["CUSTOMER"], "POST", "/api/member/preorders", "/api/member/preorders/{requestId:guid}/accept", "/api/member/preorders/{requestId:guid}/cancel", "/api/member/preorders/{requestId:guid}/payment-link");
        Add(["ADMIN", "SELLER"], "GET", "/api/sellers/{sellerId:guid}/preorders");
        Add(["ADMIN", "SELLER"], "POST", "/api/sellers/{sellerId:guid}/preorders/{requestId:guid}/quote", "/api/sellers/{sellerId:guid}/preorders/{requestId:guid}/cancel");
        Add(["SELLER"], "POST", "/api/sellers/{sellerId:guid}/preorders/{requestId:guid}/chat/open");
        Add(["SELLER"], "POST", "/api/sellers/{sellerId:guid}/preorders/{requestId:guid}/assignment", "/api/sellers/{sellerId:guid}/preorders/{requestId:guid}/fulfill", "/api/me/preorders/{requestId:guid}/loading-access");
        Add(["ADMIN"], "GET", "/api/admin/preorders");
        Add(["ADMIN"], "GET", "/api/admin/sellers/{sellerId:guid}/orders", "/api/admin/sellers/{sellerId:guid}/orders/{orderId:guid}");
        Add(["ADMIN"], "POST", "/api/admin/preorders/{requestId:guid}/cancel");
        Add([], "POST", "/api/receipts/{orderId:guid}/evidence");
        Add(["ADMIN"], "GET", "/api/admin/evidence/{attachmentId:guid}");
        Add(["ADMIN"], "POST", "/api/admin/evidence/{purpose}/{resourceId:guid}");
        Add(["ADMIN"], "GET", "/api/admin/evidence/{purpose}/{resourceId:guid}");
        Add(["ADMIN", "SELLER"], "POST", "/api/sellers/{sellerId:guid}/slots/{slotId:guid}/evidence/{purpose}");
        Add([], "GET", "/health", "/api/kiosks", "/api/auth/config", "/api/kiosk-packages");
        Add(["CUSTOMER"], "POST", "/api/member/kiosk-applications");
        Add(["CUSTOMER", "SELLER"], "POST", "/api/member/kiosk-applications/{id:guid}/payment-link", "/api/member/kiosk-applications/{id:guid}/cancel");
        Add(["SELLER"], "POST", "/api/me/kiosk-applications");
        Add(["CUSTOMER", "SELLER"], "GET", "/api/member/kiosk-applications/current");
        Add(["CUSTOMER", "SELLER", "ADMIN"], "POST", "/api/member/kiosk-applications/{id:guid}/reconcile");
        Add(["ADMIN", "OPERATIONS_MANAGER"], "GET", "/api/operations/kiosk-applications", "/api/operations/kiosk-applications/{id:guid}", "/api/operations/kiosk-applications/{id:guid}/evidence/{attachmentId:guid}");
        Add(["OPERATIONS_MANAGER"], "POST", "/api/operations/kiosk-applications/{id:guid}/confirm", "/api/operations/kiosk-applications/{id:guid}/schedule", "/api/operations/kiosk-applications/{id:guid}/rework", "/api/operations/kiosk-applications/{id:guid}/handover", "/api/operations/kiosk-applications/{id:guid}/reject", "/api/operations/kiosk-applications/{id:guid}/platform-failure", "/api/operations/kiosks/enroll", "/api/operations/kiosks/{id:guid}/provision-key");
        Add(["OPERATIONS_MANAGER"], "DELETE", "/api/operations/kiosks/{id:guid}");
        Add(["OPERATIONS_MANAGER"], "PUT", "/api/operations/kiosk-pricing");
        Add(["OPERATIONS_MANAGER"], "GET", "/api/operations/eligible-kiosks");
        Add(["TECHNICIAN"], "GET", "/api/staff/kiosk-installations", "/api/staff/kiosk-installations/{id:guid}", "/api/staff/kiosk-installations/{id:guid}/evidence", "/api/staff/kiosk-installations/{id:guid}/evidence/{attachmentId:guid}");
        Add(["TECHNICIAN"], "POST", "/api/staff/kiosk-installations/{id:guid}/start", "/api/staff/kiosk-installations/{id:guid}/evidence/upload", "/api/staff/kiosk-installations/{id:guid}/evidence", "/api/staff/kiosk-installations/{id:guid}/submit");
        Add(["ADMIN"], "GET", "/api/admin/kiosk-applications/refunds", "/api/admin/kiosk-applications/{id:guid}/refund/proof/{attachmentId:guid}");
        Add(["ADMIN"], "POST", "/api/admin/kiosk-applications/{id:guid}/refund/approve", "/api/admin/kiosk-applications/{id:guid}/refund/confirm", "/api/admin/kiosk-applications/{id:guid}/refund/bank-details", "/api/admin/kiosk-applications/{id:guid}/refund/evidence/upload");
        // KioskTerminations
        Add(["SELLER"], "POST", "/api/sellers/{sellerId:guid}/kiosks/{kioskId:guid}/termination-requests");
        Add(["SELLER"], "GET", "/api/sellers/{sellerId:guid}/kiosks/{kioskId:guid}/termination-requests/current");
        Add(["OPERATIONS_MANAGER"], "GET", "/api/operations/kiosk-termination-requests");
        Add(["OPERATIONS_MANAGER"], "POST", "/api/operations/kiosk-termination-requests/{id:guid}/evidence/upload", "/api/operations/kiosk-termination-requests/{id:guid}/review", "/api/operations/kiosk-termination-requests/{id:guid}/complete");
        Add([], "POST", "/api/auth/login", "/api/auth/admin/login", "/api/auth/refresh", "/api/auth/logout", "/api/sellers", "/api/receipts/lookup", "/api/payments/webhook");
        // SellerPaymentChannels
        Add([], "POST", "/api/payments/channels/{versionId:guid}/webhook");
        Add(["ADMIN", "SELLER"], "GET", "/api/sellers/{sellerId:guid}/payment-channel");
        Add(["ADMIN"], "PUT", "/api/sellers/{sellerId:guid}/payment-channel");
        Add(["ADMIN", "SELLER"], "POST", "/api/sellers/{sellerId:guid}/payment-channel/verify");
        Add(["ADMIN", "SELLER"], "PATCH", "/api/sellers/{sellerId:guid}/payment-channel/status");
        Add(["ADMIN"], "GET", "/api/admin/payment-channels");
        // SellerPaymentsEndpoints
        Add(["ADMIN", "SELLER"], "GET", "/api/sellers/{sellerId:guid}/payments", "/api/sellers/{sellerId:guid}/payments/{paymentId:guid}");
        Add(["ADMIN", "SELLER"], "POST", "/api/sellers/{sellerId:guid}/payments/{paymentId:guid}/reconcile");
        Add(["ADMIN", "SELLER"], "GET", "/api/sellers/{sellerId:guid}/reports/sales");
        // SellerRefunds
        Add(["SELLER"], "GET", "/api/sellers/{sellerId:guid}/refunds", "/api/sellers/{sellerId:guid}/refunds/{refundId:guid}");
        Add(["SELLER"], "POST", "/api/sellers/{sellerId:guid}/refunds/{refundId:guid}/bank-details", "/api/sellers/{sellerId:guid}/refunds/{refundId:guid}/evidence/upload", "/api/sellers/{sellerId:guid}/refunds/{refundId:guid}/submit-transfer");
        Add(["ADMIN"], "GET", "/api/admin/refunds/{refundId:guid}/seller-submission");
        Add(["ADMIN"], "GET", "/openapi/{documentName}.json",
            "/api/admin/sellers", "/api/admin/slots", "/api/admin/kiosks",
            "/api/admin/reports/v_admin_queue", "/api/admin/reports/v_refund_queue", "/api/admin/reports/v_revenue_daily",
            "/api/admin/reports/v_platform_revenue", "/api/admin/reports/v_ai_effectiveness",
            "/api/admin/incidents", "/api/admin/incidents/{incidentId:guid}",
            "/api/admin/complaints", "/api/admin/complaints/{complaintId:guid}",
            "/api/admin/refunds", "/api/admin/refunds/{refundId:guid}",
            "/api/admin/withdrawals", "/api/admin/withdrawals/{withdrawalId:guid}",
            "/api/admin/accounts", "/api/admin/accounts/{userId:guid}/profile");
        Add(["ADMIN"], "POST", "/api/admin/refunds/{refundId:guid}/bank-details", "/api/admin/withdrawals/{withdrawalId:guid}/bank-details");
        Add(["ADMIN", "SELLER"], "GET", "/api/sellers/{sellerId:guid}",
            "/api/sellers/{sellerId:guid}/subscriptions",
            "/api/sellers/{sellerId:guid}/wallet",
            "/api/sellers/{sellerId:guid}/bank", "/api/sellers/{sellerId:guid}/accessories",
            "/api/me/products/{productId:guid}/photos");
        Add(["ADMIN", "SELLER"], "POST", "/api/me/products/{productId:guid}/photos",
            "/api/sellers/{sellerId:guid}/subscriptions/{subscriptionId:guid}/payment-link");
        // ShopLoyalty
        Add(["CUSTOMER", "SELLER"], "GET", "/api/member/loyalty", "/api/member/loyalty/{sellerId:guid}");
        Add(["SELLER"], "GET", "/api/sellers/{sellerId:guid}/loyalty-settings");
        Add(["SELLER"], "PUT", "/api/sellers/{sellerId:guid}/loyalty-settings");
        Add(["SELLER"], "GET", "/api/me/products");
        Add(["SELLER"], "POST", "/api/me/products");
        Add(["SELLER"], "GET", "/api/me/kiosks/{kioskId:guid}/slots");
        Add(["SELLER"], "GET", "/api/me/kiosks");
        Add(["SELLER"], "DELETE", "/api/me/kiosks/{kioskId:guid}/slots/{slotId:guid}/bouquet");
        Add(["SELLER"], "PUT", "/api/sellers/{sellerId:guid}/products/{productId:guid}");
        Add(["KIOSK"], "POST", "/api/kiosks/{kioskId:guid}/otp/request", "/api/kiosks/{kioskId:guid}/otp/verify");
        Add(["KIOSK", "CUSTOMER", "SELLER"], "GET", "/api/kiosks/{kioskId:guid}/catalog", "/api/kiosks/{kioskId:guid}/catalog/items",
            "/api/kiosks/{kioskId:guid}/catalog/accessories", "/api/kiosks/{kioskId:guid}/checkouts/{checkoutId:guid}",
            "/api/kiosks/{kioskId:guid}/surveys/{surveyId:guid}");
        Add(["KIOSK", "CUSTOMER", "SELLER"], "POST", "/api/kiosks/{kioskId:guid}/checkouts/{checkoutId:guid}/payment-link",
            "/api/kiosks/{kioskId:guid}/checkouts/{checkoutId:guid}/cancel");
        Add(["CUSTOMER", "SELLER"], "GET", "/api/kiosks/{kioskId:guid}/customer/history", "/api/kiosks/{kioskId:guid}/customer/points");
        Add(["CUSTOMER", "SELLER"], "GET", "/api/kiosks/{kioskId:guid}/pickup/orders", "/api/kiosks/{kioskId:guid}/pickup/orders/{orderId:guid}");
        Add(["CUSTOMER", "SELLER"], "POST", "/api/kiosks/{kioskId:guid}/pickup/orders/{orderId:guid}/open");
        // PreorderCapacity
        Add([], "GET", "/api/kiosks/{kioskId:guid}/preorder-availability");
        // KioskCustomerFlows (kiosk-support)
        Add([], "GET", "/api/kiosk-support/{kioskId:guid}");
        Add([], "POST", "/api/kiosk-support/{kioskId:guid}/device");
        // StaffPreorders
        Add(["SELLER_STAFF"], "GET", "/api/staff/tasks/{taskId:guid}/preorders");
        Add(["SELLER_STAFF"], "POST", "/api/staff/tasks/{taskId:guid}/preorders/{requestId:guid}/fulfill", "/api/staff/tasks/{taskId:guid}/preorders/{requestId:guid}/loading-access");
        // SellerStaffChat
        Add(["SELLER"], "POST", "/api/sellers/{sellerId:guid}/staff/{staffId:guid}/chat/open");
        Add(["SELLER_STAFF"], "POST", "/api/staff/chats/open");
        Add(["SELLER", "SELLER_STAFF"], "GET", "/api/seller-staff/chats", "/api/seller-staff/chats/{chatId:guid}/messages", "/api/seller-staff/chats/{chatId:guid}/messages/{messageId:guid}/image");
        Add(["SELLER", "SELLER_STAFF"], "POST", "/api/seller-staff/chats/{chatId:guid}/read", "/api/seller-staff/chats/{chatId:guid}/messages", "/api/seller-staff/chats/{chatId:guid}/images");
        // AccountHierarchyEndpoints (new detail/edit routes)
        Add(["ADMIN"], "GET", "/api/admin/managers/{id:guid}");
        Add(["ADMIN"], "PUT", "/api/admin/managers/{id:guid}");
        Add(["OPERATIONS_MANAGER"], "GET", "/api/operations/technicians/{id:guid}");
        Add(["OPERATIONS_MANAGER"], "PUT", "/api/operations/technicians/{id:guid}");
        Add(["OPERATIONS_MANAGER"], "POST", "/api/operations/customers");
        Add(["OPERATIONS_MANAGER"], "GET", "/api/operations/customers", "/api/operations/customers/{id:guid}");
        Add(["OPERATIONS_MANAGER"], "PUT", "/api/operations/customers/{id:guid}");
        Add(["OPERATIONS_MANAGER"], "PATCH", "/api/operations/customers/{id:guid}/status");
        // OperationsSellerEndpoints
        Add(["OPERATIONS_MANAGER"], "GET", "/api/operations/sellers", "/api/operations/sellers/{sellerId:guid}", "/api/operations/sellers/{sellerId:guid}/status-history", "/api/operations/sellers/{sellerId:guid}/accounts");
        Add(["OPERATIONS_MANAGER"], "PUT", "/api/operations/sellers/{sellerId:guid}", "/api/operations/sellers/{sellerId:guid}/accounts/{userId:guid}");
        Add(["OPERATIONS_MANAGER"], "GET", "/api/operations/sellers/{sellerId:guid}/kiosks");
        Add(["OPERATIONS_MANAGER"], "PATCH", "/api/operations/sellers/{sellerId:guid}/status");
        // Flower presence is a portal Account read, not a kiosk-scoped customer session.
        Add(["ADMIN", "SELLER", "CUSTOMER", "OPERATIONS_MANAGER", "TECHNICIAN", "SELLER_STAFF"], "GET", "/api/kiosks/{id:guid}/flower-presence");
        // Seller seasonal analytics remain portal-only and tenant-scoped.
        Add(["ADMIN", "SELLER"], "GET", "/api/sellers/{sellerId:guid}/ai/seasonal-sales", "/api/sellers/{sellerId:guid}/ai/sales.csv", "/api/sellers/{sellerId:guid}/ai/seasonal-advice");
        Add(["ADMIN", "SELLER"], "POST", "/api/sellers/{sellerId:guid}/ai/seasonal-forecast");
        return entries.ToArray();

        void Add(string[] roles, string method, params string[] paths)
        {
            entries.AddRange(paths.Select(path => new Access(method, path, roles)));
        }
    }
}
