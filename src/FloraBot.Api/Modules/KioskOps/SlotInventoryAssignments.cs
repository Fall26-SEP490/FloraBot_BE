using FloraBot.Api.Infrastructure;
using Npgsql;
using NpgsqlTypes;

namespace FloraBot.Api.Modules.KioskOps;

internal static class SlotInventoryAssignments
{
    // Slot writes and assignment creation take the same transaction lock before locking domain rows.
    public static async Task LockAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid slotId, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(
            "SELECT pg_advisory_xact_lock(hashtextextended('inventory-slot:' || @slot::text, 0))",
            connection, transaction);
        command.Parameters.AddWithValue("slot", slotId);
        await command.ExecuteNonQueryAsync(ct);
    }

    private const string ActiveAssignments = """
        FROM kiosk_ops.staff_inventory_tasks i
        JOIN kiosk_ops.staff_tasks t ON t.id=i.task_id
        JOIN kiosk_ops.slots s ON s.id=i.slot_id AND s.kiosk_id=t.kiosk_id AND s.current_seller_id=t.seller_id
        WHERE s.zone='WALK_IN' AND t.seller_id=@seller
          AND t.status IN ('ASSIGNED','IN_PROGRESS','SUBMITTED')
          AND NOT EXISTS (SELECT 1 FROM kiosk_ops.staff_quality_tasks q WHERE q.task_id=t.id)
        """;

    public static async Task<bool> HasActiveAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid slotId, Guid sellerId, CancellationToken ct, Guid? allowedTask = null)
    {
        await using var command = new NpgsqlCommand(
            "SELECT 1 " + ActiveAssignments + " AND s.id=@slot AND t.id IS DISTINCT FROM @allowed LIMIT 1",
            connection, transaction);
        command.Parameters.AddWithValue("slot", slotId);
        command.Parameters.AddWithValue("seller", sellerId);
        command.Parameters.Add("allowed", NpgsqlDbType.Uuid).Value = (object?)allowedTask ?? DBNull.Value;
        return await command.ExecuteScalarAsync(ct) is not null;
    }

    public static async Task<Dictionary<Guid, SellerSlotInventoryTask>> ReadAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, Guid kioskId, Guid sellerId, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand("""
            SELECT DISTINCT ON(s.id) s.id,t.id,i.action,t.status,t.version,
                NOT EXISTS (
                    SELECT 1 FROM kiosk_ops.slot_maintenance_sessions ms
                    WHERE ms.id=t.id AND ms.stage NOT IN ('Completed','Recovered'))
            """ + " " + ActiveAssignments + """
              AND t.kiosk_id=@kiosk ORDER BY s.id,t.created_at,t.id
            """, connection, transaction);
        command.Parameters.AddWithValue("kiosk", kioskId);
        command.Parameters.AddWithValue("seller", sellerId);
        var assignments = new Dictionary<Guid, SellerSlotInventoryTask>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            assignments.Add(reader.GetGuid(0), new(reader.GetGuid(1), reader.GetString(2), reader.GetString(3),
                reader.GetInt32(4), reader.GetBoolean(5)));
        return assignments;
    }

    public static IResult Conflict() => Results.Problem(statusCode: 409,
        detail: "Ô đã được giao cho nhân viên. Hãy chờ công việc hoàn thành hoặc hủy công việc.");
}
