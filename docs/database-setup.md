# Kết nối database Supabase

BE dùng .NET 8, EF Core 8 và Npgsql để truy cập PostgreSQL có sẵn trên Supabase.
Database hiện là nguồn cấu trúc chính (Database First).

## Thứ tự chạy script

| Database | Chạy |
| --- | --- |
| Mới, trống | `000_baseline_schema.sql`, rồi `016` trở đi theo thứ tự |
| Đã có (database chung, bản thử) | Chỉ `016` trở đi theo thứ tự |

`000` là dump thật của database chung (30/11/2026), **đã gồm 001–015**: không chạy 001–015 sau `000`.
`016` bắt buộc ngay sau `000`, vì quyền mặc định của Supabase cấp TRUNCATE cho `anon` và `authenticated`.

```powershell
psql -X -v ON_ERROR_STOP=1 -f database/scripts/016_security_revoke_public_roles.sql
```

Kết nối truyền bằng biến môi trường `PGHOST`, `PGUSER`, `PGPASSWORD`…, đặt `PGCLIENTENCODING=UTF8`; không ghi mật khẩu
trên dòng lệnh. Mỗi script tự mở transaction (020 có hai, vì giá trị enum mới phải commit trước). Riêng `000` chạy
thêm `--single-transaction`.

### Trạng thái từng script

| Script | Nội dung | Bản thử | Database chung |
| --- | --- | --- | --- |
| 000 (001–015) | Schema gốc | Đã có, qua `pg_restore` 30/11/2026 | Đã có |
| 016_security_revoke_public_roles | RLS, thu hồi quyền `anon`/`authenticated` | **Đã chạy** 30/11/2026 | CHƯA |
| 017_catalog_map_display_data | Phòng, hành lang, L/kg, lý do giới hạn, ghi chú | **Đã chạy** 30/11/2026 | CHƯA |
| 018_users_and_activity_log | Xoá mềm, Admin cố định, nhật ký theo tầng | **Đã chạy** 30/11/2026 | CHƯA |
| 019_mission_trip_execution | Loại chuyến, ngăn, lần giao, bộ đếm giờ | **Đã chạy** 30/11/2026 | CHƯA |
| 020_plan_incident_schedule_codes | Mã công khai, điểm AI, người xử lý sự cố | **Đã chạy** 30/11/2026 | CHƯA |
| 021_mqtt_contract_checks | RETURNING, lệnh MQTT mới | **Đã chạy** 30/11/2026 | CHƯA |
| 022_align_reference_data | Sửa dữ liệu mẫu cũ theo frontend (chỉ dữ liệu) | **Đã chạy** 30/11/2026 | CHƯA |
| 023_user_soft_delete_and_reset_codes | Tên đã xoá dùng lại được, mã YM- cho yêu cầu đặt lại | **Đã chạy** 30/11/2026 | CHƯA |
| 024_short_codes_import_text_sort_order | Mã NV-/YC-/NH-/DR-, chữ gốc của dòng import, file bệnh viện của lô nháp, thứ tự danh mục | **Đã chạy** 30/11/2026 | CHƯA |
| 025_trip_codes_plan_robots | Mã chuyến CH-, robot của kế hoạch nháp, số đơn trễ của phương án so sánh, outbox cho chuyến định kỳ | **Đã chạy** 02/12/2026 | CHƯA |
| 026_outbox_delivery_ack | Outbox `DELIVERED`, `DeliveredAt`, `ResendCount` (COMMAND_DONE, gửi lại), lệnh `SKIP` | CHƯA | CHƯA |
| 027_map_background_image | `MapVersions.BackgroundImagePath` từ varchar(500) thành text (ảnh nền tầng là data URL ≤ 2 MB, SC-03) | CHƯA | CHƯA |
| 028_robot_type_home_label_mode_commands | Cột `RobotTypes.HomeLabel` (nhãn nơi về nghỉ và sạc, SC-05), lệnh outbox `SUSPEND`, `ACTIVATE` | CHƯA | CHƯA |
| 029_trip_battery_and_due_times | 5 dòng `SystemSettings` (chỉ dữ liệu): pin mỗi mét, pin dự trữ, hạn ngầm của đơn không ghi hạn | CHƯA | CHƯA |
| 030_lost_robot_after_four_seconds | `Robot.HeartbeatTimeoutSeconds` 5 → 4 (chỉ dữ liệu, giữ nguyên nếu Admin đã đặt số khác), để cảnh báo mất robot hiện trong 5 giây (NFR-02) | CHƯA | CHƯA |
| 031_continuous_dispatch | Điều phối liên tục: tạm dừng theo tầng, giữ đơn và robot Operator chọn, thời gian giao trung bình của từng lượt; chỉ còn hai mức ưu tiên (`HIGH` thành `NORMAL`); huỷ các kế hoạch nháp; khung giờ hẹn 10 phút trước, 5 phút sau | CHƯA | CHƯA |
| Seeder `--apply` | Dữ liệu nền, tài khoản mẫu | **Đã chạy** 30/11/2026 | Không chạy |
| Seeder `--demo` | Dữ liệu vận hành mẫu | **Đã chạy** 30/11/2026 | Không chạy |
| Seeder `--history` | 14 ngày vận hành trước đó | Chưa chạy | Không chạy |

