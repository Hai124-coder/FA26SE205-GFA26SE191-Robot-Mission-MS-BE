<!-- Source: RMMS v8 – Danh sách API backend updated.docx (prototype v8.2, dated 2026-11-10). -->
<!-- Status: Proposed specification, not a finalized API contract. The original source is authoritative for disputed requirements. -->

# RMMS v8 – Danh sách API backend (Updated for prototype v8.2)


# RMMS v8 – Danh sách API backend

Nov 10, 2026 · @Dinh Minh Tri

Danh sách API REST mà backend .NET cần có để chuyển prototype v8.2 thành frontend ReactJS chạy thật. Mọi logic đang nằm trong prototype (chia ngăn, lập kế hoạch, xử lý sự cố, mô phỏng robot) chuyển sang backend; frontend chỉ hiển thị và gọi API. Nghiệp vụ chi tiết xem RMMS v8 – Scope hệ thống và RMMS v8 – Xử lý cảnh báo và sự cố.


## 1. Quy ước chung

Tổng cộng 97 endpoint REST chia 10 nhóm (mục 2–11), 1 hub realtime SignalR, và 1 endpoint chỉ dùng khi demo. Danh sách này là đề xuất; tên và trường có thể đổi khi nhóm backend thiết kế chi tiết.


- Đường dẫn gốc: /api/v1. JSON, tên trường camelCase. Thời gian theo ISO 8601 có múi giờ (2026-11-10T09:30:00+07:00).
- Xác thực: JWT Bearer. Access token 30 phút, refresh token 7 ngày.
- Phân quyền: theo vai trò OPERATOR, SUPERVISOR, ADMIN. Cột “Vai trò” trong các bảng dưới ghi vai trò được gọi; Supervisor được gọi mọi API GET của phần vận hành nhưng không được gọi API ghi.
- Danh sách: ?page=1&pageSize=20&sort=createdAt:desc, trả về { items, page, pageSize, total }.
- Lỗi: chuẩn ProblemDetails của ASP.NET: { type, title, status, detail, errors }. Mã lỗi nghiệp vụ nằm trong type, ví dụ BR-11_SLOT_FULL, BR-14_PLAN_LOCKED, TASK_NOT_PENDING.
- Ghi đồng thời: những bản ghi nhiều người cùng sửa (kế hoạch, sự cố, nhiệm vụ) có version; gửi If-Match khi ghi, sai thì trả 409.
- Nhật ký: mọi API ghi đều tự ghi một dòng vào nhật ký hoạt động (ai, lúc nào, làm gì), frontend không phải gọi riêng.

Phạm vi tầng: mỗi tài khoản Operator có trường floor. Backend tự lọc mọi API đọc của Operator theo tầng đó (robot, nhiệm vụ, hàng chờ, kế hoạch, chuyến, sự cố, lịch, trạm sạc, vị trí), frontend không cần gửi floor. Operator gọi API ghi lên bản ghi của tầng khác thì nhận 403 FLOOR_FORBIDDEN. Sự cố hệ thống không gắn robot (AI_DOWN, BROKER_DOWN) mọi Operator đều thấy. Supervisor và Admin thấy mọi tầng, có thể lọc bằng ?floor=.

Các enum dùng chung:


| Enum | Giá trị |
| --- | --- |
| TaskStatus | PENDING, RESCHEDULED, ASSIGNED, IN_PROGRESS, COMPLETED, COMPLETED_BY_HUMAN, DELIVERY_FAILED, CANCELLED |
| Priority | NORMAL, HIGH, URGENT |
| MissionType | MEDICINE_DELIVERY, SUPPLY_DELIVERY, SPECIMEN_TRANSPORT, WASTE_COLLECTION, CORRIDOR_CLEANING |
| RobotType | MED_CART, SUPPLY_CART, WASTE_CART, CLEAN_BOT |
| RobotStatus | INACTIVE, AVAILABLE, ON_TRIP, CHARGING, ERROR, MAINTENANCE (theo FinalDB; kết nối là cờ riêng IsConnected) |
| IncidentType | NOT_RECEIVED, WRONG_SLOT, PICKUP_SHORT, FAULT, OBSTACLE, CONGESTION, WRONG_WAY, NO_ROUTE, DISCONNECTED, LOW_BATTERY, MEET, SCHEDULE_LATE, AI_DOWN, BROKER_DOWN |
| IncidentAction | ACCEPT, REASSIGN, REQUEUE, HUMAN, HUMAN_DONE, RESUME, WAIT_MORE, GO_ON, GO_PARTIAL, WAIT_CONN, AS_FAULT, BROKER_UP, MAINTENANCE, CHARGE, NOTIFY |
| TripStatus | PLANNED, DISPATCHED, IN_PROGRESS, COMPLETED, ABORTED (theo FinalDB) |
| LocationKind | PHARMACY, STORAGE, SPECIMEN, DEPT, WASTE_STATION, WASTE_POINT, CHARGER, CLEAN_STATION, CORRIDOR |

API và database trả tên theo FinalDB; frontend tự đổi sang tên tiếng Việt để hiển thị như prototype. Bảng đối chiếu:


| Tên trên màn hình (robot) | status | isConnected |
| --- | --- | --- |
| Sẵn sàng | AVAILABLE | true |
| Đang chạy, Dừng tại điểm | ON_TRIP | true |
| Về trạm (còn trong chuyến, mang hàng về) | ON_TRIP | true |
| Về trạm (đã xong chuyến) | AVAILABLE | true |
| Đang sạc | CHARGING | true |
| Báo lỗi | ERROR | true |
| Bảo trì | MAINTENANCE | true |
| Tạm ngưng | INACTIVE | true |
| Chờ kết nối (robot mới đăng ký) | INACTIVE | false |
| Mất kết nối | giữ giá trị trước đó | false |


| Tên trên màn hình (chuyến) | Trip status |
| --- | --- |
| Chuyến trong kế hoạch đang soạn | PLANNED |
| Đã phát lệnh, robot tới hoặc đang xếp hàng ở điểm lấy | DISPATCHED |
| Đang chạy (đã rời điểm lấy, đang giao hoặc mang hàng về) | IN_PROGRESS |
| Hoàn thành | COMPLETED |
| Dừng giữa chừng (sự cố) | ABORTED |


## 2. Xác thực và người dùng

Màn đăng nhập, màn đặt mật khẩu lần đầu và SC-02 Người dùng & vai trò. RMMS là web nội bộ nên không có API đăng ký: Administrator tạo tài khoản, backend sinh mật khẩu tạm, người dùng bắt buộc đổi mật khẩu ở lần đăng nhập đầu.


- Admin gọi POST /users. Backend sinh mật khẩu tạm, trả về đúng một lần trong response, đặt mustChangePassword = true.
- Admin đưa tên đăng nhập và mật khẩu tạm cho nhân viên.
- Nhân viên gọi POST /auth/login bằng mật khẩu tạm. Response có mustChangePassword: true; frontend chuyển sang màn “Đặt mật khẩu mới”, chưa cho vào hệ thống.
- Nhân viên gọi POST /auth/change-password. Thành công thì mustChangePassword = false và vào màn đầu của vai trò.
- Đăng xuất: nút Đăng xuất trên thanh trên gọi POST /auth/logout, frontend xoá token và về màn đăng nhập để đăng nhập tài khoản khác.

Quên mật khẩu. Hệ thống nội bộ không gửi email đặt lại (tài khoản không có email). Người dùng gửi yêu cầu, Administrator xác minh rồi đặt lại:


- Ở màn đăng nhập bấm “Quên mật khẩu?”, nhập tên đăng nhập và ghi chú (không bắt buộc). Frontend gọi POST /auth/forgot-password, không cần token.
- Backend luôn trả 202 với cùng một nội dung, dù tên đăng nhập có tồn tại hay không. Nếu tài khoản tồn tại, đang hoạt động và chưa có yêu cầu đang mở thì tạo một yêu cầu (OPEN).
- Admin thấy số yêu cầu chờ ở menu Người dùng & vai trò và danh sách ở đầu màn SC-02 (GET /password-reset-requests).
- Admin xác minh đúng người rồi gọi POST /users/{id}/reset-password (yêu cầu thành DONE, nhận mật khẩu tạm để đưa cho nhân viên), hoặc từ chối bằng POST /password-reset-requests/{id}/reject (REJECTED, mật khẩu giữ nguyên).
- Nhân viên đăng nhập bằng mật khẩu tạm và đặt mật khẩu mới như lần đăng nhập đầu. Nếu nhân viên nhớ lại và đăng nhập được bằng mật khẩu cũ thì yêu cầu tự huỷ (CANCELLED).

