# MQTT/Webots contract

## 1. Mục đích và phạm vi

> **Chuẩn là `contracts/mqtt.md` v1.4 của repo Simulator-AI** (quyết định 11, docs/06 mục 6.3). File này tóm tắt phần backend
> và phải khớp với chuẩn. World và controller chỉ có ở repo Simulator-AI (`simulator/`).

Tài liệu này mô tả hợp đồng giữa backend RMMS, broker MQTT và controller Webots. Nó cụ thể hóa phần MQTT trong
`docs/rmms-v8-system-scope.md` và `docs/rmms-v8-backend-api-updated.md`.

Frontend chỉ nhận dữ liệu từ backend qua SignalR; không kết nối trực tiếp tới MQTT.

## 2. Quy tắc chung

- Mọi topic dùng mã robot (`robotCode`) như `MED-01`, không dùng khóa GUID.
- Backend gửi lệnh QoS 1. Controller phải xử lý lệnh lặp an toàn.
- Callback MQTT trong controller chỉ kiểm tra và xếp hàng thông điệp. Mọi gọi
  API của Webots, gồm điều khiển motor, chạy trong simulation loop.
- Thời gian là ISO-8601 UTC. JSON dùng tên trường camelCase.
- Robot bỏ qua thông điệp sai schema, sai `robotId`, sai topic hoặc không còn
  phù hợp với trạng thái hiện tại; việc bỏ qua không được làm thay đổi chuyến.

## 3. Topics

| Topic | Chiều | QoS | Mục đích |
| --- | --- | --- | --- |
| `rmms/v1/{robotCode}/order` | Backend → robot | 1 | Phát một chuyến mới |
| `rmms/v1/{robotCode}/command` | Backend → robot | 1 | Lệnh điều khiển đơn lẻ |
| `rmms/v1/{robotCode}/state` | Robot → backend | 0 | Telemetry mỗi giây và ngay khi đổi trạng thái |
| `rmms/v1/{robotCode}/event` | Robot → backend | 1 | Sự kiện một lần: ngăn, điểm dừng, pin, lệnh xong |
| `rmms/v1/{robotCode}/connection` | Robot → backend | 1, retain | ONLINE; OFFLINE là last will |

## 4. `order`: phát chuyến

Backend tạo một bản ghi `RobotCommandOutbox` có `CommandType = DISPATCH_TRIP`
trong cùng transaction với `Trip`, `TripStop` và cập nhật Mission. Worker gửi
bản ghi này tới `rmms/v1/{robotCode}/order`. `commandId` là Id dòng outbox (v0.9): robot trả `COMMAND_DONE` với
`command: "ORDER"`; gặp lại cùng `orderId` đang chạy thì không chạy lại, chỉ trả lại `COMMAND_DONE`.

```json
{
  "orderId": "CH-100",
  "commandId": "5b0f3c1e-2a7d-4f43-9a51-0c3f2f8e6d10",
  "robotId": "MED-01",
  "mapVersionId": "7a7d6b41-3b68-4c76-8be8-e16c4aa07d04",
  "issuedAt": "2026-12-02T03:00:00+00:00",
  "stops": [
    {
      "seq": 1,
      "nodeId": "F2-PHARM",
      "action": "PICKUP",
      "taskIds": ["MS-001"],
      "timeoutSec": 60
    },
    {
      "seq": 2,
      "nodeId": "F2-ICU",
      "action": "DELIVER",
      "taskIds": ["MS-001"],
      "timeoutSec": 180,
      "graceSec": 120,
      "departSec": 15
    }
  ],
  "path": [
    { "nodeId": "F2-CS-PH", "x": 11.0, "y": 33.0 },
    { "nodeId": "F2-PHARM", "x": 11.0, "y": 25.8, "stopSeq": 1 },
    { "nodeId": "J:F2-PHARM", "x": 11.0, "y": 22.0 },
    { "nodeId": "J:F2-ICU", "x": 59.0, "y": 22.0 },
    { "nodeId": "F2-ICU", "x": 59.0, "y": 25.8, "stopSeq": 2 }
  ],
  "returnPath": [
    { "nodeId": "F2-ICU", "x": 59.0, "y": 25.8 },
    { "nodeId": "J:F2-ICU", "x": 59.0, "y": 22.0 },
    { "nodeId": "J:F2-PHARM", "x": 11.0, "y": 22.0 },
    { "nodeId": "F2-PHARM", "x": 11.0, "y": 25.8 },
    { "nodeId": "F2-CS-PH", "x": 11.0, "y": 33.0 }
  ],
  "compartments": [
    {
      "slot": 1,
      "taskId": "MS-001",
      "item": "TH-NACL",
      "qty": 8,
      "expectedKg": 4
    }
  ]
}
```

