using DotNetCore.CAP;
using FloraBot.Api.Modules.Notify;
using Npgsql;

namespace FloraBot.Api.Modules.Ordering;

public sealed record PreorderPickupEmailRequested(Guid RequestId, string Kind);

public static class PreorderPickupExpiryEmails
{
    public const string Requested = "florabot.preorder-pickup-email-requested.v1";

    public static async Task<int> EnqueueAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        ICapPublisher publisher, CancellationToken ct)
    {
        var candidates = new List<(Guid RequestId, string Kind)>();
        await using (var reminder = new NpgsqlCommand("""
            UPDATE ordering.web_requests w SET pickup_reminder_queued_at=public.app_now()
            FROM ordering.orders o
            WHERE w.order_id=o.id AND w.kind='CUSTOM' AND w.state='ORDERED'
              AND o.status IN ('PAID','DISPENSING') AND w.pickup_before>public.app_now()
              AND w.pickup_before<=public.app_now()+interval '2 hours'
              AND w.pickup_reminder_queued_at IS NULL
              AND EXISTS(SELECT 1 FROM kiosk_ops.slots s WHERE s.hold_order_id=o.id AND s.status='HELD')
            RETURNING w.id
            """, connection, transaction))
        await using (var reader = await reminder.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct)) candidates.Add((reader.GetGuid(0), "REMINDER"));

        await using (var ready = new NpgsqlCommand("""
            UPDATE ordering.preorder_retrievals r SET ready_email_queued_at=public.app_now()
            WHERE r.state='RETRIEVED_TO_SHOP' AND r.ready_email_queued_at IS NULL
            RETURNING r.request_id
            """, connection, transaction))
        await using (var reader = await ready.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct)) candidates.Add((reader.GetGuid(0), "STORE_PICKUP_READY"));

        foreach (var candidate in candidates)
            await publisher.PublishAsync(Requested, new PreorderPickupEmailRequested(candidate.RequestId, candidate.Kind), cancellationToken: ct);
        return candidates.Count;
    }
}

public sealed class PreorderPickupExpiryEmailSubscriber(EmailSettings settings, NpgsqlDataSource data, EmailDelivery delivery,
    ILogger<PreorderPickupExpiryEmailSubscriber> logger) : ICapSubscribe
{
    [CapSubscribe(PreorderPickupExpiryEmails.Requested)]
    public async Task HandleAsync(PreorderPickupEmailRequested message)
    {
        if (settings.Provider == EmailProvider.Disabled || message.RequestId == Guid.Empty) return;
        await using var connection = await data.OpenConnectionAsync();
        await using var command = new NpgsqlCommand("""
            SELECT u.email,w.state,w.pickup_before,w.display_snapshot->>'product',s.shop_name,s.phone,
                   r.state,r.ready_email_sent_at,w.pickup_reminder_sent_at
            FROM ordering.web_requests w
            JOIN identity.users u ON u.id=w.customer_id AND u.status='ACTIVE'
            JOIN identity.sellers s ON s.id=w.seller_id
            LEFT JOIN ordering.preorder_retrievals r ON r.request_id=w.id
            WHERE w.id=@request
            """, connection);
        command.Parameters.AddWithValue("request", message.RequestId);
        await using var reader = await command.ExecuteReaderAsync();
        if (!await reader.ReadAsync()) return;
        var email = reader.IsDBNull(0) ? "" : reader.GetString(0);
        if (!EmailSettings.IsAddress(email)) return;
        var state = reader.GetString(1);
        var deadline = reader.GetFieldValue<DateTimeOffset>(2).ToOffset(TimeSpan.FromHours(7)).ToString("HH:mm dd/MM/yyyy");
        var flower = reader.IsDBNull(3) ? "Bó hoa đặt trước" : reader.GetString(3);
        var shop = reader.GetString(4);
        var phone = reader.IsDBNull(5) ? null : reader.GetString(5);
        string subject; string text; string deliveryId; string update;
        if (message.Kind == "REMINDER")
        {
            if (state != "ORDERED" || !reader.IsDBNull(8)) return;
            subject = "FloraBot: Còn 2 giờ để nhận hoa";
            text = $"Chào bạn,\n\nĐơn {flower} của bạn sẽ hết hạn nhận lúc {deadline} (giờ Việt Nam). Vui lòng đến đúng kiosk và dùng mã OTP đã nhận để lấy hoa trước thời điểm này.";
            deliveryId = $"preorder-pickup-reminder:{message.RequestId}";
            update = "UPDATE ordering.web_requests SET pickup_reminder_sent_at=public.app_now() WHERE id=@request AND pickup_reminder_sent_at IS NULL";
        }
        else
        {
            if (state != "STORE_PICKUP_READY" || reader.IsDBNull(6) || reader.GetString(6) != "RETRIEVED_TO_SHOP" || !reader.IsDBNull(7)) return;
            subject = "FloraBot: Hoa của bạn đã được đưa về shop";
            var contact = string.IsNullOrWhiteSpace(phone)
                ? $"Vui lòng liên hệ shop {shop} để được hướng dẫn địa điểm và thời gian nhận hoa."
                : $"Vui lòng liên hệ shop {shop} qua số {phone} để được hướng dẫn địa điểm và thời gian nhận hoa.";
            text = $"Chào bạn,\n\nBạn đã quá thời hạn nhận {flower} tại kiosk. Shop đã thu hồi và giữ hoa để bạn đến nhận trực tiếp.\n\n{contact}\n\nĐơn đã thanh toán được giữ theo quy định, không hoàn tiền tự động.";
            deliveryId = $"preorder-store-pickup:{message.RequestId}";
            update = "UPDATE ordering.preorder_retrievals SET ready_email_sent_at=public.app_now() WHERE request_id=@request AND ready_email_sent_at IS NULL";
        }
        await reader.DisposeAsync();
        await delivery.SendOnceAsync(deliveryId, new TransactionalEmail(email, subject, text), CancellationToken.None);
        await using var mark = new NpgsqlCommand(update, connection); mark.Parameters.AddWithValue("request", message.RequestId);
        await mark.ExecuteNonQueryAsync();
        logger.LogInformation("Sent preorder pickup {Kind} email for {RequestId}", message.Kind, message.RequestId);
    }
}