| Method | Endpoint | Vai trò | Mô tả |
| --- | --- | --- | --- |
| POST | /auth/login | Tất cả | Đăng nhập bằng username, password. Trả accessToken, refreshToken, thông tin người dùng, vai trò, tầng được gán và mustChangePassword. Sai tên hoặc sai mật khẩu đều trả 401 INVALID_CREDENTIALS với cùng một thông báo. Tài khoản bị khoá: 403 ACCOUNT_LOCKED. Đăng nhập thành công thì huỷ yêu cầu đặt lại mật khẩu đang mở của chính tài khoản đó |
| POST | /auth/change-password | Tất cả | Đổi mật khẩu: currentPassword, newPassword. Dùng cho lần đăng nhập đầu (currentPassword là mật khẩu tạm) và khi người dùng tự đổi. Thành công: mustChangePassword = false, thu hồi mọi refresh token cũ, trả cặp token mới |
| POST | /auth/forgot-password | Không cần đăng nhập | Gửi yêu cầu đặt lại mật khẩu: username, note (tuỳ chọn, tối đa 120 ký tự). Luôn trả 202 với cùng nội dung để không lộ tài khoản nào tồn tại. Chỉ tạo yêu cầu khi tài khoản tồn tại, đang hoạt động và chưa có yêu cầu OPEN. Giới hạn số lần gọi theo IP |
| POST | /auth/refresh | Tất cả | Đổi refresh token lấy access token mới |
| POST | /auth/logout | Tất cả | Đăng xuất: thu hồi refresh token. Frontend xoá token và về màn đăng nhập |
| GET | /auth/me | Tất cả | Người đang đăng nhập, vai trò, floor (tầng của Operator; null với Supervisor và Admin), mustChangePassword, danh sách màn được xem và màn chỉ xem (để frontend dựng menu) |
| GET | /users | Admin | Danh sách người dùng kèm floor, active, mustChangePassword (hiện nhãn “Chờ đổi mật khẩu”), hasOpenResetRequest (hiện nhãn “Yêu cầu đặt lại”), lastLoginAt; lọc role, floor, active |
| POST | /users | Admin | Tạo người dùng: username, họ tên, vai trò, floor (bắt buộc khi vai trò là Operator, bỏ trống với vai trò khác). Admin không gửi mật khẩu: backend tự sinh mật khẩu tạm, trả tempPassword một lần trong response, đặt mustChangePassword = true |
| PUT | /users/{id} | Admin | Sửa họ tên, vai trò, floor. Đổi sang Operator thì phải có floor; đổi sang vai trò khác thì floor về null |
| PATCH | /users/{id}/status | Admin | Khoá hoặc mở khoá tài khoản (active: false); khoá thì thu hồi refresh token của người đó |
| POST | /users/{id}/reset-password | Admin | Đặt lại mật khẩu: mật khẩu cũ hết hiệu lực ngay, backend sinh mật khẩu tạm mới và trả tempPassword một lần, đặt mustChangePassword = true, thu hồi refresh token, đóng (DONE) mọi yêu cầu đặt lại đang mở của người đó. Admin không gọi được cho chính mình (dùng /auth/change-password) |
| GET | /password-reset-requests | Admin | Yêu cầu đặt lại mật khẩu: mã, người dùng, vai trò, tầng, ghi chú, thời điểm gửi, trạng thái (OPEN, DONE, REJECTED, CANCELLED), người xử lý. Lọc status (mặc định OPEN) |
| POST | /password-reset-requests/{id}/reject | Admin | Từ chối một yêu cầu OPEN khi không xác minh được người gửi; mật khẩu giữ nguyên |

Ví dụ tạo Operator tầng 3 (floor phải là mã tầng đang có, sai thì 400):


```text
POST /users
{ "username": "tam.vm", "fullName": "Võ Minh Tâm", "role": "OPERATOR", "floor": "F3" }

201 Created
{ "id": 6, "username": "tam.vm", "fullName": "Võ Minh Tâm", "role": "OPERATOR", "floor": "F3",
  "active": true, "mustChangePassword": true, "tempPassword": "Zp9p7QAMgh" }
```

Lần đăng nhập đầu của tài khoản đó:


```text
POST /auth/login
{ "username": "tam.vm", "password": "Zp9p7QAMgh" }

200 OK
{ "accessToken": "...", "refreshToken": "...", "mustChangePassword": true,
  "user": { "id": 6, "username": "tam.vm", "fullName": "Võ Minh Tâm", "role": "OPERATOR", "floor": "F3" } }

POST /auth/change-password
{ "currentPassword": "Zp9p7QAMgh", "newPassword": "Tam@12345" }

200 OK
{ "accessToken": "...", "refreshToken": "...", "mustChangePassword": false }
```

Quy tắc backend phải giữ:


- Chặn khi chưa đổi mật khẩu: token của tài khoản còn mustChangePassword = true chỉ gọi được /auth/change-password, /auth/me, /auth/logout. Mọi API khác trả 403 PASSWORD_CHANGE_REQUIRED. Chặn ở backend, không chỉ ở frontend.
- Quy tắc mật khẩu mới: ít nhất 8 ký tự, có cả chữ và số, khác tên đăng nhập (400 WEAK_PASSWORD), khác mật khẩu đang dùng (400 PASSWORD_SAME_AS_OLD). currentPassword sai: 400 WRONG_CURRENT_PASSWORD.
- Mật khẩu tạm: 10 ký tự chữ và số, sinh ngẫu nhiên ở backend, chỉ trả một lần. Không có API nào xem lại; làm mất thì Admin đặt lại.
- Lưu trữ: chỉ lưu hash (PasswordHasher của ASP.NET Core Identity). Không ghi mật khẩu hay mật khẩu tạm vào nhật ký; nhật ký chỉ ghi “Thêm người dùng”, “Đặt lại mật khẩu”, “Đổi mật khẩu” kèm tên tài khoản.

Không có API nào cho người dùng tự đặt lại mật khẩu khi chưa đăng nhập: /auth/forgot-password chỉ tạo yêu cầu, việc đặt lại luôn qua Admin. Nhật ký ghi “Yêu cầu đặt lại mật khẩu” (người thực hiện: chưa đăng nhập), “Từ chối yêu cầu”, “Huỷ yêu cầu”.

Hai điểm prototype chưa làm, nhóm quyết có cần không: mật khẩu tạm có hết hạn không (ví dụ sau 72 giờ), và có tạm khoá đăng nhập sau nhiều lần nhập sai không. Nếu sau này tài khoản có email, có thể thêm đặt lại qua email mà không đổi các API trên.

Không xoá cứng người dùng, vì nhật ký và sự cố còn trỏ tới tên người xử lý; chỉ khoá.


## 3. Tầng, bản đồ, vị trí, trạm sạc

Màn SC-03 Tầng & bản đồ, SC-04 Vị trí & điểm dừng; bản đồ còn dùng cho SC-13 Bản đồ trực tiếp. Bản đồ gồm node (vị trí) và đoạn đường (edge) nối các node.

`GET /floors`, `GET /locations`, `GET /charging-stations` và
`GET /floors/{floorCode}/map-versions` trả `{ "items": [], "page": 1,
"pageSize": 20, "total": 0 }`; `page` bắt đầu từ 1 và `pageSize` tối đa 100.
Query phân trang sai trả 400.


