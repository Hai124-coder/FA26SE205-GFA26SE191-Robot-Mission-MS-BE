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

## Hệ thống tự tạo và tự đóng (phiên 6b)

Ngoài `/dev/scenarios` và `AiDownReporter`, sự cố được tạo từ những gì robot báo (`Api/Mqtt/RobotIncidentDetector`, gọi trong
`RobotEventWorker`) và từ bộ đếm của backend (`Api/Mqtt/RobotConnectionMonitor`). Bộ đếm ở điểm dừng do robot làm, backend chỉ phản ứng
theo event (`contracts/mqtt.md` 1d).

| Nguồn | Sự cố | Tự đóng khi |
| --- | --- | --- |
| `NOT_RECEIVED` (A1) | NOT_RECEIVED, đề xuất GO_ON, hàng ONBOARD | `STOP_DONE` ở điểm giao ("Khoa đã lấy hàng…"); `DELIVERY_FAILED` ("Operator không phản hồi trong 2 phút…") |
| `PICKUP_SHORT` (A5) | PICKUP_SHORT, đề xuất WAIT_MORE, hàng PICKUP | `STOP_DONE` ở điểm lấy; `PICKUP_FAILED` (xử lý như GO_PARTIAL) |
| `BATTERY_LOW` khi có chuyến, robot chưa có sự cố mở (B6) | LOW_BATTERY cảnh báo, đề xuất NOTIFY | Operator đóng; bị thay khi pin nguy hiểm |
| `BATTERY_CRITICAL` (B6C) | LOW_BATTERY "coi như hỏng", robot ERROR | Operator xử lý |
| `state` ERROR `OBSTACLE` | OBSTACLE, giai đoạn SELF, không gửi `STOP` | lần tự thử sau `RECOVERED {error: OBSTACLE}`; không có thì sau 3 lần sang DECIDE |
| `state` ERROR mã khác | FAULT (B1/B2) | Operator xử lý |
| quá `Robot.HeartbeatTimeoutSeconds` (5 s) không có `state` (B5) | DISCONNECTED | robot báo lại (RECONNECTED) |
| mất broker quá timeout | một BROKER_DOWN cho cả hệ thống | Operator bấm "Broker đã chạy lại" |

Chống trùng: `RaiseIncidentRequest.SkipIfOpen` (robot đã có sự cố mở cùng loại thì không tạo thêm, kể cả sự cố của `/dev/scenarios`);
AI_DOWN và BROKER_DOWN chỉ có một sự cố mở. Đóng tự động không đụng sự cố đang ở HUMAN hoặc đã "coi như hỏng". Người đóng là hệ thống
(`AutoResolvedAt`). `IncidentSelfFixWorker` chạy ở mọi môi trường.

Hàng giao hụt (A10): điểm giao cuối xong mà còn hàng trên robot thì có điểm RETURN tại điểm lấy (`mqtt-webots-contract.md` mục 5);
robot trả hàng ở đó thì nhiệm vụ vẫn DELIVERY_FAILED, Operator giao lại hoặc huỷ.