Điểm giao luôn gửi là `DELIVER` (trong database là `DROP`). `DROP` là tên cũ: robot nhận lệnh có `DROP` vẫn hiểu là điểm giao,
backend nhận `STOP_DONE` có `action: DROP` vẫn xử lý được vì lấy loại điểm dừng từ database theo `stopSeq`.

`orderId` là `TripCode` (`CH-100`…, script 025), không phải GUID của Trip. `issuedAt` (giờ gửi lệnh) và `expectedKg` (kg của ngăn,
theo mock) là trường thêm ở phiên 5c; robot không bắt buộc đọc. Chuyến định kỳ (gom rác, lau) gửi cùng dạng, mọi điểm là `ROUTE_POINT`,
`compartments` rỗng. `nodeId` là `MapNodeCode`
của điểm đến. `taskIds` và `taskId` dùng `MissionCode`, theo payload backend
hiện tại. `mapVersionId` là trường mở rộng hợp lệ để controller kiểm tra rằng
bản đồ Webots phù hợp với bản đồ đã phát hành.

`path` và `returnPath` (v1.0, phiên 7a; dựng ở `Business/Features/Plans/Services/RobotPaths`): đường ngắn nhất trên bản đồ đã phát
hành (`MapRoutes`), bỏ các cạnh `IsBlocked`, từ trạm nhà qua các điểm dừng (`stopSeq`) và từ điểm cuối về trạm nhà; toạ độ theo mét,
làm tròn 2 chữ số. Có ở chuyến giao hàng, chuyến định kỳ, giao lại B1 và lệnh `RETURN` (`addStop` kèm `path`/`returnPath` từ điểm
dừng cuối). Robot đang đứng xa trạm quá 3 m (vừa được đưa về hoạt động giữa hành lang) thì `path` bắt đầu ở một đầu của đoạn hành
lang nó đang đứng (`MapRoutes.Start`), không phải ở trạm. Chuyến có điểm không tới được (cạnh đang khoá) thì không gửi: đơn ở lại hàng chờ, bấm Cho đi thì `MAP_NO_ROUTE`; B1 và `RETURN` khi đó
gửi không có `path`, robot tự tìm đường. Tầng đang bảo trì không có chuyến mới (`FLOOR_MAINTENANCE`, lịch định kỳ lỗi
`FLOOR_MAINTENANCE`). Bản đồ phát hành mới không được dời điểm đang có quá 0,05 m hay đổi kích thước tầng (`MAP_WORLD_MISMATCH`), nên
toạ độ trong `path` luôn khớp world Webots. Tầng đã có bản đồ thì chỉ phát hành bản mới khi đang bảo trì và không còn chuyến chạy
(`MAP_NEEDS_MAINTENANCE`), nên không có chuyến nào đang chạy theo bản đồ vừa bị thay.

Số giây ở điểm dừng (v0.8, dựng ở `Business/Features/Robots/Services/RobotOrderStops`, dùng chung cho chuyến mới và giao lại B1):
`PICKUP` có `timeoutSec` = setting `Pickup.LoadingSeconds`, không có `graceSec` (hết giờ thì robot chờ Operator, A5); `DELIVER` có
`timeoutSec` = `WaitTimeoutSec` lớn nhất của loại nhiệm vụ ở điểm (không gửi khi bằng 0), `graceSec` = 120 (A1_GRACE), `departSec` =
`DepartDelaySec` lớn nhất hoặc 15 (A2). **Robot đếm các mốc này và là chuẩn**; backend chỉ phản ứng theo event (bảng ở `contracts/mqtt.md` 1d).
Backend đếm mất kết nối 4 giây (setting `Robot.HeartbeatTimeoutSeconds`; backend xem lại mỗi giây nên cảnh báo hiện trong 5 giây, NFR-02) và mất broker.

