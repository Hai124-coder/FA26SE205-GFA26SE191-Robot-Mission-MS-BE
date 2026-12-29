# RMMS — Hợp đồng tương thích Frontend hiện tại

**Trạng thái:** Baseline để tích hợp Backend với `Frontend/RMMS-FE`; chưa sửa Frontend.

## 1. Mục đích và nguồn chuẩn

Frontend hiện chạy mock trong trình duyệt. Khi `VITE_USE_MOCK=false`, Backend phải đáp ứng đúng hợp đồng đang được frontend sử dụng, bao gồm đường dẫn, request, response, mã lỗi và các trường phục vụ hiển thị.

Thứ tự ưu tiên khi có mâu thuẫn:

1. `Frontend/RMMS-FE/src/features/**/*Service.js` — request thực tế.
2. `Frontend/RMMS-FE/src/mocks/server/handlers/*.js` — hành vi, lỗi và response mock.
3. `Frontend/RMMS-FE/src/mocks/server/dto.js` và JSX — tên/kiểu trường frontend đọc.
4. Các contract/domain DTO hiện có ở Backend — dùng lại nghiệp vụ, không được làm thay đổi hợp đồng FE.

Các DTO compatibility thuộc `RobotMissionMS.Api` (ví dụ `Contracts/Frontend*`) và mapper tại API boundary. Không đưa các trường UI-only như `statusLabel`, `stateTone`, `color` vào entity hoặc Business DTO dùng nội bộ.

## 2. Quy ước chung đã chốt

| Chủ đề | Hợp đồng cần giữ cho FE |
| --- | --- |
| Base URL | `/api/v1`; `apiClient` đã thêm base URL này. |
| JSON | camelCase. |
| Xác thực | `Authorization: Bearer <accessToken>` sau login. |
| Roles | `OPERATOR`, `SUPERVISOR`, `ADMIN`; Backend là nơi áp quyền và scope tầng. |
| Scope floor | Operator chỉ đọc/ghi dữ liệu tầng trong claim. Query `floor` khác không được mở rộng phạm vi. |
| Lỗi | RFC ProblemDetails với `type` là code nghiệp vụ FE hiển thị/điều hướng được. |
| Danh sách | Không áp dụng một envelope duy nhất. Giữ đúng schema mock mỗi endpoint; nhiều màn đang cần `{ items: [...] }` mà không dùng phân trang. |
| Thời gian | Các màn kiểu A hiện đọc nhiều thời điểm ở dạng `HH:mm` (`deadline`, `time`, `back`, `eta`). Compatibility DTO phải trả đúng dạng này. Thời điểm để hiển thị thuộc ngày khác thì là `dd/MM HH:mm`. `deadline` luôn là `HH:mm` vì ô nhập giờ đọc nó; câu để hiển thị nằm ở `deadlineText` (`08:00 sáng mai`, `30/12 08:00`). Business/internal API vẫn có thể giữ ISO 8601. |
| IDs public | Payload compatibility trả và nhận stable ID mà FE đang dùng (mã robot/nhiệm vụ/chuyến như `MED-01`, `MIS-1042`). Mapper/API tự resolve sang GUID nội bộ. Không trộn GUID và code trong cùng trường `id`. |
| Thao tác ghi | Nếu mock trả `{ task, changed }`, `{ user, changed }`, `{ batch }`, `{ messages }`, Backend compatibility phải trả cùng shape. |
| No content | `GET /plans/current` không có nháp: `204`, được `apiClient` chuyển thành `null`. |

## 3. Nhóm 1 — Auth và session (P0)