| Method | Endpoint | Vai trò | Mô tả |
| --- | --- | --- | --- |
| GET | /floors | Tất cả | Danh sách tầng (mã, tên, mô tả, trạng thái bảo trì) |
| POST | /floors | Admin | Thêm tầng |
| PUT | /floors/{floorCode} | Admin | Sửa tên, mô tả, ảnh nền |
| GET | /floors/{floorCode}/map | Tất cả | Bản đồ đang phát hành: node (toạ độ, loại), edge (độ dài, đang khoá không) |
| POST | /floors/{floorCode}/map-versions | Admin | Tải file bản đồ mới (bản nháp). Trả danh sách lỗi (D1) và node đang dùng bị xoá (D2) |
| GET | /floors/{floorCode}/map-versions | Admin | Lịch sử bản đồ của tầng |
| POST | /floors/{floorCode}/map-versions/{versionId}/publish | Admin | Phát hành bản nháp; từ chối nếu còn lỗi hoặc còn vướng node |
| PATCH | /floors/{floorCode}/edges/{edgeId} | Admin | Khoá hoặc mở một đoạn đường tạm thời (D3), không cần file mới |
| POST | /floors/{floorCode}/maintenance | Admin | Bật hoặc tắt bảo trì tầng: ngừng phát chuyến mới, chuyến đang chạy làm nốt (D4) |
| GET | /locations | Tất cả | Vị trí; lọc floor, kind. Dùng cho ô chọn khoa, điểm lấy |
| POST | /locations | Admin | Thêm vị trí: mã, tên, tầng, loại, node trên bản đồ; vị trí sạc tạo kèm trạm |
| PUT | /locations/{code} | Admin | Sửa vị trí; không đổi sang/từ loại vị trí sạc |
| PATCH | /locations/{code}/status | Admin | Ngừng dùng một vị trí; từ chối nếu đang có đơn chờ hoặc lịch dùng nó (trả danh sách chỗ đang dùng) |
| GET | /charging-stations | Tất cả | Trạm sạc: số cổng, cổng đang dùng, robot đang sạc, robot chờ cổng (SC-18) |
| PATCH | /charging-stations/{code} | Admin | Sửa số cổng sạc |

### Contract `GET /charging-stations`

Mỗi trạm trả ảnh chụp số cổng và hai danh sách robot active. `chargingRobots`
gồm các session `CHARGING`; `queuedRobots` gồm các session `QUEUED`. Hai danh
sách này không chồng lấp: một robot chỉ có tối đa một charging session active.

```json
{
  "id": "b6cf8c78-3ba5-49f4-9a2d-93d0b435b6aa",
  "code": "F2-CHG-01",
  "name": "Trạm sạc thuốc F2",
  "floor": "F2",
  "floorName": "Tầng 2",
  "stationType": "STANDARD",
  "status": "ACTIVE",
  "capacity": 2,
  "usedPorts": 1,
  "freePorts": 1,
  "chargingRobots": [
    { "id": "...", "robotCode": "MED-01", "battery": 54,
      "startedAt": "2026-11-27T03:00:00Z" }
  ],
  "queuedRobots": [
    { "id": "...", "robotCode": "MED-02", "battery": 18,
      "queuedAt": "2026-11-27T03:05:00Z" }
  ]
}
```

- `usedPorts` bằng số session `CHARGING`; `freePorts = max(0, capacity - usedPorts)`.
  Session `QUEUED` không chiếm cổng và không làm giảm `freePorts`.
- `chargingRobots` sắp theo `startedAt` tăng dần; `queuedRobots` sắp theo
  `queuedAt` tăng dần (đầu danh sách là robot được chờ lâu nhất).
- `battery` là ảnh chụp pin hiện tại của robot khi API được gọi. Không suy diễn
  tiến độ sạc hoặc thời điểm robot vào/rời cổng khi chưa nhận sự kiện MQTT.
- `floor` là filter tuỳ chọn cho Supervisor/Admin. Operator luôn nhận dữ liệu
  thuộc floor trong token, kể cả khi gửi `?floor=` khác.

### Tạo vị trí sạc

`POST /locations` tạo `Location` và `ChargingStation` trong cùng transaction
khi `kind` là `CHARGER` hoặc `CLEAN_STATION`. Hai loại này bắt buộc có object
`chargingStation`; các loại vị trí khác không được gửi object này.

```json
{
  "code": "F2-CHG-05",
  "name": "Điểm sạc F2-05",
  "floor": "F2",
  "kind": "CHARGER",
  "mapNodeCode": "F2-CHG-05",
  "chargingStation": {
    "name": "Trạm sạc thuốc F2-05",
    "stationType": "STANDARD",
    "capacity": 2
  }
}
```

`capacity` là số nguyên tối thiểu 1. `stationType` phải là `STANDARD` với
`CHARGER` và `CLEAN` với `CLEAN_STATION`. Lỗi nghiệp vụ là
`CHARGING_STATION_REQUIRED`, `CHARGING_STATION_NOT_ALLOWED` hoặc
`CHARGING_STATION_TYPE_MISMATCH` (400). `PUT /locations/{code}` không cho đổi
sang hoặc từ hai loại vị trí sạc (`409 CHARGING_STATION_KIND_CHANGE_NOT_ALLOWED`);
capacity của station đã tồn tại chỉ đổi qua `PATCH /charging-stations/{code}`.

Nhóm bản đồ (map-versions, edges, maintenance) theo nhóm sự cố D, prototype v8 chưa có màn cho phần này.


## 4. Robot và loại robot

Màn SC-05 Robot (Admin), SC-14 Chi tiết robot, SC-13 Bản đồ trực tiếp. Vị trí và pin thay đổi liên tục nên frontend lấy ảnh chụp ban đầu bằng GET /robots, sau đó nhận cập nhật qua realtime (mục 12).


| Method | Endpoint | Vai trò | Mô tả |
| --- | --- | --- | --- |
| GET | /robot-types | Tất cả | 4 loại robot: số ngăn, kích thước và tải mỗi ngăn, tải trọng, tốc độ, loại trạm nhà |
| PUT | /robot-types/{type} | Admin | Sửa thông số; kiểm tra số ngăn × tải mỗi ngăn ≤ tải trọng |
| GET | /robots | Tất cả | Danh sách robot kèm trạng thái hiện tại: tầng, toạ độ, pin, status (FinalDB), isConnected, chuyến đang chạy, việc đang làm. Lọc floor, type, status, isConnected. Operator chỉ nhận robot tầng mình |
| GET | /robots/{id} | Tất cả | Chi tiết: trạng thái, từng ngăn (nhiệm vụ, cảm biến báo còn hàng hay trống), chuyến hiện tại, sự cố đang mở |
| GET | /robots/{id}/history | Tất cả | Chuyến, sự cố, lần sạc trong khoảng thời gian from, to |
| POST | /robots | Admin | Thêm robot: mã, loại, tầng, trạm nhà, ghi chú. Robot mới là INACTIVE, isConnected = false tới khi gửi trạng thái đầu tiên |
| PUT | /robots/{id} | Admin | Sửa trạm nhà, ghi chú. Trạm phải nằm trong phòng của loại robot: thuốc ở Phòng thuốc, vật tư ở Kho vật tư, rác ở Trạm rác (400 `ROBOTS_HOME_INVALID`) |
| DELETE | /robots/{id} | Admin | Ngừng dùng robot: rời đội và bản đồ, giữ lịch sử; từ chối nếu đang ON_TRIP |
| POST | /robots/{id}/restore | Admin | Dùng lại robot đã ngừng dùng. Robot thành INACTIVE, chờ gửi trạng thái đầu tiên như robot mới. 409 `ROBOTS_NOT_RETIRED`, `ROBOTS_FLOOR_DELETED`, `ROBOTS_HOME_MISSING` |
| POST | /robots/{id}/suspend | Operator, Admin | Tạm ngưng: robot làm nốt chuyến đang chạy rồi thành INACTIVE |
| POST | /robots/{id}/resume | Operator, Admin | INACTIVE → AVAILABLE |
| POST | /robots/{id}/charge | Operator | Gửi robot AVAILABLE về sạc |
| POST | /robots/{id}/maintenance | Operator | Đưa robot vào MAINTENANCE |
| POST | /robots/{id}/back-to-service | Operator | Bảo trì xong: MAINTENANCE hoặc ERROR → AVAILABLE |

#### Vòng đời robot (migration 015)

Schema hiện tại dùng chung `INACTIVE` cho robot mới, robot tạm ngưng và robot
đã ngừng hoạt động. Migration thêm ba cột vào `Robots` và giữ nguyên
enum `RobotState`.

- `AwaitingFirstConnection` đánh dấu robot mới. Chỉ telemetry hợp lệ báo
  `IDLE` mới đưa robot chờ kết nối sang `AVAILABLE`, với điều kiện robot
  không có yêu cầu tạm ngưng và chưa ngừng hoạt động.
- `SuspendRequestedAt` lưu yêu cầu tạm ngưng. Khi còn chuyến hoặc phiên sạc
  active, giữ trạng thái hiện tại cho đến khi công việc kết thúc hoặc bị hủy.
  Sau đó robot chuyển sang `INACTIVE` và giữ mốc này cho đến khi `resume`.
  `resume` chỉ dành cho robot đã tạm ngưng, đã kết nối và chưa ngừng hoạt động.
  Với chuyến được ghi `ABORTED` ngoài luồng hoàn tất chuyến, telemetry `IDLE`
  kế tiếp sẽ áp dụng yêu cầu tạm ngưng nếu robot đã hết việc.
