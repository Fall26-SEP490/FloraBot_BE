using FloraBot.Api.Data;
using Microsoft.EntityFrameworkCore;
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

    public static Task<AccountScope?> ReadAccountScopeAsync(FloraDbContext db, Guid actor, CancellationToken ct) =>
        db.Users.AsNoTracking()
            .Where(user => user.Id == actor)
            .Select(user => new AccountScope(user.Role, user.Status, user.SellerId))
            .SingleOrDefaultAsync(ct);

    internal sealed record AccountScope(string Role, string Status, Guid? SellerId);

    public static async Task<bool> HasActiveRoleForShareAsync(NpgsqlConnection conn, NpgsqlTransaction? tx,
        Guid actor, string role, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand("SELECT 1 FROM identity.users WHERE id=@id AND role=@role AND status='ACTIVE' FOR SHARE", conn, tx);
        cmd.Parameters.AddWithValue("id", actor);
        cmd.Parameters.AddWithValue("role", role);
        return await cmd.ExecuteScalarAsync(ct) is not null;
    }

    public static async Task<bool> IsActiveSellerForShareAsync(NpgsqlConnection conn, NpgsqlTransaction tx, Guid actor, Guid seller, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand("""
            SELECT 1 FROM identity.users u JOIN identity.sellers s ON s.id=u.seller_id
            WHERE u.id=@actor AND u.role='SELLER' AND u.status='ACTIVE'
              AND s.id=@seller AND s.status='ACTIVE' FOR SHARE OF u,s
            """, conn, tx);
        cmd.Parameters.AddWithValue("actor", actor);
        cmd.Parameters.AddWithValue("seller", seller);
        return await cmd.ExecuteScalarAsync(ct) is not null;
    }

    public static Task<bool> IsActiveAdminAsync(FloraDbContext db, Guid actor, CancellationToken ct) =>
        db.Users.AsNoTracking().AnyAsync(user => user.Id == actor && user.Role == "ADMIN" && user.Status == "ACTIVE", ct);

    public static async Task<bool> IsActiveAdminOrSellerOwnerAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, Guid actor, Guid owner, CancellationToken ct)
    {
        await using var userCheck = new NpgsqlCommand("SELECT 1 FROM identity.users WHERE id=@actor AND status='ACTIVE' AND (role='ADMIN' OR (role='SELLER' AND seller_id=@owner))", connection, transaction);
        userCheck.Parameters.AddWithValue("actor", actor);
        userCheck.Parameters.AddWithValue("owner", owner);
        return await userCheck.ExecuteScalarAsync(ct) is not null;
    }
}
