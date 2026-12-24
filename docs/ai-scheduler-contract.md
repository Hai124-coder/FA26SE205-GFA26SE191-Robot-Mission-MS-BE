# AI scheduler contract – phía backend (v0.3, 22/12/2026)

Hợp đồng đầy đủ: `contracts/ai-api.md` của repo Simulator-AI (v0.3). Hai file phải sửa cùng nhau. Cách tính chuyến và luật ghép theo
`src/legacy/engine.js` của frontend (`optimize`, `evaluate`, `bestSeq`, `fits`); từ v0.3 thêm hai điều engine.js không có: việc khẩn
luôn đi trước và robot phải đủ pin cho cả chuyến.

## Cấu hình

| Khoá | Mặc định | Ý nghĩa |
| --- | --- | --- |
| `Ai:BaseUrl` | `http://127.0.0.1:8000` | Địa chỉ AI. Rỗng: không gọi AI, kế hoạch luôn là dự phòng, không tạo sự cố |
| `Ai:TimeoutSeconds` | 5 | Quá giờ này coi như AI không trả lời |

## Khi nào gọi

`PlanCommandService.CreateDraftAsync`: Operator lập kế hoạch (`POST /plans`), nhiệm vụ vừa sửa hay huỷ, đơn về hàng chờ sau sự cố,
lập lại khi phát lệnh mà robot đã đổi. `AutoDraftAsync` (robot vừa rảnh) hỏi AI trước khi mở transaction; nháp đã chỉnh tay thì không
hỏi. Không gọi HTTP khi đang giữ transaction (`AskAiAsync` bỏ qua AI nếu `CurrentTransaction` khác null).

## Gửi đi (`AiPlanning.Request`)

Mỗi lần một tầng (BR-12).

| Trường | Lấy từ |
| --- | --- |
| `robots` | robot sẵn sàng của `PlanningContext` có trạm nhà và có ngăn; `node` là nút của trạm nhà, `battery` là `Robots.Battery` |
| `busyRobots` | robot cùng tầng chưa sẵn sàng nhưng có giờ rảnh dự kiến (`availableAt`) |
| `tasks` | nhiệm vụ chờ có điểm lấy hàng; `priority` theo FinalDB, `robotType` là `RobotTypes.TypeCode`, `slots` 1, `deadline` là hạn của đơn; không ghi hạn thì giờ tạo + `Scheduler.UrgentDueMinutes` (15), `HighDueMinutes` (60), `NormalDueMinutes` (180) |
| `distances` | mọi cặp nút liên quan từ `MapRoutes` (Dijkstra trên bản đồ đã phát hành, bỏ cạnh khoá), làm tròn 2 chữ số |
| `config` | trọng số, GRACE, β, thời gian dừng, ngưỡng pin từ `PlannerSettings`; `batteryPerMeter`, `reserveBattery` từ `TripBattery` (`Battery.TripPercentPerMeter` 0.15, `Battery.TripReservePercent` 15); `onePickupPerTrip` true |

## Nhận về (`AiPlanning.Assign`)

Backend chỉ đọc `plans[].robotId` và `plans[].stops` (thứ tự `taskIds` trong các DELIVER). Kế hoạch bị bỏ (coi như AI hỏng) khi:
robot không sẵn sàng hoặc có hai lần; nhiệm vụ lạ, trùng, được giao mà không được lấy, hoặc số lấy khác số giao; `DispatchPlanner.Fits`
không đạt (BR-10, BR-11, BR-13), hoặc pin robot không đủ cho cả chuyến kể cả đường về (BR-12, `TripBattery.Lasts`). Đạt thì backend tự
tính chuyến bằng `DispatchPlanner.Evaluate` như `compose()` của engine và ghi `Source = AI`.

Pin được kiểm lại ở mọi chỗ giao việc: Operator kéo đơn sang robot (`409 BR-12_BATTERY_SHORT`), lúc phát lệnh (kế hoạch cũ → `PLAN_STALE`,
soạn lại), chọn robot thay thế khi sự cố B1, và chuyến định kỳ (tính cả vòng).

## Dự phòng

`HttpAiScheduler` trả null khi: `aiDown` của `/dev/state` bật (không gọi HTTP), lỗi mạng, quá giờ, mã lỗi, JSON sai, thiếu `plans`.
Null hoặc kế hoạch bị bỏ → `DispatchPlanner.Fallback` (BR-15: việc khẩn trước, rồi điểm cao trước; chỉ robot đủ pin),
`Source = FALLBACK`, và `AiDownReporter` mở sự cố `AI_DOWN` sau khi
commit (`IncidentCommandService.RaiseAsync` trả sự cố đang mở thay vì tạo thêm). Kế hoạch AI trở nên cũ trong lúc chờ khoá (robot hay
nhiệm vụ vừa đổi) thì cũng dùng dự phòng nhưng không mở sự cố. Lần sau AI trả kế hoạch dùng được thì sự cố `AI_DOWN` đang mở tự đóng
(`IncidentCommandService.AiRecoveredAsync`, hệ thống đóng, dòng thời gian "AI dispatcher phản hồi lại, tự đóng sự cố").

## Test

`RobotMissionMS.Tests/AiPlanTests.cs`: `FakeAiScheduler` thay AI thật trong `ApiFixture` (mặc định tắt); `HttpAiSchedulerTests` dùng
handler giả cho 500, 400, JSON sai, quá giờ, `aiDown`, địa chỉ rỗng.
