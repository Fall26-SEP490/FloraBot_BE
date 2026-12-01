using FloraBot.Api.Modules.Ordering;

namespace FloraBot.Api.Tests;

public sealed class PickupRejectionTests
{
    [Theory]
    [InlineData("Cửa đang mở. Nhận hoa và đóng cửa trước khi thao tác tiếp.", "PICKUP_DOOR_OPEN")]
    [InlineData("Tủ đang xử lý phản hồi cửa. Chờ cập nhật rồi thử lại.", "PICKUP_BUSY")]
    [InlineData("Lệnh trước chưa hết hiệu lực. Chờ hết lệnh rồi thử mở lại.", "PICKUP_COMMAND_ACTIVE")]
    [InlineData("Đơn đặt trước phải nhận bằng OTP email tại kiosk.", "PICKUP_PREORDER_OTP_REQUIRED")]
    [InlineData("Lệnh nhận hoa đã kết thúc. Giữ biên nhận và liên hệ shop để kiểm tra.", "PICKUP_COMMAND_ENDED")]
    public void KnownPickupGuardsReturnSpecificConflict(string message, string code)
    {
        var result = PickupRejection.FromDatabase("request_pickup", "22023", message);
        Assert.NotNull(result);
        Assert.Equal(409, result.StatusCode);
        Assert.Equal(message, result.ProblemDetails.Detail);
        Assert.Equal(code, result.ProblemDetails.Extensions["code"]);
    }

    [Theory]
    [InlineData("55P03")]
    [InlineData("40P01")]
    public void ContendedDoorProcessingDoesNotExposeDatabaseDetails(string state)
    {
        var result = PickupRejection.FromDatabase("request_pickup", state, "private SQL relation details");
        Assert.NotNull(result);
        Assert.Equal(409, result.StatusCode);
        Assert.Equal("PICKUP_BUSY", result.ProblemDetails.Extensions["code"]);
        Assert.DoesNotContain("private", result.ProblemDetails.Detail);
    }

    [Theory]
    [InlineData("other_flow", "22023", "Cửa đang mở. Nhận hoa và đóng cửa trước khi thao tác tiếp.")]
    [InlineData("request_pickup", "22023", "private SQL relation details")]
    [InlineData("request_pickup", "23514", "private SQL relation details")]
    public void UnrelatedErrorsRemainWithGlobalSanitizedHandler(string flow, string state, string message) =>
        Assert.Null(PickupRejection.FromDatabase(flow, state, message));
}
