using System.Text.Json.Nodes;
using Npgsql;
using NpgsqlTypes;

namespace FloraBot.Api.Modules.KioskOps;

internal static class RentalContract
{
    internal const string Version = "kiosk-lease-v1";
    internal static bool Matches(JsonObject input, string name, int slots, long fee) =>
        JsonNode.DeepEquals(input["contractAccepted"], JsonValue.Create(true)) &&
        JsonNode.DeepEquals(input["contractVersion"], JsonValue.Create(Version)) &&
        JsonNode.DeepEquals(input["typeName"], JsonValue.Create(name)) &&
        JsonNode.DeepEquals(input["slots"], JsonValue.Create(slots)) &&
        JsonNode.DeepEquals(input["fee"], JsonValue.Create(fee));

    internal static async Task<IResult> SubmitAsync(JsonObject input, Guid actor, Guid typeId,
        NpgsqlDataSource data, CancellationToken ct)
    {
        if (!JsonNode.DeepEquals(input["contractAccepted"], JsonValue.Create(true)))
            return Results.Problem(statusCode: 400, detail: "Hãy đọc và đồng ý với hợp đồng thuê kiosk trước khi nộp hồ sơ.");
        await using var connection = await data.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        await using var offer = new NpgsqlCommand(
            "SELECT name, slots, fee FROM kiosk_ops.rental_types WHERE id=@type AND enabled FOR SHARE", connection, transaction);
        offer.Parameters.AddWithValue("type", typeId);
        await using (var row = await offer.ExecuteReaderAsync(ct))
        {
            if (!await row.ReadAsync(ct) || !Matches(input, row.GetString(0), row.GetInt32(1), row.GetInt64(2)))
                return Results.Problem(statusCode: 409, detail: "Hợp đồng hoặc loại tủ đã thay đổi. Hãy tải lại và xác nhận lại hợp đồng.");
            KioskApplications.SetInitialRentalLayout(input, row.GetInt32(1));
        }
        await using var submit = new NpgsqlCommand("SELECT flow.rental_action(@actor,@body)", connection, transaction);
        submit.Parameters.AddWithValue("actor", actor);
        submit.Parameters.AddWithValue("body", NpgsqlDbType.Jsonb, input.ToJsonString());
        var id = (Guid)(await submit.ExecuteScalarAsync(ct))!;
        await using var save = new NpgsqlCommand("""
            UPDATE kiosk_ops.rental_requests r SET contract_acceptance=jsonb_build_object(
                'acceptedBy',r.owner_id,'acceptedAt',clock_timestamp(),'version',@version,
                'typeId',t.id,'typeName',t.name,'fee',t.fee,'months',12,'slots',t.slots,'walk',r.walk,
                'shop',r.shop,'phone',r.phone,'address',r.address,'name',r.desired_name)
            FROM kiosk_ops.rental_types t
            WHERE r.id=@id AND r.owner_id=@actor AND r.type_id=t.id AND t.id=@type AND r.contract_acceptance IS NULL
            """, connection, transaction);
        save.Parameters.AddWithValue("version", Version);
        save.Parameters.AddWithValue("actor", actor);
        save.Parameters.AddWithValue("id", id);
        save.Parameters.AddWithValue("type", typeId);
        if (await save.ExecuteNonQueryAsync(ct) != 1)
            throw new InvalidOperationException("Rental acceptance could not be saved.");
        await transaction.CommitAsync(ct);
        return Results.Ok(new RentalActionResponse(id));
    }
}