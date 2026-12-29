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
Câu tả hàng trên màn sự cố tính theo hiện tại (`CargoNow`): sự cố còn mở mà robot không còn đơn nào của nó thì ghi là hết hàng.

## Giai đoạn và hành động

| Giai đoạn | Hành động được phép | Sai giai đoạn |
| --- | --- | --- |
| SELF (robot tự xử lý, B3, B7) | không | 409 `ACTION_NOT_ALLOWED` |
| DECIDE | `ACCEPT`, đề xuất, các lựa chọn của `incOpts()`, `FAIL` | |
| HUMAN | `HUMAN_DONE` (`after`: MAINTENANCE hoặc CHARGE, bỏ trống là MAINTENANCE) | |
| DONE | không | |

`HUMAN` (hoặc `ACCEPT` khi đề xuất là HUMAN) cần `assignee` là tên một Operator đang hoạt động, thiếu thì 400 `VALIDATION`.
`REASSIGN` nhận `robotId` (hoặc `targetRobotId`) là mã robot; không có robot cùng loại rảnh và đủ pin cho cả chuyến thì 409 `NO_SPARE_ROBOT`.

## "Coi như robot hỏng" khi không biết hàng đang ở đâu (22/12/2026)

Robot mất mạng vẫn chạy và giao tiếp, nên hàng ghi trong database có thể đã cũ. Khi robot đang mất kết nối, hoặc hệ thống biết mình bị
thiếu tin (STALLED), và chuyến chở hàng còn đơn chưa giao, `AS_FAULT` phải kèm câu trả lời của người đã tới xem (`TripCargo.MustBeAsked`):

- `GET /incidents/{id}` trả `decision.cargoCheck` = `{ pickupName, canBeAtPickup, tasks: [{ id, departmentName, slot, itemName, quantity, unit }] }`;
  `null` là không phải hỏi. `canBeAtPickup: false` khi robot đã báo lấy hàng xong.
- `POST /incidents/{id}/actions` với `AS_FAULT` (hoặc `ACCEPT` khi đề xuất là AS_FAULT) thêm `cargo` và `received`:
  - `cargo: "PICKUP"`: robot chưa lấy hàng → như B1. Không được gửi khi `canBeAtPickup: false` hoặc kèm `received`.
  - `cargo: "ONBOARD"`: robot đã lấy hàng; `received` là các mã đơn khoa đã nhận. Đơn đó ghi COMPLETED_BY_HUMAN (COMPLETED cần cảm biến,
    BR-17), phần còn lại xử lý như B2. Khoa nào cũng nhận rồi thì không cử ai, chỉ đưa robot đi bảo trì.
- Thiếu `cargo` → 400 `VALIDATION` với câu yêu cầu chọn hàng đang ở đâu. Chuyến định kỳ (ROUTE) không hỏi.

Robot có mạng lại trong lúc sự cố còn mở (`RobotReconnectedAsync`): DISCONNECTED chưa "coi như hỏng" thì tự đóng như cũ. Đã "coi như hỏng"
thì giữ sự cố, gửi `STOP` mới nếu không còn lệnh `STOP` nào đang chờ, tính lại hàng và điểm chưa giao theo những gì robot đã làm, ghi một
dòng vào diễn biến. Người đang đi giao tay không phải giao lại đơn robot đã giao; không còn đơn nào thì `HUMAN_DONE` chỉ đóng sự cố và đưa
robot đi bảo trì hoặc sạc.

Robot có mạng lại sau khi chuyến đã đóng (`IClosedTripService`):

| Robot báo | Hệ thống làm |
| --- | --- |
| cảm biến: khoa đã lấy đơn X của chuyến đã đóng | X thành COMPLETED và rời hàng chờ; X đang trên robot khác thì mở cảnh báo cho Operator |
| vẫn chạy lệnh của chuyến đã đóng, còn đơn X trong ngăn, X đang chờ | `CANCEL` mới; lấy X khỏi hàng chờ, mở FAULT đề xuất cử người (không xuất kho lần 2) |
| như trên nhưng X đã giao cho robot khác | `CANCEL` mới; mở cảnh báo "hai robot cùng một đơn", mỗi đơn một cảnh báo |
| không còn lệnh nào (đã nhận `CANCEL` broker giữ hộ) nhưng còn đơn X trong ngăn (24/12) | hai dòng trên, không cần `CANCEL`; X đã giao xong, đã huỷ hoặc có người giao tay rồi thì cảnh báo lấy hàng ra trả về kho |

Cắt chuyến (bảo trì, sạc, `FAIL`) thì đơn giao hụt còn nằm trên robot cũng được tính là đã lấy ra (`ReturnedAt`), nên "Giao lại" và "Huỷ" ở
Hàng chờ dùng được ngay.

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
| quá `Robot.HeartbeatTimeoutSeconds` (4 s) không có `state` (B5) | DISCONNECTED | robot báo lại (RECONNECTED) |
| robot báo rảnh quá 15 s mà chuyến còn mở (STALLED) | FAULT, đề xuất AS_FAULT, chưa có lựa chọn khác tới khi Operator trả lời hàng ở đâu | Operator xử lý |
| lệnh đổi việc của robot gửi mãi không được (`mqtt-webots-contract.md` mục 5) | FAULT (B1/B2) | Operator xử lý |
| mất broker quá timeout | một BROKER_DOWN cho cả hệ thống | Operator bấm "Broker đã chạy lại" |

Chống trùng: `RaiseIncidentRequest.SkipIfOpen` (robot đã có sự cố mở cùng loại thì không tạo thêm, kể cả sự cố của `/dev/scenarios`);
AI_DOWN và BROKER_DOWN chỉ có một sự cố mở. Đóng tự động không đụng sự cố đang ở HUMAN hoặc đã "coi như hỏng". Người đóng là hệ thống
(`AutoResolvedAt`). `IncidentSelfFixWorker` chạy ở mọi môi trường.

Hàng giao hụt (A10): điểm giao cuối xong mà còn hàng trên robot thì có điểm RETURN tại điểm lấy (`mqtt-webots-contract.md` mục 5);
robot trả hàng ở đó thì nhiệm vụ vẫn DELIVERY_FAILED, Operator giao lại hoặc huỷ.
