# AI scheduler contract – phía backend (v0.4, 02/01/2027)

Hợp đồng đầy đủ: `contracts/ai-api.md` của repo Simulator-AI (v0.4). Hai file phải sửa cùng nhau. Cách tính chuyến và luật ghép theo
`src/legacy/engine.js` của frontend (`optimize`, `evaluate`, `bestSeq`, `fits`); engine.js không có: việc khẩn
luôn đi trước và robot phải đủ pin cho cả chuyến (v0.3); robot sắp về, đơn hẹn giờ và robot Operator đã chọn (v0.4).

## Cấu hình

| Khoá | Mặc định | Ý nghĩa |
| --- | --- | --- |
| `Ai:BaseUrl` | `http://127.0.0.1:8000` | Địa chỉ AI. Rỗng: không gọi AI, luôn xếp dự phòng, không tạo sự cố |
| `Ai:TimeoutSeconds` | 5 | Quá giờ này coi như AI không trả lời |

## Khi nào gọi

`DispatchWorker` nhìn từng tầng, mỗi tầng một scope riêng. Tầng được nhìn lại khi có ai gọi `IDispatchSignal.Wake(floor)` (đơn mới, sửa,
huỷ, trả về hàng chờ; robot đổi trạng thái; Operator giữ đơn, chọn robot, tạm dừng) hoặc tới `CheckAt`: lúc một robot tới giờ đi, hay 15
giây sau khi còn đơn chờ. `DispatchService.RunAsync`:

1. `ChooseAsync`: đọc tầng, hỏi AI **trước khi mở transaction**, tính lại bằng `DispatchPlanner`. Kết quả nằm trong bộ nhớ (`DispatchBoard`),
   không ghi database: nó chỉ là dự định và đổi liên tục.
2. Robot đã sẵn sàng và tới `LeaveAt` (đơn đầu tiên + `Scheduler.GatherSeconds`; có đơn khẩn thì ngay) thì `LeaveAsync`: khoá tầng và robot,
   kiểm lại mọi luật, ghi `DispatchPlans` (một dòng `L-…` cho robot này), `Trips`, lệnh `order` vào outbox, trong cùng transaction.
3. Có robot vừa đi, hoặc dữ liệu đã đổi trong lúc hỏi AI, thì chọn lại ngay, tối đa 4 vòng.

Tầng đang tạm dừng (`Zones.DispatchPausedAt`) vẫn chọn sẵn nhưng không cho robot đi; Operator gọi `POST /dispatch/robots/{robotId}/go`.

## Gửi đi (`AiPlanning.Request`)

Mỗi lần một tầng (BR-12).

| Trường | Lấy từ |
| --- | --- |
| `robots` | `PlanningContext.Next`: robot sẵn sàng, đang về trạm hoặc đang sạc, có trạm nhà và có ngăn; `node` là nút của trạm nhà; robot chưa đi được có `availableAt` và pin ước tính lúc đó |
| `busyRobots` | robot cùng tầng còn đang giao hàng, có giờ rảnh dự kiến (`availableAt`) |
| `tasks` | nhiệm vụ chờ có điểm lấy hàng; `priority` theo FinalDB, `robotType` là `RobotTypes.TypeCode`, `slots` 1, `deadline` là giờ hẹn; không hẹn thì giờ tạo + `Scheduler.UrgentDueMinutes` (15), `NormalDueMinutes` (60); `earliest` = giờ hẹn − `Scheduler.EarlyMinutes` (10); `robotId` là robot Operator đã chọn (`Missions.PinnedRobotId`). Đơn đang giữ lại (`HeldAt`) không gửi |
| `distances` | mọi cặp nút liên quan từ `MapRoutes` (Dijkstra trên bản đồ đã phát hành, bỏ cạnh khoá), làm tròn 2 chữ số |
| `config` | trọng số, GRACE (`Scheduler.GraceSeconds` 300), β, thời gian dừng, ngưỡng pin từ `PlannerSettings`; `batteryPerMeter`, `reserveBattery` từ `TripBattery` (`Battery.TripPercentPerMeter` 0.15, `Battery.TripReservePercent` 15); `onePickupPerTrip` true |

## Nhận về (`AiPlanning.Assign`)

Backend chỉ đọc `plans[].robotId` và `plans[].stops` (thứ tự `taskIds` trong các DELIVER). Câu trả lời bị bỏ (coi như AI hỏng) khi:
robot không có trong `robots` hoặc có hai lần; nhiệm vụ lạ, trùng, được giao mà không được lấy, hoặc số lấy khác số giao; `DispatchPlanner.Fits`
không đạt (BR-10, BR-11, BR-13), hoặc pin robot không đủ cho cả chuyến kể cả đường về (BR-12, `TripBattery.Lasts`), hoặc một đơn
hẹn giờ tới trước `earliest` (`DispatchPlanner.InTime`), hoặc không đúng robot Operator đã chọn. Đạt thì backend tự tính chuyến bằng
`DispatchPlanner.Evaluate` và so với cách "ai đặt trước đi trước" trên cùng hàng chờ (`Compare`).

Pin được kiểm lại ở mọi chỗ giao việc: lúc robot rời trạm, chọn robot thay thế khi sự cố B1, và chuyến định kỳ (tính cả vòng).

## Dự phòng

`HttpAiScheduler` trả null khi: `aiDown` của `/dev/state` bật (không gọi HTTP), lỗi mạng, quá giờ, mã lỗi, JSON sai, thiếu `plans`.
Null hoặc câu trả lời bị bỏ → `DispatchPlanner.Fallback` (BR-15: việc khẩn trước, rồi điểm cao trước, mỗi robot một
đơn; chỉ robot đủ pin), `Source = FALLBACK`, và `AiDownReporter` mở sự cố `AI_DOWN` (`IncidentCommandService.RaiseAsync` trả sự cố đang mở
thay vì tạo thêm). Robot vẫn tự đi. Lần sau AI trả lời dùng được thì sự cố `AI_DOWN` đang mở tự đóng
(`IncidentCommandService.AiRecoveredAsync`, hệ thống đóng, dòng thời gian "AI dispatcher phản hồi lại, tự đóng sự cố").

## Test

`RobotMissionMS.Tests/DispatchTests.cs`: robot tự đi, tạm dừng, cho đi, giữ đơn, chọn robot, đơn khẩn, đơn hẹn giờ. `AiPlanTests.cs`: `FakeAiScheduler` thay AI thật trong `ApiFixture` (mặc định tắt); `HttpAiSchedulerTests` dùng
handler giả cho 500, 400, JSON sai, quá giờ, `aiDown`, địa chỉ rỗng.
