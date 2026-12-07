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
              AND EXISTS(SELECT 1 FROM kiosk_ops.slots s WHERE s.hold_order_id=o.id AND s.status='HELD' AND s.hold_until>public.app_now())
            RETURNING w.id
            """, connection, transaction))
        await using (var reader = await reminder.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct)) candidates.Add((reader.GetGuid(0), "REMINDER"));

        await using (var ready = new NpgsqlCommand("""
            UPDATE ordering.preorder_retrievals r SET ready_email_queued_at=public.app_now()
            WHERE r.state='STORE_READY' AND r.ready_email_queued_at IS NULL
              AND r.store_pickup_before>public.app_now()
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
            SELECT u.email,w.pickup_before,w.display_snapshot->>'product',s.shop_name,s.phone,
                   r.store_address,r.store_hours,r.store_pickup_before,r.store_pickup_code
            FROM ordering.web_requests w
            JOIN identity.users u ON u.id=w.customer_id AND u.status='ACTIVE'
            JOIN identity.sellers s ON s.id=w.seller_id
            JOIN ordering.orders o ON o.id=w.order_id
            LEFT JOIN ordering.preorder_retrievals r ON r.request_id=w.id
            WHERE w.id=@request AND w.kind='CUSTOM' AND o.status IN ('PAID','DISPENSING')
              AND (
                (@kind='REMINDER' AND w.state='ORDERED' AND w.pickup_reminder_sent_at IS NULL
                  AND w.pickup_before>public.app_now() AND w.pickup_before<=public.app_now()+interval '2 hours'
                  AND EXISTS(SELECT 1 FROM kiosk_ops.slots slot
                    WHERE slot.hold_order_id=o.id AND slot.status='HELD' AND slot.hold_until>public.app_now()))
                OR (@kind='STORE_PICKUP_READY' AND w.state='STORE_PICKUP_READY' AND r.state='STORE_READY'
                  AND r.ready_email_sent_at IS NULL AND r.store_pickup_before>public.app_now()
                  AND r.store_pickup_code IS NOT NULL)
              )
            """, connection);
        command.Parameters.AddWithValue("request", message.RequestId);
        command.Parameters.AddWithValue("kind", message.Kind ?? string.Empty);
        await using var reader = await command.ExecuteReaderAsync();
        if (!await reader.ReadAsync()) return;
        var email = reader.IsDBNull(0) ? "" : reader.GetString(0);
        if (!EmailSettings.IsAddress(email)) return;
        var deadline = VietnamTime(reader.GetFieldValue<DateTimeOffset>(1));
        var flower = reader.IsDBNull(2) ? "Bó hoa đặt trước" : reader.GetString(2);
        var shop = reader.GetString(3);
        var phone = reader.IsDBNull(4) ? null : reader.GetString(4);
        string subject; string text; string deliveryId; string update;
        if (message.Kind == "REMINDER")
        {
            subject = "FloraBot: Sắp hết hạn nhận hoa tại kiosk";
            text = $"Chào bạn,\n\nĐơn {flower} của bạn sẽ hết hạn nhận lúc {deadline} (giờ Việt Nam). Vui lòng đến đúng kiosk và dùng mã OTP đã nhận để lấy hoa trước thời điểm này.";
            deliveryId = $"preorder-pickup-reminder:{message.RequestId}";
            update = "UPDATE ordering.web_requests SET pickup_reminder_sent_at=public.app_now() WHERE id=@request AND pickup_reminder_sent_at IS NULL";
        }
        else
        {
            subject = "FloraBot: Hoa đã sẵn sàng tại cửa hàng";
            var address = reader.GetString(5);
            var hours = reader.GetString(6);
            var storeDeadline = VietnamTime(reader.GetFieldValue<DateTimeOffset>(7));
            var code = reader.GetString(8);
            var contact = string.IsNullOrWhiteSpace(phone) ? "" : $"\nLiên hệ shop: {phone}.";
            text = $"Chào bạn,\n\nĐơn {flower} đã sẵn sàng tại {shop}.\nĐịa chỉ: {address}\nGiờ nhận: {hours}\nNhận trước: {storeDeadline} (giờ Việt Nam).\nMã nhận tại shop: {code}.{contact}\n\nVui lòng cung cấp mã cho shop khi nhận hoa.";
            deliveryId = $"preorder-store-handoff:{message.RequestId}";
            update = "UPDATE ordering.preorder_retrievals SET ready_email_sent_at=public.app_now() WHERE request_id=@request AND ready_email_sent_at IS NULL";
        }
        await reader.DisposeAsync();
        await delivery.SendOnceAsync(deliveryId, new TransactionalEmail(email, subject, text), CancellationToken.None);
        await using var mark = new NpgsqlCommand(update, connection); mark.Parameters.AddWithValue("request", message.RequestId);
        await mark.ExecuteNonQueryAsync();
        logger.LogInformation("Sent preorder pickup {Kind} email for {RequestId}", message.Kind, message.RequestId);
    }
    private static string VietnamTime(DateTimeOffset time) =>
        time.ToOffset(TimeSpan.FromHours(7)).ToString("HH:mm dd/MM/yyyy");
}