Controller chỉ chấp nhận order khi:

1. `robotId` khớp mã robot của controller.
2. Có ít nhất một stop, `seq` là các số dương liên tiếp theo thứ tự tăng dần.
3. Mỗi `nodeId` tồn tại trong bảng ánh xạ node của thế giới Webots.
4. Không có order đang chạy. Nếu `orderId` trùng order đã hoàn thành hoặc đang
   chạy, controller xác nhận bằng telemetry hiện tại nhưng không khởi động lại.

Khi chấp nhận, controller lưu `activeOrderId`, bắt đầu đi đến stop đầu tiên và
gửi state `MOVING`.

## 5. `command`: điều khiển an toàn

Payload hiện hỗ trợ:

```json
{
  "commandId": "c0ec54fa-5d66-47bf-8cc4-03171d67cf5e",
  "command": "STOP",
  "issuedAt": "2026-11-25T12:00:00Z"
}
```

`command` trên topic này là `STOP`, `RESUME`, `CANCEL`, `CONFIRM`, `EXTEND`, `FAULT`, `RETURN`, `CHARGE`, `SKIP`, `SUSPEND`, `ACTIVATE`,
`MAINTENANCE` (qua outbox, có thêm `robotId`) hoặc
`INIT` (backend gửi thẳng, không qua outbox). `BUTTON` do y tá giả trong Webots gửi, backend không gửi. Robot xử lý `CANCEL`, `CONFIRM`, `EXTEND`, `FAULT` giống hệt trên topic `order`; backend gửi
trên `command` để có `commandId` chống lặp (v0.7).

- `STOP`: dừng ngay, giữ lệnh đang dở; robot báo `ERROR`, `error: OPERATOR_STOP`.
- `RESUME`: chạy tiếp lệnh đang dở (quyết định 14).
- `by: "OPERATOR"` trong `STOP`, `RESUME` (v1.4, `RobotCommands.ByOperator`): người ra lệnh. Robot dừng theo lệnh của người thì bỏ qua
  `RESUME` không có `by`, nên `RESUME` tự gửi khi robot vượt xong vật cản (`SelfTryAsync`) không gỡ được dừng khẩn. `order` mới tới lúc
  đó thì robot giữ lệnh và đứng yên. `state.stoppedBy: "OPERATOR"` cho biết người đang giữ robot, kể cả khi sự cố vật cản còn mở
  (`RobotStateMessage.StoppedByPerson`); hết vật cản thì robot vẫn gửi `RECOVERED` để sự cố tự đóng, còn robot đứng chờ người.
- `CANCEL`: bỏ lệnh đang dở, đứng yên `IDLE`, xoá lỗi (`STOP` hay `BATTERY_CRITICAL`).
- `CONFIRM`: thôi chờ cảm biến ở điểm dừng, đi tiếp (`STOP_DONE` với `by: OPERATOR`).
- `EXTEND` + `seconds`: sau khi hết giờ chờ, chờ thêm.
- `FAULT` + `fault` (`OFFLINE` kèm `seconds`, `BATTERY` kèm `value`): chỉ dùng khi demo, do `/dev/scenarios` gửi.
- `INIT`: trạng thái đầu, xem mục 6. Có `mode` (v1.1): `ACTIVE`, `SUSPENDED`, `MAINTENANCE` theo database.
- `SUSPEND` (v1.1): `POST /robots/{code}/suspend`. Robot làm nốt chuyến đang có rồi về trạm, không nhận `order` mới.
- `MAINTENANCE` (v1.1): `POST /robots/{code}/maintenance` (chỉ khi robot không có chuyến). Robot bỏ lệnh, thôi sạc, đứng yên `IDLE`.
- `ACTIVATE` (v1.1): `POST /robots/{code}/resume` và `back-to-service`. Robot nhận `order` lại; đang `ERROR` thì về `IDLE`, xoá lỗi;
  đang đứng giữa đường thì về trạm (v1.4). Cả ba chỉ ghi khi robot đang kết nối (`RobotAdminService.Command`); robot mất kết nối nhận lại qua `mode` của `INIT`. Script 028 nới
  CHECK `RobotCommandOutbox_CommandType_check` cho `SUSPEND`, `ACTIVATE`.
