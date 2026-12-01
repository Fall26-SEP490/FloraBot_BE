using Microsoft.AspNetCore.Http.HttpResults;

namespace FloraBot.Api.Modules.Ordering;

internal static class PickupRejection
{
    internal static ProblemHttpResult? FromDatabase(string flow, string sqlState, string message)
    {
        if (flow != "request_pickup") return null;
        if (sqlState is "55P03" or "40P01")
            return Problem("PICKUP_BUSY", "Tủ đang xử lý phản hồi cửa. Chờ cập nhật rồi thử lại.");
        if (sqlState != "22023") return null;
        var code = message switch
        {
            "Đơn đặt trước phải nhận bằng OTP email tại kiosk." => "PICKUP_PREORDER_OTP_REQUIRED",
            "Cửa đang mở. Nhận hoa và đóng cửa trước khi thao tác tiếp." => "PICKUP_DOOR_OPEN",
            "Tủ đang xử lý phản hồi cửa. Chờ cập nhật rồi thử lại." => "PICKUP_BUSY",
            "Lệnh trước chưa hết hiệu lực. Chờ hết lệnh rồi thử mở lại." => "PICKUP_COMMAND_ACTIVE",
            // Compatibility with the previous migration during a rolling deployment.
            "Lệnh nhận hoa đã kết thúc. Giữ biên nhận và liên hệ shop để kiểm tra." => "PICKUP_COMMAND_ENDED",
            _ => null
        };
        return code is null ? null : Problem(code, message);
    }

    private static ProblemHttpResult Problem(string code, string detail) => TypedResults.Problem(
        statusCode: 409, title: "Chưa thể mở ô nhận hoa", detail: detail,
        extensions: new Dictionary<string, object?> { ["code"] = code });
}