026 mới chỉ chạy trên database cục bộ (Docker `rmms-pg`, 06/12/2026). 027 mới chỉ chạy trên database cục bộ (06/12/2026, đã duyệt); database nào chưa có 027 thì ảnh nền dài hơn 500 ký tự
lưu lỗi. 028 mới chỉ chạy trên database cục bộ (06/12/2026, đã duyệt); database nào chưa có 028 thì EF lỗi khi đọc `RobotTypes`
và outbox từ chối lệnh tạm ngưng, kích hoạt lại.

Phiên 7d (SC-15 Lịch định kỳ, SC-18 phiên sạc, SC-19 Lịch sử nhiệm vụ, 06/12/2026) **không cần script mới**: mã lịch `LD-…` dùng
cột `ScheduleCode` và sequence của 020, nhiệm vụ sinh từ lịch lấy mã `NV-…` từ `MissionCode_seq` của 024.

029 chưa chạy ở database nào (22/12/2026). Thiếu 029 thì backend vẫn chạy và dùng đúng các số mặc định trong script; chạy rồi mới chỉnh
được trong bảng cấu hình.

030 chưa chạy ở database nào (29/12/2026). Database tạo mới bằng Seeder đã có sẵn số 4. Database cũ: chạy script này, hoặc Admin đặt
"Mất kết nối sau (giây)" = 4 ở màn Cấu hình hệ thống.

Cập nhật bảng này ngay sau mỗi lần chạy. Code của nhánh này cần 016–021, 023, 024, 025, 026, 027 và 028: **phải chạy script trước khi triển khai code**,
nếu không EF sẽ đọc cột chưa có. Chiều ngược lại an toàn: code cũ vẫn chạy được trên schema mới.

Test: `dotnet test RobotMissionMS.Tests` (cần Docker đang chạy). Test tự dựng Postgres 17 tạm từ `000` và `016` trở đi,
không nạp User Secrets nên không chạm bản thử hay database chung.

Sao chép database chung sang bản thử: `database/tools/clone/Clone-SharedToTrial.ps1` (`Dump`, `Plan`, `Restore`).
File dump có mật khẩu đã băm: để ngoài repo, không commit.

## Dữ liệu để phát triển API

Đã có công cụ `RobotMissionMS.Seeder` chạy thủ công, gồm chế độ preview (rollback)
và apply (lưu). Xem [hướng dẫn seed dữ liệu](seed-data.md) để tạo dữ liệu nền,
hiểu dữ liệu mẫu và cách bổ sung demo theo module. Công cụ không thay đổi schema.

## Cấu hình trên máy phát triển

Trong Visual Studio, nhấp phải `RobotMissionMS.Api` > **Manage User Secrets**.
Lưu chuỗi kết nối Supabase ở khóa `ConnectionStrings:DefaultConnection`.
Không lưu mật khẩu trong source code hoặc commit file secrets.
Khi triển khai, cung cấp biến môi trường `ConnectionStrings__DefaultConnection`.