- `CHARGE` (v0.9): bỏ lệnh đang dở, xoá lỗi, về trạm nhà (`RETURNING`), tới trạm luôn chuyển `CHARGING` dù pin đã cao. Nút Sạc
  (`POST /robots/{id}/charge`) và sự cố "giao tay xong, robot về sạc" / "Gửi robot về trạm sạc" ghi lệnh này cùng transaction với
  phiên sạc QUEUED, sau `CANCEL`. Robot giữ `CHARGING` trong DB suốt đường về; phiên QUEUED có lệnh CHARGE bỏ qua `IDLE`,
  `RETURNING`, `ERROR` (`ChargingSessionService.FollowRobotAsync`), chỉ bắt đầu khi robot báo `CHARGING`, xong khi `IDLE` sau đó.
  v1.2 (phiên 7d): tới trạm robot sạc tới 100% và ít nhất 5 s. `IDLE` sau khi lệnh `CHARGE` đã `DELIVERED` cũng đóng phiên QUEUED
  (robot đã ở trạm, không còn gì để sạc). `RobotLiveStore` giữ tin `CHARGING` ngắn tới khi đã ghi, nên phiên vẫn có `StartedAt`.
  Robot báo `IDLE` mà DB còn `CHARGING` thì web hiện "Về trạm" như `rCharge` của engine. Phiên đổi thì hub gửi `charging.changed`.
- `SKIP` + `orderId` + `stopSeqs` (v0.9): bỏ các điểm dừng đó và đi qua các điểm còn lại; không còn điểm nào thì về trạm. Backend gửi
  khi sự cố đánh dấu điểm `SKIPPED` mà chuyến còn chạy (A5 "Đi với phần đã có", `IncidentCommandService.GoPartial`).
- `RETURN` + `orderId` + `addStop {seq, nodeId, action: "RETURN", taskIds, timeoutSec: 60}` (v0.8): khi điểm giao cuối xong mà còn
  hàng giao hụt trên robot, `TripExecutionService` thêm `TripStop` RETURN tại điểm lấy và ghi lệnh này cùng transaction. Gửi trên
  `command` (không phải `order`) vì CHECK của outbox chỉ cho `DISPATCH_TRIP` dùng `order`; `commandId` chống thêm điểm hai lần.

Sự cố (docs/03) dùng các lệnh này như sau: robot báo lỗi hoặc không còn đường → `STOP`; cho chạy tiếp (B4, robot tự vượt được) →
`RESUME` (vật cản: robot đã tự đứng nên không gửi `STOP`); chuyến bị cắt (giao lại cho robot khác, về hàng chờ, giao tay xong, bảo trì, sạc) → `CANCEL`; A1 "Cho robot đi tiếp", A5
"Đi với phần đã có" → `CONFIRM`; A1 "Chờ thêm 2 phút" → `EXTEND 120`, A5 "Chờ thêm" → `EXTEND 60`. Lệnh của cùng một lần xử lý được
gửi theo thứ tự (`NextAttemptAt` tăng dần), ví dụ `STOP` trước `CANCEL`.
- `commandId` phải là UUID. Controller chỉ xử lý một lần trong cửa sổ các ID
  gần nhất.

Nút Dừng khẩn / Chạy tiếp (SC-13, SC-14) gọi `POST /api/v1/robots/{code}/commands` (`STOP`, `RESUME`). Dừng khẩn không mở sự cố, `Robot.State`
trong database giữ nguyên; `RESUME` bị từ chối `ROBOTS_OPEN_INCIDENT` khi robot đang `ERROR` vì sự cố (cho chạy tiếp ở màn Sự cố). Ghi xong lệnh thì
`RobotCommandOutboxSignal` gọi worker gửi ngay, không chờ vòng 2 giây. `suspend`, `resume`,
`maintenance`, `back-to-service` gửi `SUSPEND`, `ACTIVATE`, `MAINTENANCE` (phiên 7b); `charge` gửi `CHARGE` (phiên 6c).

