# Seed dữ liệu phát triển

Seeder là chương trình chạy tay, không phải API hay migration, không tự chạy khi mở backend.
Nguồn dữ liệu: `capstone-project/src/legacy/engine.js` và docs/04. **Frontend là chuẩn.**
Cần chạy script `016` trở đi trước (`SortOrder` có từ `024`).

## Chế độ

| Lệnh | Việc làm |
| --- | --- |
| `--preview` | Ghi thử dữ liệu nền trong transaction rồi rollback. Có INSERT/UPDATE thật, không phải chỉ đọc |
| `--apply` | Ghi dữ liệu nền và tài khoản mẫu |
| `--demo` | Ghi dữ liệu vận hành giống lúc mở mock. Cần `--apply` trước |
| `--create-admin` | Tạo một Admin, nhập tương tác |

```powershell
$env:DOTNET_ENVIRONMENT = 'Development'
dotnet run --project RobotMissionMS.Seeder -- --preview
```

Chỉ ghi vào `ConnectionStrings:DefaultConnection`; từ chối nếu trùng host, user và database với `SharedConnection`.
Mật khẩu tài khoản mẫu đọc từ User Secrets `Seeder:DefaultPassword` (từ 8 ký tự, có chữ và số).

## Nguyên tắc

- Thêm dòng thiếu, điền cột NULL. Giá trị khác catalog thì giữ nguyên và in `WARNING`.
- Không đổi mật khẩu, vai trò hay trạng thái của tài khoản đã có; chỉ gắn cờ Admin cố định cho `Admin12345` nếu chưa ai có.
- Ngoại lệ duy nhất có thay trạng thái dòng cũ: bản đồ seed v1 (60 × 10 m) chuyển ARCHIVED khi v2 được phát hành.
  Bản đồ không mang dấu seed thì Seeder dừng, không đụng tới.
- Một transaction và advisory lock cho cả lần chạy; lỗi thì rollback hết. Giá trị sequence không rollback.

## Dữ liệu nền (`--apply`)

| Nhóm | Số lượng |
| --- | --- |
| Vai trò, tầng | 3, 2 |
| Loại robot, loại nhiệm vụ | 4, 5 |
| Mặt hàng (kg, quy cách, sức chứa ngăn) | 16 |
| Bản đồ mỗi tầng | 37 node, 36 cạnh, 102 × 44 m, y hướng lên |
| Vị trí, trạm sạc mỗi tầng | 25, 4 (2/1/1/1 cổng) |
| Điểm lấy theo loại nhiệm vụ và tầng | 5 (thay script 004) |
| Luật | 20 khoá |
| Robot, ngăn | 9, 18 |
| Tài khoản | Admin12345, Supervisor1, Operator1 (F2), Operator2 (F3), Operator3 (F2, khoá) |

Robot mới ở trạng thái INACTIVE, chờ kết nối MQTT lần đầu, giống `POST /robots`.

## Dữ liệu vận hành (`--demo`)

- NV-0099…NV-0110, CH-01…CH-06, kế hoạch L-001 và L-002, lô NH-001 và NH-002, SC-001 và SC-002, LD-01…LD-05,
  một phiên sạc, nhật ký, 3 file bệnh viện (nhận cùng lúc; mock thả cách nhau 7 phút).
- Không để gì đang chạy (khác mock): mọi chuyến COMPLETED, NV-0110 PENDING chờ lập kế hoạch, không robot ON_TRIP,
  nên chạy ngay cùng Webots được. CLEAN-02 vẫn CHARGING; khi Webots báo robot rảnh, backend tự đóng phiên sạc.
- 09:12 của mock = lúc chạy lệnh; mọi giờ dời theo, trừ giờ chạy của lịch.
- Robot được đặt đúng trạng thái trong mock, ghi đè trạng thái, pin, vị trí hiện có. Dừng nếu đang có chuyến hoặc phiên sạc mở.
- Không ghi `RobotCommandOutbox`: không lệnh nào xuống robot.
- Đã có kế hoạch L-001 thì không thêm gì.

**Cẩn thận khi chạy API sau `--demo`:** `ScheduleWorker` chạy mọi lịch trong ngày đã qua giờ mà chưa có lượt chạy, kể cả
khi API mở muộn. `--demo` ghi sẵn lượt chạy cho các giờ đã qua của hôm đó, nhưng các giờ còn lại trong ngày và từ hôm sau
lịch vẫn chạy, và do lỗi A6 (docs/06) robot sẽ kẹt ON_TRIP. Vì vậy `appsettings.Development.json` đặt `Schedules:Enabled=false`: `ScheduleWorker` không chạy ở Development cho tới khi
sửa xong A6. Không khai báo thì mặc định là `true`.