| Request FE | Request/response mà FE yêu cầu | Hiện trạng Backend | Việc Backend phải làm |
| --- | --- | --- | --- |
| `POST /auth/login` | body `{ username, password }`; response `{ accessToken, refreshToken, mustChangePassword, firstLoginReason?, user }` | Có endpoint và token thật; response chưa dùng `FrontendAuthContracts`. | Map `user` thành `{ id, username, fullName, role, floor, floorName }`; thêm `firstLoginReason: NEW|RESET|null`. Lỗi phải gồm `INVALID_CREDENTIALS`, `ACCOUNT_LOCKED`. |
| `GET /auth/password-rules` | public; `{ rules: string[] }` | Chưa có action (có contract class). | Expose endpoint, dùng cùng rule với validation đổi mật khẩu. |
| `GET /auth/me` | `{ user, mustChangePassword, passwordRules, pendingResetRequests }` | Có endpoint nhưng trả user phẳng, thiếu rules/count theo FE. | Trả `FrontendAuthMeResponse` đúng shape. |
| `POST /auth/change-password` | `{ currentPassword, newPassword }`; response session tương tự login | Có endpoint nhưng response business DTO. | Map response compatibility, bao gồm `user`; giữ các lỗi `WRONG_CURRENT_PASSWORD`, `WEAK_PASSWORD`, `PASSWORD_SAME_AS_OLD`. |
| `POST /auth/forgot-password` | `{ username, note? }`; luôn thành công/202 với payload FE không phụ thuộc cụ thể | Có. | Giữ anti-enumeration và trả `{ accepted: true }` hoặc response có thể dùng được tương đương. |
| `POST /auth/logout` | FE không gửi body; coi mọi kết quả thành logout thành công | Backend hiện yêu cầu `RefreshTokenRequest`. | Cho phép body rỗng và thu hồi theo token/optional refresh token; trả `{ ok: true }` hoặc 204. |
| `POST /auth/refresh` | Chưa được FE gọi hiện tại | Có. | Không là blocker; giữ cho lần nâng cấp session sau. |

Acceptance: đăng nhập, refresh trang, first-password, đổi password, forgot-password và logout đều chạy khi mock tắt.

## 4. Nhóm 2 — User management (P0)

`GET /users?role=` phải trả:

```json
{
  "items": [{
    "id": "operator1", "username": "operator1", "fullName": "...",
    "role": "OPERATOR", "floor": "F2", "floorName": "Tầng 2",
    "active": true, "mustChangePassword": false,
    "hasOpenResetRequest": false, "lastLogin": "09:30 hôm nay",
    "fixed": false, "isMe": false, "protectedReason": ""
  }],
  "counts": [{ "role": "OPERATOR", "active": 1, "total": 1, "locked": 0 }],
  "total": 1,
  "permissions": [{ "role": "OPERATOR", "items": ["..."] }]
}
```

| Request FE | Compatibility response/action | Hiện trạng/gap |
| --- | --- | --- |
| `GET /users?role=` | Schema ở trên | Endpoint có nhưng business list DTO thiếu counts, permissions và UI protection fields. |
| `POST /users` | `{ user, tempPassword }` | Có; map output và giữ `ADMIN_FIXED`, `USERNAME_TAKEN`. |
| `PUT /users/:id` | `{ user, changed }` | Có; cần code-ID adapter và mapper. |
| `PATCH /users/:id/status` | `{ user }` | Có; cần mapper. |
| `DELETE /users/:id` | `{ ok: true }` | Backend thiếu action compatibility. Thực hiện soft delete/disable theo policy data retention. |
| `POST /users/:id/reset-password` | `{ user, tempPassword }` | Có nhưng FE không gửi body. Map shape. |
| `GET /password-reset-requests` | `{ items: [{ id, userId, fullName, role, floorName, note, requestedAt, status }] }` | Có endpoint, cần mapper/time formatting. |
| `POST /password-reset-requests/:id/reject` | `{ ok: true }` | Có; normalize shape. |

## 5. Nhóm 3 — Live map và catalogue read-only (P0)

| Request FE | Response FE cần | Hiện trạng/gap |
| --- | --- | --- |
| `GET /floors` | `{ items: [{ code, name, shortName, description }] }` | Endpoint có; adapter needed nếu paged/current DTO khác. |
| `GET /floors/:code/map` | `{ floor, viewBox: [1000,440], corridorY, locations }` | Endpoint có nhưng domain map nodes/edges khác visual map mock. Cần compatibility projection. |
| `GET /locations?floor=&kind=` | `{ items: [{ code, name, floor, floorName, kind, kindName, x, y, room, ports }] }` | Endpoint có; mapper adds labels/map fields. |
| `GET /items` | `{ items, maxPerRow }`; mỗi item có `code,name,missionType,unit,pack,kg,capPerSlot,limitedBy,fullSlotKg,slotLoadPct` | Endpoint có; map names/calculated fields. |
| `GET /mission-types` | `{ items: [{ code,name,mode,robotType,enabled,confirmTimeout,description }] }` | Endpoint có; mapper required. |
| `GET /robot-types` | `{ items: [{ code,name,color,slots,slotKg,slotSize,payload,payloadUnit,speed,description }] }` | Endpoint có; add presentation color/nullable slot fields. |
| `GET /config` | config plus `priorities` | Endpoint có; map names and derived priority labels. |
| `GET /robots?floor=` | `{ robots, humans }`; robot requires mock `robotDto` schema including position, state labels, activity, route, await and incident | Endpoint có but incompatible: current DTO uses GUID `id`, `robotCode`, `state`, `currentX/currentY`. Highest-risk mapper. |
| `GET /events` | `{ items: [{ id,time,kind,text }] }` | Missing. Project activity logs/events to this endpoint. |
| `GET/PATCH /dev/state` | `{ frozen,speed,aiDown,simulateNoShow }` | Missing. Development-only compatibility endpoint; production returns 404/disabled. |