Chuỗi kết nối hiện dùng Session pooler cổng 5432 và SSL. Lấy chính xác host,
username và mật khẩu từ project Supabase của bạn. Cấu hình SSL Require hiện
mã hóa đường truyền; khi triển khai nên cấu hình VerifyFull với chứng chỉ tin cậy
theo hướng dẫn Supabase, thay vì bỏ qua xác minh chứng chỉ.

## Cấu hình MQTT để gửi lệnh cho robot

Worker gửi lệnh MQTT mặc định tắt (`Mqtt:Enabled=false`) nên có thể chạy API khi
chưa có broker. Khi tích hợp broker, đặt các giá trị nhạy cảm trong User Secrets
hoặc biến môi trường, không đặt trong `appsettings.json`:

```json
{
  "Mqtt": {
    "Enabled": true,
    "Host": "broker.example.internal",
    "Port": 8883,
    "UseTls": true,
    "Username": "rmms-backend",
    "Password": "<secret>"
  }
}
```

Worker gửi lệnh từ `RobotCommandOutbox` theo QoS 1. `ClientId` mặc định là
`rmms-backend`; nếu chạy nhiều instance API, cấu hình mỗi instance một ClientId
riêng. Có thể điều chỉnh `Mqtt:BatchSize`, `PollIntervalSeconds`, `LockSeconds`
và `MaxAttempts` khi cần, còn các giá trị mặc định hiện là 10, 2, 30 và 5.

## Chạy và kiểm tra

```powershell
dotnet build RobotMissionMS.sln
dotnet run --project RobotMissionMS.Api --launch-profile https
```

Mở `https://localhost:7256/swagger`, gọi `GET /health/database`.
Kết nối thành công trả HTTP 200 với `{"status":"connected"}`; không kết nối
được trả HTTP 503. Endpoint này chỉ được bật trong môi trường Development.

## Cấu trúc code

- `RobotMissionMS.DataAccess/Entities`: entity của 40 bảng trong schema public.
- `RobotMissionMS.DataAccess/Persistence/RobotMissionDbContext.cs`: cấu hình bảng và quan hệ.
- `RobotMissionMS.DataAccess/Enums/DatabaseEnums.cs`: 31 enum PostgreSQL với nhãn gốc.
- `Entities/EnumProperties.cs` và `Persistence/RobotMissionDbContext.Enums.cs`:
  bổ sung 22 cột enum cùng các index bị công cụ scaffold bỏ qua.
- `Persistence/DatabaseDataSource.cs`: đăng ký enum với Npgsql.
- `RobotMissionMS.Api/Program.cs`: đọc cấu hình, đăng ký data source và DbContext.

Business tham chiếu DataAccess. API tham chiếu Business và DataAccess để đăng ký DI.
- `Entities/FrontendAlignmentProperties.cs` và `Persistence/FrontendAlignmentModelBuilderExtensions.cs`:
  cột và bảng do 017–020 thêm.

## Khi database thay đổi

Không chạy `database update`, `EnsureCreated` hoặc tự động migrate trên database này.
Scaffold chỉ đọc metadata và sinh code, nhưng không tự ánh xạ đầy đủ enum PostgreSQL.
Khi cập nhật model, sinh vào thư mục tạm để so sánh trước, giữ các file enum bổ sung,
kiểm tra cột/enum/index mới rồi build và thử đọc lại. Các bảng hệ thống auth/storage
không thuộc model nghiệp vụ. Chưa thiết lập EF migration baseline cho database hiện có.

## Đã kiểm tra (khảo sát ban đầu, trước 016)

- Build solution thành công.
- Truy vấn tối đa một dòng ở mỗi bảng bằng EF Core, không in nội dung dữ liệu.
- Kiểm tra gửi/nhận tất cả giá trị của 18 enum qua PostgreSQL.
- Không thực hiện thao tác ghi hoặc thay đổi schema.