- `DecommissionedAt` đánh dấu robot đã ngừng hoạt động. Robot vẫn có lịch sử
  và telemetry có thể cập nhật kết nối, nhưng không tự trở lại `AVAILABLE`.

Migration giữ nguyên trạng thái hiện có. Các dòng `INACTIVE` và
`MAINTENANCE` cũ cần đối chiếu nhật ký trước khi gán lại vòng đời. Thiếu bằng
chứng thì giữ nguyên trạng thái và không tự kích hoạt robot.

Các lệnh trên được backend chuyển thành tin MQTT rmms/v1/{robotId}/command gửi xuống robot.

`GET /robots` tự giới hạn Operator theo tầng được gán. Bộ lọc `floor` của
Operator không thay đổi phạm vi này. Khi đọc chi tiết, đọc lịch sử hoặc gọi thao
tác vận hành cho robot ngoài tầng, Operator nhận `403 FLOOR_FORBIDDEN`. Operator
thiếu tầng nhận `409 OPERATOR_FLOOR_NOT_CONFIGURED`.

`GET /robots/{id}/history` nhận `from`, `to` theo ISO 8601 và tính cả hai đầu
khoảng. `to` mặc định là thời điểm hiện tại và `from` mặc định là 7 ngày trước
`to`. Khoảng đảo ngược trả `400 ROBOTS_HISTORY_INVALID_DATE_RANGE`. Chuyến và
sự cố lọc theo `createdAt`. Phiên sạc lọc theo `startedAt` nếu có, nếu chưa có
thì theo `queuedAt`. Response trả riêng hai mốc này, với `startedAt: null` khi
robot chưa bắt đầu sạc. `durationMinutes` cần có cả mốc bắt đầu và kết thúc.


## 5. Danh mục hàng, loại nhiệm vụ, cấu hình

Màn SC-08 Danh mục hàng, SC-06 Loại nhiệm vụ & luật. Danh mục hàng còn dùng cho ô chọn món ở SC-10 và để sinh file mẫu Excel.


| Method | Endpoint | Vai trò | Mô tả |
| --- | --- | --- | --- |
| GET | /items | Tất cả | Danh mục hàng: mã, tên, loại việc, đơn vị, đóng gói, kg mỗi đơn vị, sức chứa tối đa mỗi ngăn (capPerSlot), giới hạn bởi gì. Lọc missionType, active |
| POST | /items | Admin | Thêm mặt hàng; kiểm tra capPerSlot × kg ≤ tải mỗi ngăn của loại robot |
| PUT | /items/{code} | Admin | Sửa mặt hàng; đơn đã tạo không bị chia lại |
| PATCH | /items/{code}/status | Admin | Ngừng hoặc bật lại một mặt hàng |
| GET | /mission-types | Tất cả | 5 loại nhiệm vụ: loại robot, theo lô hay theo lịch, loại điểm lấy, thời gian chờ khoa lấy hàng, đang bật không |
| PUT | /mission-types/{type} | Admin | Sửa thời gian chờ xác nhận, điểm lấy theo từng tầng |
| PATCH | /mission-types/{type}/status | Admin | Bật hoặc tắt một loại nhiệm vụ |
| GET | /config | Tất cả | Cấu hình luật: ngưỡng pin (20%), thời gian dừng ở điểm lấy (60 giây), thời gian mất heartbeat (5 giây), lịch chờ tối đa (15 phút), điểm ưu tiên theo mức, trọng số AI, β |
| PUT | /config | Admin | Sửa cấu hình luật |


## 6. Tạo nhiệm vụ và import Excel

Màn SC-10 Tạo nhiệm vụ. Import đi theo 2 bước: tải lên để kiểm tra (chưa tạo gì) rồi xác nhận (tạo nhiệm vụ từ các dòng hợp lệ). Việc chia ngăn ⌈SL / sức chứa⌉ làm ở backend.


| Method | Endpoint | Vai trò | Mô tả |
| --- | --- | --- | --- |
| POST | /requests/preview | Operator | Xem trước một đơn lẻ: khoa, mã hàng, số lượng → hợp lệ không, sẽ chia thành mấy ngăn, khối lượng hàng từng ngăn tính từ danh mục |
| POST | /requests | Operator | Tạo đơn lẻ. Trả mã yêu cầu YC-xxxx và các nhiệm vụ đã tạo (PENDING). Header `Idempotency-Key`: gửi lại đúng form đó thì trả đơn cũ, không tạo thêm. Mã khác mà cùng khoa, món, số lượng với đơn trong 2 phút qua → 409 `REQUEST_DUPLICATE`, gửi lại kèm `confirmDuplicate: true` nếu cần thêm thật. Không gửi header thì mỗi lần gọi là một đơn mới |
| GET | /requests/{requestCode} | Tất cả | Một yêu cầu và mọi nhiệm vụ tách từ nó |
| GET | /imports/template | Operator | Tải file mẫu .xlsx “RMMS-YC v3” sinh từ danh mục hiện tại (sheet YeuCau, DanhMuc, _RMMS) |
| POST | /imports | Operator | multipart/form-data, field file (.xlsx), tối đa 10 MiB. Đọc và kiểm tra từng dòng, lưu lô ở trạng thái DRAFT. File phải có sheet `YeuCau`, `DanhMuc`, `_RMMS`, metadata `maxRows = 600`, và 1–600 dòng có dữ liệu. Với Operator, dòng của khoa ở tầng khác bị loại, lý do “Operator tầng X nhập dòng này”. Mã yêu cầu được chuẩn hóa thành chữ hoa và dòng trùng trong file hoặc với mã đã có bị loại với `REQUEST_CODE_DUPLICATE`. Trả bảng dòng: hợp lệ không, lý do (C1, C3), cách chia ngăn; mẫu `RMMS-YC` cũ trả cảnh báo |
| GET | /imports/{importId} | Operator, Supervisor | Chi tiết một lô import |
| POST | /imports/{importId}/commit | Operator | Tạo nhiệm vụ từ các dòng hợp lệ; lô thành COMMITTED, ghi số dòng nhận, loại, số nhiệm vụ sinh ra. Có dòng giống hệt dòng đã nhập trước đó (cùng mã yêu cầu, khoa, món, số lượng; không có mã thì giống cả dòng trong 12 giờ qua; đơn đã huỷ hết thì không tính) mà không nói rõ: 409 IMPORT_DUPLICATE, chưa tạo gì. Gửi lại kèm {includeImported: false} để chỉ tạo dòng mới, true để tạo cả dòng đã nhập. Trả {id, status, fileName, accepted, skipped, rejected, tasks} |
| DELETE | /imports/{importId} | Operator | Bỏ lô đang DRAFT |
| GET | /imports | Operator, Supervisor | Lịch sử import; lọc date, status |
| GET | /hospital-files | Operator | Hộp thư file bệnh viện gửi xuống (tên file, người gửi, giờ, đã import chưa) |
| POST | /hospital-files/{fileId}/import | Operator | Import thẳng một file trong hộp thư; kết quả giống POST /imports |

Khi preview import hợp lệ, backend lưu snapshot cách chia ngăn, sức chứa, khối lượng, điểm lấy và deadline chuẩn trong draft. Commit dùng đúng snapshot này và trả `409 IMPORT_STALE` nếu cấu hình liên quan đã đổi; Operator phải preview lại thay vì tạo nhiệm vụ khác với kết quả đã xem. Backend khóa dòng draft trong transaction khi commit, nên chỉ một request có thể commit một import; request còn lại nhận `409 IMPORT_ALREADY_COMMITTED`. Mã yêu cầu trùng cũng trả `409 REQUEST_CODE_DUPLICATE`. `GET /imports` chỉ nhận `status=DRAFT|COMMITTED|DISCARDED`; trạng thái sai hoặc khoảng `from` lớn hơn `to` trả `400`. Xóa draft của Operator khác hoặc tầng khác trả `403 IMPORT_FORBIDDEN`, xóa lô đã commit trả `409 IMPORT_ALREADY_COMMITTED`, và xóa draft được tạo từ file bệnh viện sẽ bỏ liên kết file để có thể import lại.

### Contract tạo đơn lẻ