Giao chắc chắn (v0.9, `contracts/mqtt.md` 2e): robot trả `COMMAND_DONE {command, commandId}` cho **mọi** lệnh có `commandId`
(order là `ORDER`), kể cả khi nhận trùng. `RobotEventWorker` đặt dòng outbox `DELIVERED` (`DeliveredAt`) theo `commandId` và đúng
robot. Dòng `SENT` quá `Mqtt:AckTimeoutSeconds` (15) mà robot đang kết nối thì về `PENDING` để gửi lại (`ResendCount`), tối đa
`Mqtt:MaxResends` (3) lần. `DISPATCH_TRIP` gửi lại chừng nào chuyến còn `DISPATCHED` và robot còn `ON_TRIP`; lệnh khác gửi quá 10 phút thì
thôi (`RobotCommands.RepeatMinutes`). Quá số lần, hoặc broker từ chối quá `Mqtt:MaxAttempts` lần, thì `FAILED`: `DISPATCH_TRIP`, `STOP`,
`CANCEL`, `CHARGE`, `SKIP` tạo sự cố `FAULT` (B1/B2, không tạo thêm khi robot đã có sự cố mở), lệnh khác chỉ ghi nhật ký
`MQTT_COMMAND_UNCONFIRMED` hoặc `MQTT_COMMAND_FAILED`. Robot mất kết nối thì không đếm (B5 xử lý); mất broker thì không lấy dòng nào ra
gửi, không đếm, broker chạy lại thì gửi tiếp theo thứ tự (`RobotLiveStore.IsBrokerLost`). `INIT` gửi thẳng, không theo dõi.

## 6. `state`, `event`, `connection`

Dạng tin, quy tắc và bảng xử lý: `contracts/mqtt.md` mục 2 tới 3. Các điểm backend phải giữ:

- `status`: `IDLE`, `MOVING`, `AT_STOP`, `RETURNING`, `CHARGING`, `ERROR`.
- Trạng thái mới nhất và heartbeat nằm trong bộ nhớ (`RobotLiveStore`), heartbeat theo giờ **nhận** tin; quá 4 giây là mất kết nối.
- Hàm nhận tin không chờ database. Telemetry: một dòng khi `status` đổi, tối đa 30 giây một dòng mỗi robot, giữ 7 ngày
  (`Telemetry:CleanupEnabled`, `Telemetry:RetentionDays`). Bảng `Robots`: khi đổi trạng thái hoặc kết nối, còn lại tối đa 30 giây một lần.
- `synced: false`: không dùng pin và `status` của tin, gửi `INIT` với pin và trạng thái sạc của database, lặp mỗi 5 giây.
  Sau khi `synced: true` robot là chuẩn cho vị trí, pin, trạng thái, ngăn; database là chuẩn cho chuyến, nhiệm vụ, tạm ngưng, bảo trì.
  Không tự gửi lại `order` của chuyến cũ.
- `atNodeId`: mã điểm đang dừng khi `AT_STOP`, còn lại `null`. `wait.timeoutSec`: tổng thời gian chờ, `wait.leftSec`: còn lại.
- `STOP_DONE` có `stopSeq`, `by`, `action`, `taskIds`. `by: SENSOR` cảm biến đủ; `by: OPERATOR` lệnh `CONFIRM`;
  `by: TIMER` điểm dừng không biết ngăn (lệnh không có `compartments`, robot rác, robot lau), robot đứng cứng 5 giây, hoặc điểm
  `RETURN` hết 60 giây mà hàng còn trên robot. Điểm giao `by: SENSOR` có `button` (A2, v0.8).
- `COMMAND_DONE`: đánh dấu outbox `DELIVERED` (mục 5, phiên 6c). Outbox `SENT` nghĩa là broker đã nhận.
- `event` có `orderId`. STARTED (tin `MOVING` đầu tiên của một `orderId`), ARRIVED, RETURNED (kèm `status` mới; robot thành
  `IDLE`/`CHARGING` từ bất kỳ trạng thái nào khác) và FAULTED (`ERROR` với mã khác `OPERATOR_STOP`, `BATTERY_CRITICAL`) do backend tự suy
  từ `state`, không nhận từ broker.
