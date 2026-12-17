# FloraBot • Họp luồng báo cáo sự cố WF-06
Ngày 17/12/2026 · Nhánh local `fix/incident-review-1712` trên BE, FE và Mobile

## Một tình huống để cả nhóm chạy thử

Seller thu hồi hoa ở S01 nhưng cửa kẹt. Seller báo lỗi trong phiên. Manager thấy phiếu thiết bị và có thể giao việc trước hoặc sau khi khôi phục phiên đủ điều kiện. Kết thúc phiên chỉ giải quyết việc ai đang giữ ô. Nếu phiếu thiết bị liên kết vẫn mở, ô vẫn phải sửa. Technician nhận việc, xin quyền Seller, kiểm tra cửa và cảm biến, thêm ảnh, gửi báo cáo. Manager đối chiếu và duyệt hoặc trả về. Kiểm tra riêng trạng thái của phiên, ô, phiếu và công việc sau từng bước.

Với sự cố **toàn kiosk không có mã ô**, không yêu cầu thử cửa của một ô bất kỳ. Technician gửi ảnh và kết quả. Công việc chuyển sang SUBMITTED, phiếu vẫn OPEN. Trả về thì công việc IN_PROGRESS. Khi người có quyền duyệt, công việc COMPLETED và phiếu RESOLVED_FIXED trong cùng giao dịch. Các thao tác này không xác nhận đã hoàn tiền.

## Những thay đổi đã viết, chờ test tích hợp

| Mã mentor | Thay đổi trong nhánh | Giới hạn cần thống nhất |
|---|---|---|
| INC-03, một phần INC-19 | SlotMaintenanceRecovery.cs giữ FAULT khi khôi phục phiên bán tại tủ có DEVICE_FAULT còn OPEN khớp phiên, kiosk và ô. OperationsMaintenanceRecovery.tsx hiển thị hướng xử lý. | Chỉ áp dụng từ khi triển khai. Không đổi phiên thu hồi preorder, quality preorder hay tự sửa dữ liệu cũ. Phiên đã Recovered trước đó cần rà riêng. |
| INC-07 | Migration 20261217_incident_review.sql, StaffTasks.cs, StaffIncidentResolution.cs, StaffTaskHistory.cs tách gửi và duyệt cấp kiosk. Chặn gửi tắt bằng transition. Ghi lịch sử gửi, hỗ trợ gửi lại cùng mã thao tác. | Chọn ít nhất một ảnh hợp lệ của Technician được giao. Có thể dùng lại ảnh cùng task khi trả về. Vẫn giữ quyền Admin hiện có khi duyệt cấp kiosk. Chưa thay endpoint xử lý thủ công của Admin. |
| INC-07 trên web và app | StaffIncidentResolution.tsx bỏ câu điền sẵn đã sửa xong, kiểm tra ảnh và cho thử lại khi lỗi. task-management.constants.ts thêm nhãn lịch sử. tasks.dart kiểm tra danh sách ảnh trước khi nhập báo cáo. | Web và mobile kiểm tra có ảnh, BE kiểm tra chủ ảnh cho phiếu cấp kiosk. Chưa thay quy tắc nghiệm thu ô FAULT bằng cảm biến. |
| INC-30 | Migration khóa theo ô lúc giao việc. Nếu có việc INCIDENT đang ASSIGNED, IN_PROGRESS hoặc SUBMITTED cho ô đó thì trả 409 REPAIR_SLOT_ALREADY_ASSIGNED. | Giữ nguyên phiếu thứ hai. Chưa gộp phiếu hay xóa việc cũ. |
| INC-33 một phần | SellerSlotMaintenance.cs lưu lý do trước và sau kèm mã phiên vào audit của phiếu khi Seller báo lại. Chặn cập nhật nếu phiếu đổi trạng thái. | Manager vẫn thấy lý do mới nhất. Chưa thêm ảnh Seller hoặc giao diện lịch sử hợp nhất. |
| INC-35 một phần | TechnicalRepairReadiness.cs phân biệt thiếu cấu hình cảm biến với tín hiệu cũ trong bước kiểm tra điều kiện đang sửa. Bỏ hướng dẫn kiểm tra hoàn tiền ở lỗi gửi báo cáo. | Chưa thêm mã riêng cho mọi trường hợp mất quyền hoặc dữ liệu cũ. |