`POST /requests/preview` và `POST /requests` dùng cùng payload. `priority` là bắt buộc;
`deadline` và `note` là tuỳ chọn.

```json
{
  "department": "F2-ICU",
  "itemCode": "TH-NACL",
  "quantity": 20,
  "priority": "HIGH",
  "deadline": "10:30",
  "note": "Bổ sung cho tủ trực"
}
```

- `priority` chỉ nhận `NORMAL`, `HIGH` hoặc `URGENT`.
- `deadline` dùng giờ địa phương Việt Nam theo dạng `HH:mm`. Backend ghép giờ này với
  ngày vận hành hiện tại và lưu thành `DeadlineAt` cho mọi nhiệm vụ tách ra từ yêu cầu.
- `note` dài tối đa 1.000 ký tự và được lưu vào yêu cầu cùng các nhiệm vụ sinh ra.

Ví dụ kết quả POST /imports:


```text
{
  "importId": "NH-003",
  "fileName": "nhu-cau-dot-9h.xlsx",
  "templateVersion": "RMMS-YC v3",
  "status": "DRAFT",
  "totalRows": 10, "validRows": 6, "invalidRows": 4, "tasksToCreate": 11,
  "rows": [
    {"rowNo": 5, "requestCode": "YC-0104", "department": "F2-ICU", "itemCode": "TH-NACL",
     "quantity": 20, "priority": "NORMAL", "deadline": "11:00", "valid": true,
     "split": [8, 8, 4]},
    {"rowNo": 8, "department": "F2-CARD", "itemCode": "MAY-THO", "valid": false,
     "errorCode": "C3", "error": "Không có trong danh mục hàng robot chở"}
  ]
}
```


## 7. Nhiệm vụ, hàng chờ, lịch sử

Màn SC-12 Hàng chờ, SC-19 Lịch sử nhiệm vụ. Một nhiệm vụ = một ngăn = một món cho một khoa.


| Method | Endpoint | Vai trò | Mô tả |
| --- | --- | --- | --- |
| GET | /tasks/queue | Operator, Supervisor | Nhiệm vụ chờ phát lệnh (PENDING, RESCHEDULED) xếp theo điểm ưu tiên, kèm từng thành phần điểm (mức, hạn, chờ, giao lại), dự kiến trễ. Lọc floor, type |
| GET | /tasks | Tất cả | Tìm nhiệm vụ: lọc status (nhiều giá trị), floor, type, department, robotId, requestCode, importId, from, to, q. Dùng cho các tab Hàng chờ và Lịch sử |
| GET | /tasks/{id} | Tất cả | Chi tiết: món, số lượng, kg, khoa, ngăn, robot, chuyến, số lần thất bại, sự cố liên quan, người giao tay |
| GET | /tasks/{id}/timeline | Tất cả | Dòng thời gian: tạo, phát lệnh, lên robot, tới khoa, cảm biến báo trống, thất bại (lý do), giao lại, huỷ |
| PUT | /tasks/{id} | Operator | Sửa khi còn PENDING/RESCHEDULED: số lượng (≤ sức chứa ngăn), ưu tiên, hạn giao, ghi chú. Lỗi TASK_NOT_PENDING nếu đã phát lệnh (C4) |
| POST | /tasks/{id}/cancel | Operator | Huỷ kèm lý do. Chỉ khi PENDING/RESCHEDULED (C4), hoặc DELIVERY_FAILED và hàng đã về kho (A1) |
| POST | /tasks/{id}/redeliver | Operator | Giao lại đơn DELIVERY_FAILED đã về kho → RESCHEDULED. Trả cảnh báo nếu đã thất bại 2 lần |

Trường actions trong kết quả GET /tasks/{id} liệt kê thao tác được phép (EDIT, CANCEL, REDELIVER) để frontend bật/tắt nút, không phải tự suy từ trạng thái.

### Contract API đọc nhiệm vụ

`GET /tasks` trả phân trang `{ items, page, pageSize, total }`, mặc định `page=1`, `pageSize=20` (tối đa 100), sắp theo thời điểm tạo giảm dần. Hỗ trợ `status` (một hoặc nhiều giá trị phân cách bằng dấu phẩy), `floor`, `type`, `department`, `robotId`, `requestCode`, `importId`, `from`, `to`, `q`. `from` không được lớn hơn `to`; enum và giới hạn phân trang sai trả `400 TASKS_INVALID_QUERY`. Operator luôn bị giới hạn vào tầng trong token, kể cả khi truyền `floor` khác.

`GET /tasks/{id}` trả chi tiết nhiệm vụ, các alert liên quan và `actions` hiện được phép. Operator đọc nhiệm vụ của tầng khác nhận `403 FLOOR_FORBIDDEN`; không có nhiệm vụ nhận `404 TASK_NOT_FOUND`.

`GET /tasks/{id}/timeline` luôn có mốc `CREATED` từ thời điểm tạo nhiệm vụ, sau đó trả các chuyển trạng thái đã được ghi trong `MissionStatusHistory`. API không tự suy diễn các mốc robot lên hàng, đến khoa hoặc cảm biến báo trống khi hệ thống chưa ghi sự kiện đó.

`GET /tasks/queue` chỉ trả `PENDING` và `RESCHEDULED`. Mỗi dòng có `priorityPoints`, `deadlinePoints`, `waitPoints`, `redeliveryPoints`, `priorityScore`, `deadlineAt` và `isOverdue`. Điểm lấy từ cấu hình Queue hiện hành: hạn ≤30/60/120 phút lần lượt +25/+15/+5; chờ +1 mỗi chu kỳ cấu hình, tối đa theo cấu hình; `RESCHEDULED` cộng điểm giao lại theo cấu hình. Kết quả xếp tổng điểm giảm dần, rồi thời điểm tạo tăng dần. API chưa trả dự báo trễ vì cần thời gian dự kiến từ điều phối ở phần 8.

`PUT /tasks/{id}` chỉ sửa được nhiệm vụ `PENDING` hoặc `RESCHEDULED`. Gửi tối thiểu một trong `quantity`, `priority`, `deadline` (định dạng `HH:mm`) hoặc `note`; khi đổi số lượng, hệ thống kiểm tra món còn hoạt động, khối lượng đơn vị và sức chứa ngăn. `POST /tasks/{id}/cancel` yêu cầu `reason`; nhiệm vụ `DELIVERY_FAILED` chỉ được huỷ sau khi có nhật ký `MISSION_CARGO_RETURNED` cho đúng nhiệm vụ. `POST /tasks/{id}/redeliver` cũng yêu cầu nhật ký này trước khi chuyển sang `RESCHEDULED`.

Ba thao tác ghi khóa dòng nhiệm vụ trong transaction, ghi `MissionStatusHistory` cho các chuyển trạng thái và `ActivityLog` cho thao tác. Các lỗi nghiệp vụ trả lần lượt `TASK_NOT_PENDING`, `TASK_CARGO_NOT_RETURNED` hoặc `TASK_ITEM_CONFIGURATION_INVALID` với HTTP 409; không tìm thấy và sai tầng trả `TASK_NOT_FOUND` (404) và `FLOOR_FORBIDDEN` (403).

Luồng điều phối/sự cố phải ghi `MISSION_CARGO_RETURNED` sau khi kho xác nhận đã nhận lại hàng. Phiên bản hiện tại chưa có luồng điều phối hoặc xử lý sự cố để phát sinh sự kiện này; vì vậy tích hợp đó là điều kiện bắt buộc để giao lại nhiệm vụ thất bại hoạt động với dữ liệu thực tế.


## 8. Điều phối (kế hoạch) và chuyến

Màn SC-11 Điều phối, SC-17 Chuyến đang chạy, SC-22 Lịch sử điều phối. Tại mỗi thời điểm có tối đa một kế hoạch nháp (current). Thuật toán AI, thuật toán dự phòng và 4 luật ghép chuyến (BR-10, 11, 13, cùng tầng) chạy ở backend.


