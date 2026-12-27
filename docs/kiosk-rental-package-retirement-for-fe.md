# Thuê kiosk theo từng tủ: thay đổi contract BE

Sau migration `20261228_0900_retire_seller_packages.sql`, mỗi kỳ thuê trong
`identity.subscriptions` tiếp tục gắn với một `kiosk_id`, có `price`, ngày bắt đầu,
ngày kết thúc và trạng thái riêng. Hồ sơ thuê giữ `annualFee`, số ô và kiosk được chọn.
Các kỳ thuê kiểu gói chung cũ không có `kiosk_id` sẽ ngừng hiệu lực; kỳ chưa trả
tiền bị hủy, kỳ đang hoạt động chuyển sang hết hạn. Dữ liệu thanh toán đã ghi nhận
vẫn được giữ.

Các trường `packageId`, `packageName`, `packageExpiresAt`,
`packageExpiresAtTs` đã rời khỏi response đăng nhập, hồ sơ thuê, danh sách shop
và lịch sử thuê. `GET /api/sellers/{sellerId}/subscriptions` trả các kỳ thuê
theo kiosk trong `subscriptions`, không còn đối tượng `package` ở cấp shop.

Các route cũ `/api/sellers`, `/api/kiosk-packages` và
`/api/operations/kiosk-pricing` đã gỡ. `GET /api/operations/eligible-kiosks`
không còn tham số `packageId`; dùng `applicationId` để lọc theo hồ sơ thuê.
FE nên lấy giá và layout từ `/api/kiosk-rental-inventory`, tạo hồ sơ bằng
`kioskId`, và hiển thị kỳ thuê của từng tủ từ danh sách `subscriptions`.

BE xuất OpenAPI bằng `dotnet run --project src/FloraBot.Api -- --export-openapi
<absolute-path>`. Sinh lại types FE từ schema này; không sửa generated types bằng tay.