## 6. Nhóm 4 — Request, import và queue (P1)

> Đã làm ở giai đoạn 5, phiên 5b: các dòng dưới đây khớp mock. Kết quả và phần còn lệch: `capstone-project/docs/06-hien-trang-tich-hop.md` mục 3.7.

| Request FE | Response FE cần | Hiện trạng/gap |
| --- | --- | --- |
| `POST /requests/preview` | validation row: `valid,error,parts[]`, item/location/type fields | Endpoint có; compare/mapping must follow mock `rowDto`. |
| `POST /requests` | `{ requestCode, tasks: taskDto[] }` | Endpoint có; map create result. |
| `GET /requests/:code` | `{ requestCode, tasks: taskDto[] }` | Endpoint có; map response. |
| `GET /imports/template` | XLSX Blob | Có. Verify headers/sheets `YeuCau`, `DanhMuc`, `_RMMS`. |
| `POST /imports` | multipart `file`; draft `{ id,status,fileName,warning,rows,summary }` | Có; map draft fields. |
| `GET /imports`, `GET /imports/:id` | history `{ items }`; draft shape above | Có; mapper and stable public draft ID. |
| `POST /imports/:id/commit` | optional body `{ includeImported }`; `{ id,status,fileName,accepted,skipped,rejected,tasks }`; rows imported before and no answer => 409 `IMPORT_DUPLICATE` | Có; map result. |
| `DELETE /imports/:id` | `{ ok: true }` | Có; normalize response. |
| `POST /imports/sample` | Draft response | Missing; Development-only sample endpoint. |
| `GET /hospital-files` | `{ items: [{ id,fileName,from,receivedAt,rows,imported }] }` | Có; map fields. Operator chỉ thấy file có dòng giao cho tầng của mình. |
| `POST /hospital-files/:id/import` | Draft response | Có; map fields. |
| `GET /tasks/queue?filter=` | `{ filter,filters,items: taskDto[],stats,pendingCount }` | Endpoint exists but accepts domain `floor/type`, returns a different queue DTO. Implement `filter` adapter and presentation DTO. |
| `GET /tasks/:id` | `taskDto` | Endpoint exists but uses GUID and a different DTO. |
| `PUT /tasks/:id` | `{ task: taskDto, changed }` | Endpoint exists but response incompatible. |
| `POST /tasks/:id/cancel`, `/redeliver` | `{ task: taskDto }` | Endpoints exist but response incompatible. |

`taskDto` is the common compatibility type. Required fields include `id`, `requestCode`, `part`, `parts`, `type`, `typeName`, item fields, `department`, `departmentName`, `floor`, `priority`, `deadline`, `deadlineText`, `late`, `waitedSeconds`, `score`, `status`, `statusLabel`, `statusTone`, `robotId`, `slot`, `failReason`, `failCount`, `onboard`, `actions`.

## 7. Nhóm 5 — Dispatch và trips (P1)