| Method | Endpoint | Vai trò | Mô tả |
| --- | --- | --- | --- |
| GET | /plans/current | Operator, Supervisor | Kế hoạch nháp của tầng (Operator: tầng mình; Supervisor: ?floor=): nguồn (AI hoặc FALLBACK), lý do lập, từng chuyến PLANNED (robot, điểm lấy, thứ tự điểm giao, giờ dự kiến, quãng đường), đơn phải chờ và lý do, đơn dự kiến trễ và vì sao, so sánh với cách xếp đơn giản, số lần chỉnh tay. 204 nếu chưa có |
| POST | /plans | Operator | Lập hoặc lập lại kế hoạch cho tầng của Operator từ hàng chờ (ghi đè nháp cũ). AI không phản hồi thì dùng thuật toán dự phòng (mỗi chuyến 1 đơn, lấy theo điểm ưu tiên từ cao xuống) và tạo cảnh báo AI_DOWN |
| PATCH | /plans/current/tasks/{taskId} | Operator | Chuyển đơn sang robot khác hoặc về chờ (robotId: null). Lỗi BR-11_SLOT_FULL, BR-10_PICKUP_MISMATCH, BR-13_WRONG_TYPE, FLOOR_FORBIDDEN. Trả kế hoạch đã tính lại |
| PATCH | /plans/current/tasks/{taskId}/priority | Operator | Đổi ưu tiên một đơn ngay trong kế hoạch; trả kế hoạch đã tính lại |
| DELETE | /plans/current/trips/{robotId} | Operator | Bỏ một chuyến PLANNED; các đơn của chuyến đó về chờ |
| DELETE | /plans/current | Operator | Bỏ kế hoạch |
| POST | /plans/current/release | Operator | Phát lệnh: kiểm tra lại robot (phải còn AVAILABLE, isConnected), chuyến PLANNED → DISPATCHED, robot → ON_TRIP, nhiệm vụ → ASSIGNED, tạo MQTT order trong outbox. Nếu có robot không còn sẵn sàng: 409 PLAN_STALE kèm kế hoạch mới đã lập lại |
| GET | /plans | Operator, Supervisor | Lịch sử các lần điều phối: giờ, người phát, tầng, nguồn, số chuyến, số đơn, số lần chỉnh tay, trễ dự kiến so với thực tế. Lọc floor, from, to |
| GET | /plans/{planId} | Operator, Supervisor | Chi tiết một lần điều phối đã phát |
| GET | /trips | Tất cả | Chuyến; lọc status (DISPATCHED và IN_PROGRESS cho SC-17; COMPLETED, ABORTED cho bảng chuyến đã kết thúc), kind (DELIVERY, REASSIGN, WASTE, CLEAN), robotId, floor, from, to |
| GET | /trips/{tripId} | Tất cả | Chi tiết chuyến: status, điểm dừng, điểm hiện tại, từng ngăn (nhiệm vụ, cảm biến báo còn hàng hay trống, lúc nào trống) |

Backend tự soạn kế hoạch khi một robot vừa rảnh mà còn đơn chờ đúng loại, rồi bắn sự kiện realtime plan.drafted để màn Điều phối hiện thông báo. Sau khi phát lệnh, chuyến chỉ đổi được qua API sự cố (BR-14).

Đang có bản nháp mà có đơn vào hàng chờ (tạo đơn lẻ, import, giao lại, trả về sau sự cố) thì backend soạn lại bản nháp cho có đơn đó, why ghi lý do. Bản nháp đã chỉnh tay (adjust > 0) thì giữ nguyên (BR-14); màn Điều phối so hàng chờ với bản nháp và nhắc Operator lập lại. Chưa có bản nháp thì không tự soạn.

`GET /plans/current` trả `204` khi tầng không có kế hoạch `DRAFT`. Operator luôn bị giới hạn ở tầng trong token; Supervisor và Admin phải truyền `floor` để truy vấn một kế hoạch nháp xác định, nếu không API trả `400 PLANS_INVALID_QUERY`. Các API đọc plan và trip trả `403 FLOOR_FORBIDDEN` khi Operator truy cập bản ghi của tầng khác.

Ở giai đoạn fallback đầu tiên, `POST /plans` tạo bản nháp nguồn `FALLBACK`, dùng đúng điểm của `GET /tasks/queue` và mỗi robot chỉ nhận một nhiệm vụ. Bản nháp cũ của tầng được chuyển `DISCARDED` trong cùng giao dịch; nhiệm vụ không đổi trạng thái hay gắn `TripId` cho đến khi phát lệnh. Khi chưa có bản đồ công bố, thiếu điểm lấy/giao hoặc không có robot đúng loại đang `AVAILABLE` và kết nối, nhiệm vụ vẫn được ghi `WAITING` cùng lý do tương ứng.

Các API ghi lên bản nháp (`PATCH`, `DELETE`) bắt buộc gửi header `If-Match` bằng `Version` số nguyên nhận từ API đọc. Thành công tăng `Version` và `ManualEditCount`; phiên bản cũ trả `409 PLAN_VERSION_CONFLICT`. Chuyển nhiệm vụ sang robot kiểm tra cùng tầng, robot `AVAILABLE`/kết nối, đúng loại, còn ngăn và cùng điểm lấy; các lỗi tương ứng là `FLOOR_FORBIDDEN`, `BR-13_WRONG_TYPE`, `BR-11_SLOT_FULL`, `BR-10_PICKUP_MISMATCH`. Xóa chuyến chỉ đưa các nhiệm vụ của chuyến về `WAITING`; xóa kế hoạch chuyển nháp sang `DISCARDED` để giữ lịch sử.

`POST /plans/current/release` cũng bắt buộc `If-Match`. Backend khóa lại từng robot và kiểm tra trạng thái, kết nối và pin tối thiểu 20%, rồi tạo `Trip`/`TripStop`, chuyển nhiệm vụ sang `ASSIGNED` có lịch sử trạng thái, robot sang `ON_TRIP`, kế hoạch sang `RELEASED` và một lệnh outbox `PENDING` cho mỗi chuyến trong cùng transaction. Snapshot lệnh dùng topic `rmms/v1/{robotCode}/order`, `orderId` là `TripCode`, và giữ nguyên điểm dừng/ngăn tại thời điểm phát hành. Khi dữ liệu robot hoặc nhiệm vụ đã thay đổi, API trả `409 PLAN_STALE` và không ghi dở dang.

Worker MQTT lấy từng lệnh bằng khóa `FOR UPDATE SKIP LOCKED`, gửi QoS 1 rồi chuyển lệnh sang `SENT`. Lỗi gửi được thử lại với thời gian chờ tăng dần; sau số lần `Mqtt:MaxAttempts`, lệnh thành `FAILED`; lệnh làm robot đổi việc thì mở sự cố `FAULT`, lệnh khác chỉ ghi activity log. Mất broker thì không lấy lệnh nào ra gửi và không đếm lần (`mqtt-webots-contract.md` mục 5). Trạng thái `SENT` chỉ khẳng định broker đã nhận publish; robot phải xử lý lặp an toàn theo `orderId` (`TripCode`) vì QoS 1 có thể gửi trùng khi có lỗi mạng.

`GET /trips` và `GET /trips/{id}` trả thêm `dispatch` cho lệnh `DISPATCH_TRIP` của chuyến: `status`, `attemptCount`, `nextAttemptAt`, `sentAt`, `updatedAt`. `dispatch` là `null` nếu chuyến chưa phát hành hoặc chưa có dữ liệu outbox. API không trả MQTT topic, payload, thông tin khóa worker hoặc lỗi kỹ thuật thô.

Trip Execution Service nội bộ nhận các sự kiện chuẩn hóa `Started`, `Arrived`, `PickupCompleted`, `CompartmentEmpty`, `StopCompleted`, `Completed`. Service khóa chuyến, kiểm tra robot/điểm dừng/nhiệm vụ khớp nhau và ghi toàn bộ thay đổi trong một transaction: chuyến `DISPATCHED → IN_PROGRESS → COMPLETED`, nhiệm vụ `ASSIGNED → IN_PROGRESS → COMPLETED`, trạng thái/mốc thời gian điểm dừng, lịch sử nhiệm vụ và robot về `AVAILABLE`. MQTT subscriber sẽ chuyển các tin robot thành những sự kiện này khi môi trường broker/Webots sẵn sàng.

Sự kiện execution có thứ tự theo `seq`: chỉ đến điểm sau khi các điểm trước đã `DONE`; `COMPARTMENT_EMPTY` chỉ hợp lệ khi điểm giao đúng nhiệm vụ đang `ARRIVED`; không thể rời điểm lấy khi còn nhiệm vụ `ASSIGNED` hay rời điểm giao khi còn nhiệm vụ chưa `COMPLETED`. Bản tin lặp của bước đã hoàn tất được chấp nhận nhưng không ghi thêm lịch sử; bản tin sai thứ tự bị từ chối mà không đổi dữ liệu.

