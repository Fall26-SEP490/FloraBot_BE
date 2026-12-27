using System.Security.Claims;
using FloraBot.Api.Auth;
using FloraBot.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace FloraBot.Api.Modules.Identity;

public sealed record OpenMemberShopRequest(string ShopName, string Phone, string Address);

public static class Registration
{
    public static void MapRegistration(this WebApplication app)
    {
        app.MapPost("/api/member/shop", async (OpenMemberShopRequest input, HttpContext http, FloraDbContext db, TokenService tokens, CancellationToken ct) =>
        {
            var role = http.User.FindFirstValue("role");
            if (role != "SELLER")
            {
                return Results.Problem(statusCode: 410, detail: "Đăng ký mở shop trực tiếp đã ngừng hỗ trợ. Vui lòng nộp hồ sơ thuê kiosk hàng năm qua /api/member/kiosk-applications.");
            }
            var userId = Guid.Parse(http.User.FindFirstValue("sub")!);
            var user = await db.Users.AsNoTracking().SingleAsync(x => x.Id == userId, ct);
            return await AuthEndpoints.SignIn(user, db, tokens, http);
        }).RequireAuthorization("MemberIdentity").RequireRateLimiting("auth").WithTags("Identity").Produces<SessionResponse>();

    }
}
