# Đề tài 03 — Hệ thống đặt vé sự kiện phân tán (Tuần 6)

Mã nguồn hoàn thiện đến hết phạm vi **Tuần 6** (chuẩn bị báo cáo tiến độ **Tuần 7**) cho môn **Phát triển ứng dụng phân tán**.

## 1. Kiến trúc hệ thống

```text
Client (Swagger / requests.http)
   │
   ▼  POST /bookings (202 Accepted, Status = Pending)
TicketApi (ASP.NET Core Minimal API, .NET 10)
   ├──► PostgreSQL 16 (lưu Booking với trạng thái Pending)
   └──► RabbitMQ (queue: booking-requests, durable: true, persistent)
             │
             ▼  Manual Ack/Nack (autoAck: false)
        BookingWorker (.NET 10 Worker Service)
             │
             ▼  DB Transaction + Atomic UPDATE
        PostgreSQL 16 (trừ AvailableTickets, cập nhật Confirmed / Rejected)
```

### Cấu trúc thư mục
- `EventTicketSystem.sln`: Solution .NET 10 chứa 3 project.
- `src/Contracts`: Thư viện dùng chung (`Models.cs`, `TicketDbContext.cs`, `BookingStatus`, DTOs, `RabbitMqOptions`).
- `src/TicketApi`: ASP.NET Core Minimal API, Swagger/OpenAPI, tự động tạo bảng (`EnsureCreated`) + seed 3 sự kiện mẫu và publish message lên RabbitMQ.
- `src/BookingWorker`: Worker Service tiêu thụ message từ queue `booking-requests`, kiểm tra idempotency, trừ vé nguyên tử trong DB transaction, cập nhật `Confirmed` / `Rejected` và dùng manual `BasicAck` / `BasicNack`.
- `docker-compose.dev.yml`: Khởi chạy hạ tầng `postgres:16` và `rabbitmq:3-management`.
- `requests.http`: Bộ request mẫu test đầy đủ 5 API và các kịch bản biên.

## 2. Danh sách Port & Thông tin kết nối

| Thành phần | Port | Ghi chú |
|---|---|---|
| PostgreSQL 16 | `5432` | DB: `ticketdb`, User: `postgres`, Pass: `password123` |
| RabbitMQ AMQP | `5672` | User: `guest`, Pass: `guest`, Queue: `booking-requests` |
| RabbitMQ Management UI | `15672` | http://localhost:15672 (`guest` / `guest`) |
| TicketApi (HTTP) | `5258` | Swagger UI: http://localhost:5258/swagger |
| TicketApi (HTTPS) | `7135` | Profile `https` trong `launchSettings.json` |

> Toàn bộ connection string và cấu hình RabbitMQ được đọc từ `appsettings.json` hoặc biến môi trường (ví dụ `ConnectionStrings__DefaultConnection`, `RabbitMq__HostName`, `RabbitMq__QueueName`), không hardcode trong code C#.

## 3. Hướng dẫn chạy từng bước

Đứng tại thư mục `EventTicketSystem`:

### Bước 1: Khởi động PostgreSQL và RabbitMQ bằng Docker Compose
```powershell
docker compose -f docker-compose.dev.yml up -d
docker compose -f docker-compose.dev.yml ps
```
Đợi cả 2 container `event-ticket-postgres` và `event-ticket-rabbitmq` chuyển sang trạng thái `healthy`.

### Bước 2: Chạy `TicketApi`
Mở Terminal 1:
```powershell
dotnet run --project src/TicketApi
```
Khi khởi động thành công:
- `TicketApi` tự động tạo 2 bảng `"Events"` và `"Bookings"` (nếu chưa có) và seed 3 sự kiện mẫu:
  - Sự kiện `1`: `AvailableTickets = 10` (test đặt thành công)
  - Sự kiện `2`: `AvailableTickets = 5` (test đặt vượt số lượng vé)
  - Sự kiện `3`: `AvailableTickets = 0` (test trường hợp hết vé)
- Mở Swagger UI tại: `http://localhost:5258/swagger`
- Mở RabbitMQ Management UI tại: `http://localhost:15672` (`guest` / `guest`)

### Bước 3: Chạy `BookingWorker`
Mở Terminal 2:
```powershell
dotnet run --project src/BookingWorker
```
Terminal sẽ hiển thị log kết nối tới RabbitMQ thành công và bắt đầu lắng nghe queue `booking-requests`.

## 4. Kiểm thử 5 API

Bạn có thể test trực tiếp bằng **Swagger UI** (`http://localhost:5258/swagger`) hoặc file **`requests.http`** (VS Code REST Client / Visual Studio / Rider):
1. `GET /events` — Xem danh sách sự kiện và số vé còn lại.
2. `GET /events/{id}` — Xem chi tiết 1 sự kiện (`404` nếu không tồn tại).
3. `POST /bookings` — Tạo đơn đặt vé (`202 Accepted` kèm `{ bookingId, status: "Pending", message }`).
4. `GET /bookings/{id}` — Tra cứu trạng thái đơn (`Pending` -> `Confirmed` hoặc `Rejected`).
5. `GET /users/{userId}/bookings` — Xem danh sách lịch sử đặt vé của người dùng (kèm tên sự kiện).

## 5. Kịch bản demo dừng / bật lại Worker (kiểm chứng hàng đợi RabbitMQ)

1. Đảm bảo `postgres`, `rabbitmq` và `TicketApi` đang chạy, sau đó **dừng `BookingWorker`** bằng `Ctrl + C` ở Terminal 2.
2. Gửi request `POST /bookings` (ví dụ `eventId = 1`, `userId = "demo-user"`, `quantity = 2`).
   - API vẫn phản hồi nhanh `202 Accepted` với `status = "Pending"`.
3. Gọi `GET /bookings/{bookingId}` -> Trạng thái vẫn là `Pending` vì chưa có Worker xử lý.
4. Mở **RabbitMQ Management UI** (`http://localhost:15672`) -> tab **Queues and Streams** -> chọn queue `booking-requests`:
   - Quan sát thấy **Ready = 1** (message JSON đang nằm chờ an toàn trong hàng đợi bền vững `durable: true`).
5. **Khởi động lại `BookingWorker`**:
   ```powershell
   dotnet run --project src/BookingWorker
   ```
6. Quan sát Terminal 2: Worker tự động nhận message đang chờ, mở transaction trừ vé nguyên tử trên PostgreSQL, cập nhật đơn sang `Confirmed` và gửi `BasicAck`.
7. Kiểm tra lại trên RabbitMQ UI (`Ready = 0`), gọi `GET /bookings/{bookingId}` (thấy `status: "Confirmed"`, `note: "Đặt vé thành công"`) và `GET /events/1` (thấy `availableTickets` đã giảm đi 2).