`GET /trips/{id}` trả `currentStop` là điểm dừng chưa `DONE` đầu tiên, hoặc `null` khi chuyến đã xong. Mỗi nhiệm vụ trả thêm `compartmentStatus` suy ra từ trạng thái (`WAITING_FOR_PICKUP`, `ONBOARD`, `EMPTY`) cùng `pickedUpAt` và `completedAt`; các giá trị này không thay thế dữ liệu cảm biến thô.

Trong giai đoạn schema 008–009, `GET /trips` hỗ trợ lọc `status`, `robotId`, `floor`, `from`, `to`; lọc `kind` sẽ được bổ sung khi loại chuyến được lưu bền vững trong một migration riêng.


## 9. Cảnh báo và sự cố

Màn SC-16 Cảnh báo & sự cố. Backend phát hiện sự cố từ tin MQTT hoặc từ bộ đếm giờ (hết giờ chờ, mất heartbeat), tính đề xuất, và tự xử lý các trường hợp không cần người (B1 có robot thay, B3 robot tự vượt, A2, A1 quá 2 phút không phản hồi). Frontend chỉ cần một API hành động cho mọi nút.


| Method | Endpoint | Vai trò | Mô tả |
| --- | --- | --- | --- |
| GET | /incidents | Operator, Supervisor | Danh sách; lọc status (OPEN, RESOLVED), category (ROBOT, MISSION, SYSTEM), type, robotId, from, to |
| GET | /incidents/{id} | Operator, Supervisor | Chi tiết: loại, mức độ, robot, chuyến, hàng đang ở đâu (cargo: ONBOARD, PICKUP, ROUTE, NONE), nhiệm vụ bị ảnh hưởng, giai đoạn (SELF, DECIDE, HUMAN, DONE), đề xuất, danh sách hành động được phép kèm nhãn, mã tình huống tài liệu (A1, B5 → B2…) và trạng thái tài liệu, dòng thời gian |
| POST | /incidents/{id}/actions | Operator | Thực hiện một hành động (bảng dưới). Sai giai đoạn hoặc không được phép: 409 ACTION_NOT_ALLOWED |
| GET | /incidents/stats | Operator, Supervisor | Đang mở, đã xử lý (do Operator / tự động), thời gian xử lý trung bình, số nhiệm vụ giao tay. Lọc from, to |

Nội dung gửi lên POST /incidents/{id}/actions:


| action | Dùng cho | Trường thêm | Kết quả |
| --- | --- | --- | --- |
| ACCEPT | Mọi sự cố có đề xuất | — | Làm đúng đề xuất của hệ thống |
| GO_ON | A1 | reason (mặc định “Người nhận vắng”) | Robot đi tiếp, nhiệm vụ còn hàng DELIVERY_FAILED |
| WAIT_MORE | A1, A5 | — | A1: chờ thêm 2 phút. A5: kho có thêm 60 giây |
| GO_PARTIAL | A5 | — | Đi với phần đã có, đơn thiếu RESCHEDULED |
| HUMAN | A4, B1, B2, chuyến định kỳ | assignee (tên người đi) | Sự cố sang giai đoạn HUMAN |
| HUMAN_DONE | Sau HUMAN | after: MAINTENANCE hoặc CHARGE (không cần cho A4) | Nhiệm vụ COMPLETED_BY_HUMAN, đóng sự cố |
| REASSIGN | B1, chuyến định kỳ | targetRobotId (tuỳ chọn) | Giao cả chuyến cho robot cùng loại |
| REQUEUE | B1 | — | Nhiệm vụ về hàng chờ ưu tiên cao (RESCHEDULED) |
| RESUME | B3 (robot tự xử lý không được), B4 | — | Đường đã thông, robot giữ nguyên hàng và chạy tiếp chuyến. Robot mất kết nối: 409 ROBOTS_OFFLINE, sự cố vẫn mở |
| WAIT_CONN | B5 | — | Chờ robot kết nối lại; kết nối lại thì tự đóng |
| AS_FAULT | B4, B5, B6 | `cargo`, `received` khi `decision.cargoCheck` khác null | Coi như robot hỏng, tính lại đề xuất theo B1/B2. Robot mất mạng thì phải trả lời hàng đang ở đâu (`incident-contract.md`) |
| BROKER_UP | E4 | — | Xác nhận broker chạy lại, kết nối lại các robot |
| MAINTENANCE, CHARGE | Robot rảnh báo lỗi | — | Gửi robot đi bảo trì hoặc về sạc |
| NOTIFY | B6 15%, E1, E3 | note (tuỳ chọn) | Ghi nhận, đóng cảnh báo |

Ví dụ: POST /incidents/SC-014/actions với {"action":"HUMAN","assignee":"Phạm Văn Khoa"}, giao xong gọi tiếp {"action":"HUMAN_DONE","after":"MAINTENANCE"}.


## 10. Lịch định kỳ và sạc

Màn SC-15 Lịch định kỳ, SC-18 Trạm sạc. Tới giờ, backend tự tạo chuyến gom rác hoặc lau hành lang cho robot đúng loại; robot bận quá 15 phút thì tạo cảnh báo SCHEDULE_LATE (E1).


| Method | Endpoint | Vai trò | Mô tả |
| --- | --- | --- | --- |
| GET | /schedules | Operator, Supervisor | Danh sách lịch: loại việc, tầng, giờ, lặp lại, đang bật, lần chạy gần nhất và kết quả, lần chạy kế tiếp |
| POST | /schedules | Operator | Tạo lịch: missionType (WASTE_COLLECTION, CORRIDOR_CLEANING), floor, time, recurrence |
| PUT | /schedules/{id} | Operator | Sửa lịch |
| PATCH | /schedules/{id}/status | Operator | Bật hoặc tắt lịch |
| POST | /schedules/{id}/run | Operator | Chạy ngay một lượt, không chờ tới giờ |
| DELETE | /schedules/{id} | Operator | Xoá lịch |
| GET | /charging-sessions | Tất cả | Lịch sử sạc: robot, trạm, giờ vào, giờ ra, pin đầu và cuối, thời gian chờ cổng. Lọc robotId, station, from, to |

Trạng thái trạm sạc hiện tại nằm ở GET /charging-stations (mục 3). Robot tự về sạc khi pin dưới 20% là việc của backend, không cần API.


## 11. Tổng quan, báo cáo, nhật ký

Màn SC-20 Tổng quan, SC-21 Báo cáo vận hành, SC-23 Hiệu suất robot, SC-07 Nhật ký. Các số tổng hợp tính ở backend, frontend chỉ vẽ.


| Method | Endpoint | Vai trò | Mô tả |
| --- | --- | --- | --- |
| GET | /dashboard/overview | Supervisor | Hôm nay: số robot theo trạng thái (đang làm, sạc, rảnh, bảo trì, lỗi), nhiệm vụ theo trạng thái, tỉ lệ đúng hạn, hàng chờ, sự cố đang mở |
| GET | /reports/operations | Supervisor | Báo cáo vận hành theo from, to, floor, groupBy (hour, day): số nhiệm vụ theo loại và kết quả, tỉ lệ đúng hạn, thời gian giao trung bình, giao không thành công theo lý do, giao tay |
| GET | /reports/operations/export | Supervisor | Xuất báo cáo ra file, format = xlsx hoặc csv |
| GET | /reports/robot-performance | Supervisor | Theo từng robot: số chuyến, số đơn, quãng đường, tỉ lệ thời gian làm việc / sạc / rảnh / lỗi, số sự cố, số lần sạc |
| GET | /logs | Supervisor, Admin | Nhật ký hoạt động: thời gian, người (hoặc Hệ thống), hành động, nội dung. Lọc actor, action, from, to, q |
| GET | /logs/export | Supervisor, Admin | Xuất nhật ký ra csv |
| GET | /events | Tất cả | Sự kiện vận hành gần nhất cho khung “Diễn biến” trên bản đồ; since để lấy phần bị lỡ khi mất kết nối realtime |


## 12. Realtime cho frontend và cầu nối MQTT

Frontend không nói chuyện trực tiếp với MQTT. Backend nghe MQTT từ robot, cập nhật dữ liệu, rồi đẩy thay đổi xuống trình duyệt qua SignalR (WebSocket của .NET).


### SignalR hub /hubs/ops