| Request FE | Response FE cần | Hiện trạng/gap |
| --- | --- | --- |
| `GET /plans/current` | `null` (204) or `planDto` | Endpoint has 204 behavior but current detail DTO differs greatly. |
| `POST /plans` | `planDto` | Endpoint exists; map. |
| `PATCH /plans/current/tasks/:taskId` | body `{ robotId: code|null }`; returns `planDto` | Exists but currently GUID-based/domain DTO. Adapter resolves code. |
| `PATCH /plans/current/tasks/:taskId/priority` | `{ priority }`; returns `planDto` | Exists; map. |
| `DELETE /plans/current/trips/:robotId` | returns `planDto` | Exists; adapter resolves code. |
| `DELETE /plans/current` | `{ ok: true }` | Exists; normalize shape. |
| `POST /plans/current/release` | `{ batch: { id,time,by,source,adjust,trips,tasks,late,baseLate,duration,baseDuration,distance,baseDistance,result } }`; stale => 409 `PLAN_STALE` with `plan` extension | Exists; response/error adapter required. |
| `GET /plans` | `{ items: batchDto[] }` | Exists but paged/domain shape differs. |
| `GET /trips` | `{ active: tripDto[], finished: [], lowBattery }` | Exists but Backend returns paged domain trips, not this operation screen DTO. |

`planDto` needs the UI aggregates used by `PlanView`: `tasksCount`, `lateCount`, `baseLateCount`, `late`, `baseLate`, `distance`, `baseDistance`, `finish`, `baseFinish`, `duration`, `baseDuration` (seconds), `stopSeconds`, `trips`, `waiting`, `lateRows`, `busy`.

## 8. Nhóm 6 — Incidents và developer scenarios (P1)

| Request FE | Response FE cần | Hiện trạng/gap |
| --- | --- | --- |
| `GET /incidents?filter=` | mock list schema with `items` and UI status/progress fields | Endpoint exists but currently paged Incident DTO and different query model. |
| `GET /incidents/:id` | detail including `allowedActions`, missions, timeline and UI presentation fields | Exists; compatibility mapper needed. |
| `POST /incidents/:id/actions` | body `{ action, assignee?, after?, robotId? }`; response may include `messages` | Exists; preserve `ACTION_NOT_ALLOWED` and map UI response/messages. |
| `GET /dev/scenarios?code=` | scenario picker schema (`groups`, `ready`, `forward`, `hint`, `docRows`) | Missing; Development-only endpoint. |
| `POST /dev/scenarios` | `{ code, robotId? }` -> `{ incidentId, messages }` | Missing; Development-only integration/fixture endpoint. |

## 9. Realtime: not a blocker for REST compatibility

Backend already publishes SignalR events at `/hubs/ops` (`robot.updated`, `task.updated`, `queue.changed`, `trip.updated`, `incident.*`, `event.logged`). Current FE only connects to its mock bus; production SignalR remains TODO in `realtimeClient.js`.

Because this project phase does not modify Frontend, each screen must render correctly using its initial REST snapshot. Backend should continue publishing SignalR events for future enablement, but no REST endpoint may rely on FE having SignalR support.

## 10. Implementation order and gates

1. **P0 auth + user compatibility.** Implemented in the API compatibility layer; Gate: all login/password/logout paths work against Backend with mock disabled.
2. **P0 live/catalogue compatibility.** Implemented for the listed GET endpoints; Gate: Live Map loads actual floor, map, robots and events without JSX `undefined` errors. Route geometry, room rectangles, charging-port counts, active-trip routes and human markers require corresponding telemetry/map data before they can match the mock's visual richness.
3. **P1 request/import/queue.** Compatibility responses and public mission-code routing are implemented. Gate remaining: exercise create request, import draft/commit and task commands against the configured database.
4. **P1 dispatch/trips/incidents.** Implemented compatibility projections for the current FE screens, including public mission/robot-code routing and server-side fallback for the FE's absent `If-Match` header. Gate remaining: exercise draft/reassign/release and incident actions against the configured database through HTTP.
5. **Development fixtures.** Add `dev/state`, `dev/scenarios`, `imports/sample` only behind Development environment checks.
6. **Type-B screens / realtime client.** Separate later work; not a prerequisite for type-A compatibility.

For every endpoint implementation, add an API integration test asserting the exact compatibility response shape and at least one error code. Test through HTTP, not only through the Business service.

## 11. Explicit non-goals of this phase

- No change to `Frontend/RMMS-FE` source, mock, JSX, Redux or `VITE_USE_MOCK` default.
- No schema migration or automatic EF migration.
- No replacement of Business/domain DTOs solely to satisfy presentation requirements.
- No production exposure of `/dev/*` fixture endpoints.