- STALLED (v1.3): robot báo rảnh, không có `orderId`, mà database còn chuyến của nó quá 15 giây (`RobotLiveStore.TakeStalled`, chạy trong
  `RobotConnectionMonitor`). `RobotEventWorker` đóng chuyến nếu mọi điểm dừng đã xong, không thì `RobotIncidentDetector.StalledAsync` mở
  `FAULT` với `CargoUnsure`: đề xuất "Coi như robot hỏng", hệ thống không tự giao lại cho robot khác khi chưa có người xem hàng.
- Nối broker sau khi `RobotLiveStore` nạp xong robot (`Loaded`), để không bỏ `event` broker trả ngay lúc nối (v1.3).
- Tin của chuyến đã đóng (v1.3, `IClosedTripService`): `STOP_DONE by: SENSOR` ở điểm giao → nhiệm vụ COMPLETED, rời hàng chờ; robot có mạng
  lại mà vẫn chạy lệnh cũ → `CANCEL` mới và hàng còn trong ngăn được giao tay; không còn lệnh mà trong ngăn còn hàng (v1.4) cũng vậy. Chi
  tiết ở `incident-contract.md`.
- Ngăn còn hàng của chuyến trước (v1.4): `state.compartments[].taskId` là việc cũ, robot không coi là đã lấy hàng của chuyến mới.
- Robot kẹt (v1.4): tự thử lại một lần (`RECOVERED`), kẹt lại ở đúng chỗ đó thì giữ `OBSTACLE`; sau 3 lần thử của backend Operator chọn B1/B2,
  hoặc "Đường đã thông" → `RESUME` `by: OPERATOR`: robot chạy tiếp ngay, kể cả khi đang bị dừng khẩn.
- Tạo và đóng sự cố theo event: `Api/Mqtt/RobotIncidentDetector`, bảng ở `contracts/mqtt.md` 2d. Mất kết nối và mất broker:
  `Api/Mqtt/RobotConnectionMonitor` (chạy mỗi 500 ms trong `RobotHeartbeatMonitorWorker`). Robot chưa báo lần nào từ khi backend chạy
  thì không tạo `DISCONNECTED`; mất broker thì một `BROKER_DOWN`, không tạo `DISCONNECTED` từng robot.
- Robot tự sạc (`CHARGING` khi rảnh): `ChargingSessionService.StartBySelfAsync` mở phiên sạc của hệ thống; `IDLE` thì phiên xong.
- `connection` `OFFLINE`: mất kết nối ngay. `ONLINE`: chờ tin `state` kế tiếp.

## 7. Toạ độ

Robot và database dùng mét, y hướng bắc. Chỉ `Api/Contracts/FrontendMapScale` đổi sang web:
`x_px = x × 10`, `y_px = (HeightM − y) × 10`. Ví dụ F2 (cao 44 m): `F2-PHARM` (11,0; 25,8) → (110; 182).

## 8. Trạng thái triển khai và cổng hoàn thành

Kết quả chạy thử: `capstone-project/docs/06-hien-trang-tich-hop.md` mục 3.4 và 5.4.

| Hạng mục | Trạng thái |
| --- | --- |
| `state`, heartbeat, `connection`, `INIT` | Có |
| `event`: ngăn, điểm dừng, chuyến | Có |
| Outbox `order`, `STOP`, `RESUME`, `CHARGE`, `SKIP` | Có (`CHARGE`, `SKIP`: phiên 6c) |
| Tạo sự cố từ event, B5, BROKER_DOWN, điểm RETURN, theo robot tự sạc | Có (phiên 6b) |
| `timeoutSec`, `graceSec`, `departSec` trong `order` | Có (phiên 6b) |
| `path`, `returnPath` trong `order` và `RETURN` | Có (phiên 7a); `SKIP` vẫn để robot tự tìm đường |
| Chạy chuyến thật từ lúc nhận lệnh tới hoàn thành | Có (phiên 5c) |
| Dùng `COMMAND_DONE` để đánh dấu outbox đã giao, gửi lại khi quá hạn | Có (phiên 6c, script 026) |

Một chuyến được xem là hoàn
thành khi telemetry và các event làm Trip chuyển tuần tự
`DISPATCHED → IN_PROGRESS → COMPLETED`, các stop đúng thứ tự, robot trở về
`AVAILABLE`, và frontend nhận được realtime tương ứng.