## Câu hỏi cần chốt trước khi mở rộng

1. Manager là người duy nhất được duyệt hay giữ Admin dự phòng? Ai nhận lại hồ sơ khi Manager, Technician hay Seller bị khóa? (INC-10, 11, 12, 21)
2. Cho dùng heartbeat thay ảnh khi mất mạng toàn kiosk không? Khi trả về có cần ảnh mới không? Khi duyệt có cần tín hiệu mới hay giới hạn tuổi bản đo? Mentor đề xuất xem xét mốc 2 giờ, chưa áp dụng. (INC-07, 28, 39)
3. Khi cửa mở lâu, không có cảm biến đã xác minh, dùng chìa cơ hoặc nhận tín hiệu trễ thì ai xác nhận an toàn? Giữ chặn nếu chưa đủ bằng chứng. Không tự coi hết thời gian là cửa đã đóng. (INC-01, 02, 08, 20, 22, 24, 25)
4. Có gộp nhiều lần báo cùng ô vào một phiếu, cho hủy báo nhầm, mở lại lỗi tái diễn hay tự tạo phiếu từ NeedsInspection không? Khi nào khóa bán lại? (INC-03, 04, 05, 19, 23, 27, 30, 36)
5. Ai xử lý đơn đang nhận khi phát sinh lỗi? Ai chịu phí, kiểm tra hoa trước bán lại, quyết định giữ đơn hay hoàn và cho khách theo dõi? Cần chủ luồng đơn, preorder, thanh toán cùng chốt. (INC-09, 14, 17, 18, 26, 31)
6. Khi kiosk mất điện toàn bộ, ngưỡng nào sinh phiếu? Ai trực, ai nhận cảnh báo khi job dừng, thời gian phản hồi và phân công theo tải thế nào? (INC-13, 15, 16, 32, 40)
7. Quyền xem minh chứng, telemetry sau bàn giao, nhật ký, báo phá hoại và giới hạn báo lỗi QR công khai nên đặt thế nào? (INC-06, 29, 33, 34, 37, 38)

Các nhóm trên là danh sách thảo luận theo tài liệu, không phải kết luận đã tái hiện toàn bộ lỗi.

## Checklist trên môi trường test riêng

- Chạy migration cùng bản API mới trước khi cho người dùng thao tác. Không để API cũ duyệt task với SQL mới. Kiểm kê trước các task trùng ô, phiên đã Recovered còn phiếu mở và phiếu không có ô đã đóng khi SUBMITTED. Nhánh chỉ cho hoàn tất phiếu cũ đã đóng nếu có bản ghi khớp người đóng và phiên bản gửi. Không tự mở lại.
- Seller báo hai lần trong cùng phiên. Phải có một liên kết phiếu, audit lưu hai nội dung. Kiểm thử cả nạp, thay và thu hồi. Phiên không có phiếu xử lý như cũ.
- Khôi phục trước và sau giao việc, có hoa và không có hoa. Xác nhận FAULT, thử xin quyền, OTP, kiểm tra mở và đóng ở tủ thử. So sánh trạng thái hoa và ô sau duyệt.
- Hai Manager giao cùng ô đồng thời qua hai phiếu. Chỉ một việc được tạo. Thử khác ô, gửi lại cùng ID và giao sau khi hủy.
- Không ô, thử thiếu ảnh, ảnh người khác, gửi lặp, sai phiên bản, trả về, gửi lại, Manager ngoài phạm vi và Manager đúng phạm vi. Không tự đóng khi Technician gửi.
- Đối chiếu hoàn tiền trước và sau nghiệm thu. Chạy lại các ca đặt trước và đổi hoa do chủ luồng phụ trách.

## Kết quả local

Web typecheck đạt, 9 test incident-progress và task-list-search đạt. Mobile 11 test mobile_flow_regressions đạt. BE biên dịch khi loại riêng KioskOnboardingTests.cs bằng cấu hình build tạm. Build cả bộ test lỗi 17 chỗ gọi CreateKioskApplicationRequest cũ. Không chỉnh file đó. Migration đã kiểm tra cú pháp tĩnh, phần PL/pgSQL mô phỏng kiểu hàng bằng record. Chưa chạy migration hoặc test tích hợp PostgreSQL, Valkey, IoT. Chưa triển khai.
