# Contract tổng quan, báo cáo và nhật ký – phần 11

Cập nhật phiên 7e (06/12/2026). Chuẩn là frontend và mock (`capstone-project/src/mocks/server/handlers/reports.js`, `dto.js`);
hình DTO đầy đủ ở `capstone-project/docs/02-danh-sach-api-backend.md` mục 11, so sánh với engine ở `docs/06` §3.22.
Code: `Business/Features/Reports/Services/OperationsMetrics.cs` (luật tính chung), `SupervisorReportService.cs`,
`Api/Contracts/FrontendReportContracts.cs` (nhãn, màu, CSV, XLSX), `DashboardController`, `ReportsController`.

## 1. Quy ước chung

- API dùng tiền tố `/api/v1`. Chỉ Supervisor (`SupervisorOnly`); Operator, Administrator nhận 403.
- Ngày là ngày Việt Nam (`VietnamTime`). `from`, `to` dạng `yyyy-MM-dd`, `from <= to`, tối đa 93 ngày.
- `floor` là mã tầng; `all` hoặc bỏ trống là mọi tầng; tầng không còn hoạt động trả 404 `NOT_FOUND`.
- Lỗi là ProblemDetails, mã ở `type`, câu tiếng Việt ở `detail`: `REPORT_INVALID_QUERY`, `REPORT_RANGE_TOO_LARGE`,
  `REPORT_FORMAT_INVALID`.
- Trả mã công khai (`NV-…`, `SC-…`, `L-…`, mã robot), không trả GUID.

## 2. Luật tính (`OperationsMetrics`, theo `engine.js`)

- Xong = `COMPLETED` + `COMPLETED_BY_HUMAN`; thất bại = `DELIVERY_FAILED`.
- Lúc giao = `ArrivedAt` của lần giao mới nhất, không có thì `CompletedAt`. Trễ khi lúc giao ≥ giờ hẹn +
  `Scheduler.GraceSeconds` (300); đơn chưa xong trễ khi bây giờ ≥ mốc đó.
- Nguyên nhân trễ, theo thứ tự: `INCIDENT` (có sự cố gắn đơn hoặc chuyến), `WAIT_ROBOT` (nằm ở hàng chờ lâu hơn
  thời gian giao), `TRANSIT`.
- "Trong ngày" của Tổng quan và Hiệu suất: đơn tạo hôm nay, đóng hôm nay, hoặc còn mở.
- Độ sẵn sàng: cửa sổ max(06:00, lúc tạo robot) tới bây giờ; trừ thời gian lỗi (telemetry `ERROR`), bảo trì (nhật ký
  `ROBOT_MAINTENANCE_ENTERED`/`ROBOT_BACK_IN_SERVICE` + telemetry), mất kết nối (sự cố `DISCONNECTED`, hoặc từ `LastHeartbeatAt`);
  thời gian tạm ngưng (`ROBOT_SUSPENDED`/`ROBOT_RESUMED`) bỏ khỏi cửa sổ. Robot "Chờ kết nối" không có độ sẵn sàng.
- Điểm = 40% hoàn thành + 25% đúng hẹn + 35% sẵn sàng; phần thiếu bỏ ra, chia lại trọng số; không có đơn thì không có điểm.
- Quãng đường: `DispatchPlanTrip.EstimatedDistanceM` của chuyến đã xong; chuyến định kỳ lấy độ dài đường
  home → điểm dừng → home trên `MapRoutes`. Là số dự kiến, không phải số đo.

## 3. Endpoint

- `GET /dashboard/overview`: KPI hôm nay, sự cố mở, đơn quá giờ hẹn, nhiệm vụ xong theo giờ (6 giờ, sớm hơn nếu ban đêm có việc xong, tới max(12, giờ hiện tại))
  tách theo loại, việc đang làm của robot (chuyến `DISPATCHED`/`IN_PROGRESS`, điểm dừng đầu chưa xong).
- `GET /reports/operations?from&to&floor`: theo ngày; mỗi lượt robot rời trạm theo `ReleasedAt` (`AverageDeliverySec`,
  `BaselineAverageDeliverySec`, `LateMinutes`, `BaselineLateMinutes`, `Source`, `ManualEditCount`; cộng bằng trung bình theo lượt); sự cố theo `CreatedAt`, xử lý bởi `ResolvedByUser` (không có thì "hệ thống tự đóng").
  Không còn `groupBy`. `sampleDays` luôn 0.
  `avgMin`: phút từ lúc tạo tới lúc giao, chỉ tính đơn không hẹn giờ vì đơn hẹn giờ nằm chờ là đúng ý.
- `GET /reports/operations/export?…&format=csv|xlsx`: CSV một bảng theo ngày, 20 cột tiếng Việt, UTF-8 BOM, dấu phẩy, CRLF,
  ô văn bản trong nháy kép, ô bắt đầu bằng `= + - @` thêm `'`. XLSX (ClosedXML) 4 sheet: Tổng hợp, Theo ngày, Giao trễ theo khoa,
  Sự cố theo Operator. Tên file `RMMS_bao-cao-van-hanh_yyyyMMdd-HHmm.csv|xlsx`.
- `GET /reports/robot-performance?floor`: từ 06:00 hôm nay, robot đang trong đội; `retired` đếm mọi robot đã ngừng dùng.
- `GET /plans/{code}` (ở `PlansController`, Operator tầng mình và Supervisor): lượt điều phối theo mã `L-…` cùng các nhiệm vụ robot đã nhận.

## 4. Nhật ký hoạt động

`GET /api/v1/logs?actor&action&from&to&q&page&pageSize` – Supervisor, Administrator.

- `actor` là `UserId`; `action` khớp chính xác không phân biệt hoa thường.
- `q` tìm không phân biệt hoa thường trong username, full name, action, nội dung
  và mã công khai của đối tượng: dòng lưu `Mission:{id}` được tìm bằng `NV-…`,
  mã chuyến `CH-…` ra mọi dòng của chuyến đó. Không tìm trong GUID vì màn hình
  không hiện GUID.
- `page` mặc định 1; `pageSize` mặc định 20, tối đa 100.
- Kết quả sắp xếp `timestamp DESC, id DESC`.

Response:

```json
{
  "items": [{
    "id": 125,
    "timestamp": "2026-11-23T03:00:00Z",
    "actor": { "id": "...", "username": "operator01", "fullName": "Nguyễn A" },
    "action": "TASK_CANCELLED",
    "targetObject": "Mission:...",
    "message": "TASK_CANCELLED – Mission:..."
  }],
  "page": 1,
  "pageSize": 20,
  "total": 1
}
```

`actor` là `null` cho tác nhân hệ thống; `message` được tạo bởi backend từ
`action` và `targetObject`, không thêm cột lưu trữ mới.

`GET /api/v1/logs/export` nhận cùng filter, xuất CSV, không phân trang và bị
giới hạn 50.000 dòng. Vượt giới hạn trả `409 LOG_EXPORT_LIMIT_EXCEEDED`.

## 5. Ranh giới chưa chốt

- `GET /reports/robot-performance` đã làm ở 7e với quãng đường **dự kiến** (không cần script mới). Muốn quãng đường đo thật
  thì phải lưu quãng đường của chuyến (script mới).
- `GET /events` chưa triển khai: ActivityLog chưa bao phủ mọi operational event
  và chưa phải event store theo tầng. Endpoint này được chốt cùng phần realtime.
- Các API ghi Schedule, Charging Session và thao tác robot/trip phải được bổ
  sung ActivityLog trước khi coi nhật ký là hoàn chỉnh.
