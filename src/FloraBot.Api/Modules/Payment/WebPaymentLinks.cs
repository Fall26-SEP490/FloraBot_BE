using System.Security.Claims;
using FloraBot.Api.Modules.Ordering;
using Npgsql;

namespace FloraBot.Api.Modules.Payment;

public static class WebPaymentLinks
{
    public static void MapWebPaymentLinks(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/member/preorders/{requestId:guid}/payment-link",
            async (Guid requestId, HttpContext http, NpgsqlDataSource source, IPayOsClientResolver resolver, ILoggerFactory loggerFactory, CancellationToken ct) =>
            {
                var logger = loggerFactory.CreateLogger("FloraBot.Api.Modules.Payment.WebPaymentLinks");
                var checkout = await WebOrders.MemberCheckoutAsync(source, requestId, Guid.Parse(http.User.FindFirstValue("sub")!), ct);
                if (checkout is null) return Results.NotFound();

                await using var window = source.CreateCommand("""
                    SELECT EXISTS(SELECT FROM ordering.web_requests r JOIN flow.lease_window w ON w.id=r.kiosk_id
                        WHERE r.id=@request AND (r.pickup_at>w.cutoff OR public.app_now()>=w.cutoff OR flow.is_kiosk_terminating(w.id)))
                    """);
                window.Parameters.AddWithValue("request", requestId);
                if (await window.ExecuteScalarAsync(ct) is true)
                    return Results.Problem(statusCode: 409, detail: "Tủ không còn nhận đơn vào giờ này. Vui lòng chọn tủ khác.");

                await using var connection = await source.OpenConnectionAsync(ct);
                await using var transaction = await connection.BeginTransactionAsync(ct);
                http.Response.Headers.CacheControl = "no-store";
                return await SellerCheckoutPaymentLinks.CreateAsync(connection, transaction, checkout.Value, null, resolver, logger, ct);
            }).RequireAuthorization("PreorderCustomer").Produces<PaymentLinkResponse>();
    }
}
