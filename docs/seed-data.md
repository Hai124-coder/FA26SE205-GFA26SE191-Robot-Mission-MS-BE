# Seed dữ liệu phát triển

Seeder là chương trình chạy tay, không phải API hay migration, không tự chạy khi mở backend.
Nguồn dữ liệu: `capstone-project/src/legacy/engine.js` và docs/04. **Frontend là chuẩn.**
Cần chạy script `016` trở đi trước (`SortOrder` có từ `024`).

## Chế độ

| Lệnh | Việc làm |
| --- | --- |
| `--preview` | Ghi thử dữ liệu nền trong transaction rồi rollback. Có INSERT/UPDATE thật, không phải chỉ đọc |
| `--apply` | Ghi dữ liệu nền và tài khoản mẫu |
| `--demo` | Ghi dữ liệu vận hành giống lúc mở mock, kèm 14 ngày trước đó. Cần `--apply` trước |
| `--history` | Chỉ thêm 14 ngày trước đó, cho database đã có dữ liệu `--demo` |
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
| Luật | 25 khoá |
| Robot, ngăn | 9, 18 |
| Tài khoản | Admin12345, Supervisor1, Operator1 (F2), Operator2 (F3), Operator3 (F2, khoá) |

Robot mới ở trạng thái INACTIVE, chờ kết nối MQTT lần đầu, giống `POST /robots`.

## Dữ liệu vận hành (`--demo`)

- NV-0099…NV-0110, CH-01…CH-06, lượt điều phối L-001…L-005, lô NH-001 và NH-002, SC-001 và SC-002, LD-01…LD-05,
  một phiên sạc, nhật ký, 3 file bệnh viện (nhận cùng lúc; mock thả cách nhau 7 phút).
- Không để gì đang chạy (khác mock): mọi chuyến COMPLETED, NV-0110 PENDING (mở API là robot tầng 3 tự nhận), không robot ON_TRIP,
  nên chạy ngay cùng Webots được. CLEAN-02 vẫn CHARGING; khi Webots báo robot rảnh, backend tự đóng phiên sạc.
- 09:12 của mock = lúc chạy lệnh; mọi giờ dời theo, trừ giờ chạy của lịch.
- Robot được đặt đúng trạng thái trong mock, ghi đè trạng thái, pin, vị trí hiện có. Dừng nếu đang có chuyến hoặc phiên sạc mở.
- Không ghi `RobotCommandOutbox`: không lệnh nào xuống robot.
- Đã có lượt L-001 thì không thêm gì.

## 14 ngày trước đó (`--history`, `--demo` tự thêm)

Để màn báo cáo, lịch sử và biểu đồ có dữ liệu của một bệnh viện đang chạy. Mã: `HistoryDataSeeder.cs` (người, hàng, lịch),
`HistoryDeliveries.cs` (file, lượt điều phối, chuyến), `HistoryIncidents.cs` (sự cố), `HistoryCatalog.cs` (danh sách để sửa).

| Nhóm | Số lượng (chạy ngày 02/01/2027) | Mã |
| --- | --- | --- |
| Nhiệm vụ | 419: 363 giao hàng, 56 gom rác và lau hành lang | NV-0111… |
| Phiếu, file, lô nhập | 281, 56, 78 | YC-0048…, FILE-4…, NH-003… |
| Lượt điều phối, chuyến | 268 (5 dự phòng, 4 có người chọn robot), 325 | L-006…; từ L-100 lấy số của `PlanCode_seq`, chuyến lấy số của `TripCode_seq` |
| Sự cố | 24, đủ 7 loại | SC-003… |
| Tài khoản, mặt hàng, yêu cầu quên mật khẩu | 15, 8, 20 | YM-1…YM-20 |

- Nội dung lần nào cũng như nhau, chỉ ngày dời theo ngày chạy. Cuối tuần ít đợt hơn, nên số lượng lệch vài phần trăm theo thứ.
- Từng lượt do bộ tính của backend (`DispatchPlanner`) chọn trên bản đồ đang phát hành; dòng và câu chữ giống các service ghi.
- Mọi việc đã xong từ tối hôm trước: không chuyến hay sự cố nào còn mở, không đổi robot, không ghi `RobotCommandOutbox`.
- Vài đơn trễ, đủ ba nguyên nhân của màn báo cáo. Mỗi đơn trễ và mỗi sự cố là một dòng `Stories` trong `HistoryCatalog.cs`.
- 15 tài khoản có mật khẩu ngẫu nhiên: Admin đặt lại mật khẩu thì mới đăng nhập được. 3 tài khoản đang khoá, 1 người mới chưa đăng nhập lần nào.
- LD-06…LD-20 là lịch cũ đã xoá, chỉ để giữ các chuyến định kỳ đã chạy: màn Lịch không hiện, worker không chạy.
- Đã có lượt L-006 thì không thêm gì. Sau `--demo`, chuyến thật đầu tiên là CH-425, lượt thật đầu tiên là L-274.
- Bảng danh mục vẫn dưới 20 dòng vì bản chất chỉ có bấy nhiêu: vai trò, tầng, loại robot, loại nhiệm vụ, điểm lấy, phiên bản bản đồ, robot, trạm sạc, ngăn.

**Không lấy số của 14 ngày này làm bằng chứng cho AI** (giao nhanh hơn bao nhiêu, tỉ lệ đúng hẹn): đây là dữ liệu mẫu.
Số đo của AI lấy từ `ai-scheduler/benchmark.py` và `benchmark_day.py` trong repo Simulator-AI.

**Lịch định kỳ khi chạy API sau `--demo`:** `ScheduleWorker` bật ở mọi môi trường (phiên 6c). Nó không chạy bù giờ đã qua lúc API
tắt: chỉ các giờ từ lúc API mở (trừ 1 phút) trở đi. Chuyến định kỳ gửi `order` cho robot như chuyến giao hàng (A6 đã sửa).
Muốn tắt thì đặt `Schedules:Enabled=false`.
