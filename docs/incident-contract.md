# Incident contract – phần 9

Luật sự cố lấy theo `src/legacy/engine.js` của frontend và `docs/03-xu-ly-canh-bao-su-co.md` (repo capstone-project); API theo
`docs/02` mục 9 và mock `src/mocks/server/handlers/incidents.js`. Code: `Business/Features/Incidents` (`IncidentRules`,
`IncidentCommandService`, `IncidentReadService`), hiển thị ở `Api/Contracts/FrontendIncidentContracts.cs`.

## Loại và đề xuất

14 loại (`AlertType`): DISCONNECTED, FAULT, LOW_BATTERY, AI_DOWN, SCHEDULE_LATE, OBSTACLE, CONGESTION, WRONG_WAY, NOT_RECEIVED, WRONG_SLOT,
PICKUP_SHORT, NO_ROUTE, MEET, BROKER_DOWN. Nhóm: NOT_RECEIVED, WRONG_SLOT, PICKUP_SHORT là MISSION; AI_DOWN, SCHEDULE_LATE, BROKER_DOWN là
SYSTEM (không gắn tầng, mọi Operator thấy); còn lại là ROBOT.

Hàng (`CargoState`) tính từ chuyến của robot lúc phát hiện: ONBOARD (đã lấy hàng), PICKUP (hàng còn ở điểm lấy), ROUTE (chuyến định kỳ),
NONE. Đề xuất (`propose()`): B5 chờ kết nối, B6 ghi nhận, B4 cho chạy tiếp (khi chưa "coi như hỏng"); NONE → bảo trì (pin: sạc); ONBOARD
→ cử người; PICKUP có robot cùng loại rảnh → giao lại (hệ thống tự làm, B1), không có → về hàng chờ; ROUTE → giao lại hoặc cử người.

## Giai đoạn và hành động

| Giai đoạn | Hành động được phép | Sai giai đoạn |
| --- | --- | --- |
| SELF (robot tự xử lý, B3, B7) | không | 409 `ACTION_NOT_ALLOWED` |
| DECIDE | `ACCEPT`, đề xuất, các lựa chọn của `incOpts()`, `FAIL` | |
| HUMAN | `HUMAN_DONE` (`after`: MAINTENANCE hoặc CHARGE, bỏ trống là MAINTENANCE) | |
| DONE | không | |

`HUMAN` (hoặc `ACCEPT` khi đề xuất là HUMAN) cần `assignee` là tên một Operator đang hoạt động, thiếu thì 400 `VALIDATION`.
`REASSIGN` nhận `robotId` (hoặc `targetRobotId`) là mã robot; không có robot cùng loại rảnh thì 409 `NO_SPARE_ROBOT`.

Trạng thái không có cột riêng được đọc lại từ dòng thời gian (`AlertTimelineEntries`): "coi như hỏng" là ACTION_REQUESTED AS_FAULT
(hoặc `asFault` trong payload của DETECTED), "chờ kết nối" là ACTION_REQUESTED WAIT_CONN, mỗi lần robot tự thử là PHASE_CHANGED
SELF → SELF, tự xử lý thất bại là PHASE_CHANGED SELF → DECIDE. Payload DETECTED giữ khoa của A1/A4 và kết quả tự xử lý của kịch bản.

Lệnh gửi robot: xem `mqtt-webots-contract.md` mục 5.

## Chưa làm (Giai đoạn 6)

Tự phát hiện sự cố từ event robot (PICKUP_SHORT, NOT_RECEIVED, BATTERY_*, mất kết nối) và bộ đếm giờ; A1 tự đi sau 2 phút; điểm RETURN.
Hiện chỉ `/dev/scenarios` (Development) tạo sự cố. Robot kết nối lại thì sự cố DISCONNECTED (chưa "coi như hỏng", chưa giao tay) tự đóng.
