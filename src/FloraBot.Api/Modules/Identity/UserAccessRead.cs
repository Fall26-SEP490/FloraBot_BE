using Npgsql;

namespace FloraBot.Api.Modules.Identity;

internal static class UserAccessRead
{
    public static async Task<bool> IsActiveAdminAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction,
        Guid actor, CancellationToken ct)
    {
        // Commands that change business state keep the actor's status stable until commit.
        const string query = "SELECT 1 FROM identity.users WHERE id=@actor AND role='ADMIN' AND status='ACTIVE'";
        await using var command = new NpgsqlCommand(transaction is null ? query : query + " FOR SHARE",
            connection, transaction);
        command.Parameters.AddWithValue("actor", actor);
        return await command.ExecuteScalarAsync(ct) is not null;
    }
}