Kết nối kèm access token. Sau khi kết nối, client gọi JoinFloor(floorCode) để chỉ nhận sự kiện của tầng đang xem; Operator chỉ được vào tầng của mình, Supervisor và Admin vào tầng nào cũng được. Sự kiện hệ thống (AI_DOWN, BROKER_DOWN) gửi cho mọi người.


| Sự kiện server gửi | Khi nào | Dữ liệu | Màn dùng |
| --- | --- | --- | --- |
| robot.updated | Mỗi lần robot gửi state (khoảng 1 giây), đổi trạng thái, đổi kết nối | id, floor, x, y, battery, status, isConnected, tripId, điểm đang tới | SC-13, SC-14, SC-17, SC-18 |
| task.updated | Nhiệm vụ đổi trạng thái | id, status, robotId, slot, reason | SC-12, SC-17, SC-19 |
| trip.updated | Tới hoặc rời điểm dừng, ngăn được lấy, chuyến kết thúc | tripId, idx, stops, slots | SC-17, SC-13 |
| incident.created / incident.updated | Có cảnh báo mới hoặc sự cố đổi giai đoạn | bản tóm tắt sự cố | SC-16, thông báo góc màn hình |
| plan.drafted | Backend tự soạn kế hoạch (robot vừa rảnh) | planId, lý do | SC-11 |
| queue.changed | Thêm, sửa, huỷ nhiệm vụ chờ | số đơn chờ theo tầng | SC-12, menu đếm số |
| import.received | File mới vào hộp thư bệnh viện | fileId, tên file | SC-10 |
| event.logged | Sự kiện vận hành mới | thời gian, loại, nội dung | Khung diễn biến SC-13 |

Thêm một sự kiện chỉ gửi cho Admin: passwordReset.requested (mã yêu cầu, username, thời điểm), để menu Người dùng & vai trò hiện số yêu cầu chờ và màn SC-02 tự cập nhật.

`trip.updated` dùng payload `{ tripId, idx, stops, slots }`. `idx` là `Seq` (bắt đầu từ 1)
của điểm dừng đầu tiên chưa `DONE`, hoặc `null` khi chuyến đã hoàn tất. Mỗi phần tử
`stops` gồm `{ seq, action, status }`; mỗi phần tử `slots` gồm `{ missionId, slot, status }`.
Backend chỉ phát sự kiện sau khi thay đổi chuyến đã commit; yêu cầu lặp lại không đổi dữ
liệu sẽ không phát lại event.


### Cầu nối MQTT (nội bộ backend)


| Topic | Backend làm gì |
| --- | --- |
| Nghe rmms/v1/+/state | Cập nhật vị trí, pin, heartbeat. Xử lý sự kiện ARRIVED (bắt đầu đếm giờ chờ), COMPARTMENT_EMPTY (nhiệm vụ COMPLETED, hoặc WRONG_SLOT nếu sai khoa), BUTTON_PRESSED, STOP_COMPLETED |
| Nghe rmms/v1/+/alert | Tạo sự cố, tính đề xuất, tự xử lý nếu được |
| Gửi rmms/v1/{id}/order | Khi phát lệnh, giao lại chuyến (REASSIGN), chạy lịch, thêm điểm RETURN |
| Gửi rmms/v1/{id}/command | CLOSE_AND_CONTINUE, dừng, tiếp tục, về sạc, bảo trì |
| Theo dõi kết nối broker | Mất broker thì tạo một sự cố BROKER_DOWN (E4), không tạo hàng loạt B5 |

Bộ đếm giờ chạy nền (BackgroundService) cần có: hết giờ chờ ở khoa (A1), 15 giây tự đi (A2), 2 phút chờ Operator (A1), hết giờ xếp hàng (A5), heartbeat 5 giây (B5), giờ lịch định kỳ và 15 phút chờ (E1), điểm chờ tăng dần trong hàng chờ.


### Endpoint chỉ dùng khi demo

Khung “Giả lập tình huống” của prototype không có trong hệ thống thật: sự cố đến từ Webots. Nếu nhóm muốn giữ khung này để demo, thêm POST /dev/scenarios với { "code": "B2", "robotId": "MED-01" }, chỉ bật ở môi trường Development; backend gửi lệnh tạo tình huống sang controller Webots.


## 13. Màn hình gọi API nào, và thứ tự nên làm


| Màn | API khi mở màn | API khi bấm nút | Realtime |
| --- | --- | --- | --- |
| Đăng nhập, đặt mật khẩu lần đầu, đổi mật khẩu, quên mật khẩu, đăng xuất, menu | — | POST /auth/login, GET /auth/me, POST /auth/change-password, POST /auth/forgot-password, POST /auth/logout | — |
| SC-13 Bản đồ trực tiếp | GET /floors/{f}/map, GET /robots?floor=, GET /events | — | robot.updated, trip.updated, event.logged |
| SC-14 Chi tiết robot | GET /robots/{id}, GET /robots/{id}/history | suspend, resume, charge, maintenance, back-to-service | robot.updated |
| SC-10 Tạo nhiệm vụ | GET /items, GET /locations?kind=DEPT, GET /hospital-files, GET /imports | POST /requests/preview, POST /requests, GET /imports/template, POST /imports, POST /imports/{id}/commit, DELETE /imports/{id} | import.received |
| SC-12 Hàng chờ | GET /tasks/queue, GET /tasks?status=DELIVERY_FAILED | PUT /tasks/{id}, POST /tasks/{id}/cancel, POST /tasks/{id}/redeliver | queue.changed, task.updated |
| SC-11 Điều phối | GET /plans/current | POST /plans, PATCH .../tasks/{id}, PATCH .../priority, DELETE .../trips/{robotId}, DELETE /plans/current, POST /plans/current/release | plan.drafted, robot.updated |
| SC-17 Chuyến đang chạy | GET /trips?status=DISPATCHED,IN_PROGRESS | — | trip.updated, task.updated |
| SC-16 Cảnh báo & sự cố | GET /incidents, GET /incidents/{id}, GET /incidents/stats | POST /incidents/{id}/actions | incident.created, incident.updated |
| SC-15 Lịch định kỳ | GET /schedules | POST, PUT, status, run, DELETE lịch | — |
| SC-19 Lịch sử nhiệm vụ | GET /tasks, GET /tasks/{id}/timeline | — | — |
| SC-18 Trạm sạc | GET /charging-stations, GET /charging-sessions | PATCH /charging-stations/{code} (Admin) | robot.updated |
| SC-20 Tổng quan | GET /dashboard/overview | — | robot.updated, incident.created |
| SC-21 Báo cáo vận hành | GET /reports/operations | GET /reports/operations/export | — |
| SC-22 Lịch sử điều phối | GET /plans, GET /plans/{id} | — | — |
| SC-23 Hiệu suất robot | GET /reports/robot-performance | — | — |
| SC-07 Nhật ký | GET /logs | GET /logs/export | — |
| SC-02 Người dùng | GET /users | POST, PUT, status, reset-password; GET /password-reset-requests và reject | — |
| SC-03, SC-04 Tầng, vị trí | GET /floors, GET /floors/{f}/map, GET /locations | API nhóm 3 | — |
| SC-05 Robot | GET /robot-types, GET /robots | API nhóm 4 | robot.updated |
| SC-06, SC-08 Luật, danh mục | GET /mission-types, GET /config, GET /items | API nhóm 5 | — |


### Thứ tự nên làm

Làm theo thứ tự dưới để mỗi bước có thể demo được ngay.


- Xác thực, người dùng, menu theo vai trò (nhóm 2).
- Dữ liệu nền và seed: tầng, vị trí, loại robot, danh mục hàng, loại nhiệm vụ, cấu hình (nhóm 3, 5; chỉ cần các API GET trước).
- Robot + cầu nối MQTT + SignalR robot.updated: bản đồ trực tiếp thấy robot Webots chạy.
- Tạo nhiệm vụ, import Excel, hàng chờ (nhóm 6, 7).
- Lập kế hoạch, phát lệnh, chuyến (nhóm 8): bắt đầu bằng thuật toán dự phòng vì đơn giản, thêm AI sau.
- Giao hàng bằng cảm biến và các bộ đếm giờ A1, A2; dòng thời gian nhiệm vụ.
- Cảnh báo và sự cố (nhóm 9), bắt đầu từ A1, B1, B2 rồi tới các loại còn lại.
- Lịch định kỳ và sạc (nhóm 10).
- Tổng quan, báo cáo, nhật ký, các API ghi của Admin (nhóm 11 và phần còn lại của 3, 4, 5).
