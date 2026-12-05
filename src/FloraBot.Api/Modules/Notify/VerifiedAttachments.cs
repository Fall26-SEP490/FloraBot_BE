using Npgsql;

namespace FloraBot.Api.Modules.Notify;

public sealed record AttachmentMetadata(Guid Id, string Url, string MimeType, int SizeBytes, string Sha256,
    bool IsCover, int SortOrder);

public static class VerifiedAttachments
{
    public static async Task<List<AttachmentMetadata>> ProductPhotosAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid product, int page, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand("""
            SELECT id,file_url,mime_type,size_bytes,sha256,is_cover,sort_order FROM notify.attachments
            WHERE owner_service='catalog' AND owner_type='flower_product' AND owner_id=@product AND phase='PRODUCT'
              AND NOT is_hidden
            ORDER BY is_cover DESC,sort_order,created_at,id LIMIT 21 OFFSET @offset
            """, connection, transaction);
        command.Parameters.AddWithValue("product", product);
        command.Parameters.AddWithValue("offset", (page - 1) * 20);
        var rows = new List<AttachmentMetadata>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            rows.Add(new(reader.GetGuid(0), reader.GetString(1), reader.GetString(2), checked((int)reader.GetInt64(3)), reader.GetString(4), reader.GetBoolean(5), reader.GetInt32(6)));
        return rows;
    }

    public static async Task SetMetadataAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid id, VerifiedMedia media, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand("""
            UPDATE notify.attachments SET mime_type=@mime,size_bytes=@size,sha256=@hash
            WHERE id=@id AND file_url=@url
            """, connection, transaction);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("url", media.Url);
        command.Parameters.AddWithValue("mime", media.MimeType);
        command.Parameters.AddWithValue("size", media.SizeBytes);
        command.Parameters.AddWithValue("hash", media.Sha256);
        if (await command.ExecuteNonQueryAsync(ct) != 1) throw new InvalidOperationException("Attachment metadata could not be recorded.");
    }

    internal static async Task<bool> TryReorderProductPhotosAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, Guid productId, IReadOnlyList<Guid> photoIds, CancellationToken ct)
    {
        await using (var check = new NpgsqlCommand("""
            SELECT array_agg(id ORDER BY id) FROM notify.attachments
            WHERE owner_service='catalog' AND owner_type='flower_product'
              AND owner_id=@product AND phase='PRODUCT' AND NOT is_hidden
            """, connection, transaction))
        {
            check.Parameters.AddWithValue("product", productId);
            var existing = await check.ExecuteScalarAsync(ct) as Guid[] ?? [];
            if (existing.Length != photoIds.Count || existing.Except(photoIds).Any())
                return false;
        }
        await using (var clear = new NpgsqlCommand("""
            UPDATE notify.attachments SET is_cover=false
            WHERE owner_service='catalog' AND owner_type='flower_product'
              AND owner_id=@product AND phase='PRODUCT' AND NOT is_hidden
            """, connection, transaction))
        {
            clear.Parameters.AddWithValue("product", productId);
            await clear.ExecuteNonQueryAsync(ct);
        }
        for (var position = 0; position < photoIds.Count; position++)
        {
            await using var order = new NpgsqlCommand("""
                UPDATE notify.attachments SET sort_order=@position,is_cover=@cover
                WHERE id=@id AND owner_id=@product AND owner_service='catalog'
                  AND owner_type='flower_product' AND phase='PRODUCT' AND NOT is_hidden
                """, connection, transaction);
            order.Parameters.AddWithValue("position", position + 1);
            order.Parameters.AddWithValue("cover", position == 0);
            order.Parameters.AddWithValue("id", photoIds[position]);
            order.Parameters.AddWithValue("product", productId);
            await order.ExecuteNonQueryAsync(ct);
        }
        return true;
    }

    internal static async Task<bool> TryHideProductPhotoAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, Guid productId, Guid photoId, CancellationToken ct)
    {
        await using (var hide = new NpgsqlCommand("""
            UPDATE notify.attachments SET is_hidden=true,is_cover=false
            WHERE id=@id AND owner_id=@product AND owner_service='catalog'
              AND owner_type='flower_product' AND phase='PRODUCT' AND NOT is_hidden
            """, connection, transaction))
        {
            hide.Parameters.AddWithValue("id", photoId);
            hide.Parameters.AddWithValue("product", productId);
            if (await hide.ExecuteNonQueryAsync(ct) != 1) return false;
        }
        await using (var cover = new NpgsqlCommand("""
            UPDATE notify.attachments SET is_cover=true WHERE id=(
              SELECT id FROM notify.attachments WHERE owner_service='catalog'
                AND owner_type='flower_product' AND owner_id=@product
                AND phase='PRODUCT' AND NOT is_hidden
              ORDER BY is_cover DESC,sort_order,created_at,id LIMIT 1)
              AND NOT EXISTS (
                SELECT 1 FROM notify.attachments WHERE owner_service='catalog'
                  AND owner_type='flower_product' AND owner_id=@product
                  AND phase='PRODUCT' AND NOT is_hidden AND is_cover)
            """, connection, transaction))
        {
            cover.Parameters.AddWithValue("product", productId);
            await cover.ExecuteNonQueryAsync(ct);
        }
        return true;
    }

    internal static async Task<(bool IsCover, int SortOrder)> AssignProductPhotoLayoutAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid productId, Guid id, CancellationToken ct)
    {
        await using (var layout = new NpgsqlCommand("""
            UPDATE notify.attachments SET
              sort_order=coalesce((SELECT max(sort_order)+1 FROM notify.attachments
                WHERE owner_service='catalog' AND owner_type='flower_product'
                  AND owner_id=@product AND phase='PRODUCT' AND NOT is_hidden AND id<>@id),1),
              is_cover=NOT EXISTS (SELECT 1 FROM notify.attachments
                WHERE owner_service='catalog' AND owner_type='flower_product'
                  AND owner_id=@product AND phase='PRODUCT' AND NOT is_hidden
                  AND is_cover AND id<>@id)
            WHERE id=@id RETURNING is_cover,sort_order
            """, connection, transaction))
        {
            layout.Parameters.AddWithValue("id", id);
            layout.Parameters.AddWithValue("product", productId);
            await using var reader = await layout.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct)) throw new InvalidOperationException("Uploaded photo not found.");
            return (reader.GetBoolean(0), reader.GetInt32(1));
        }
    }
}
