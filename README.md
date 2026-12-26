# Đề tài 03 — Hệ thống đặt vé sự kiện phân tán (`EventTicketSystem`)

Hệ thống đặt vé sự kiện bất đồng bộ hoàn chỉnh xây dựng trên **`.NET 10`**, **`ASP.NET Core Minimal API`**, **`EF Core + PostgreSQL 16`**, và **`RabbitMQ 3` (`RabbitMQ.Client 7.x`)**, áp dụng đầy đủ các pattern phân tán thực tế và giao diện Web SaaS chuyên nghiệp.

> 📖 **Tài liệu kiến trúc chi tiết (C4 Model & 4 Sequence Diagrams):** Xem tại [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md).

---

## 1. Kiến trúc & Các Pattern Phân tán đã tích hợp

- **Correlation ID xuyên service (`X-Correlation-Id`):** `CorrelationIdMiddleware` tạo/tiếp nhận `X-Correlation-Id`, gắn vào response header, mở `ILogger.BeginScope`, truyền qua AMQP `BasicProperties.CorrelationId` tới `BookingWorker`.
- **RabbitMQ Retry Backoff + Dead-Letter Queue (DLQ):**
  - Queue chính `booking-requests` gắn `x-dead-letter-exchange: booking-dlx` trỏ về `booking-requests.dlq`.
  - Lỗi JSON/payload hỏng -> `BasicNack(requeue: false)` đẩy thẳng vào DLQ.
  - Lỗi hệ thống tạm thời -> thử lại tối đa `MaxRetryCount = 3` với backoff `1s`, `2s`, `3s` qua header `x-retry-count`; vượt ngưỡng sẽ đẩy vào `booking-requests.dlq`.
- **Distributed Idempotency (`Idempotency-Key`):** Cột `IdempotencyKey` (unique filtered index) trên bảng `Bookings` chống tạo trùng đơn và chống trừ vé hai lần khi client retry.
- **Chống Overbooking tuyệt đối:** `BookingWorker` dùng Transaction + khóa dòng `SELECT ... FOR UPDATE` + câu lệnh SQL nguyên tử `UPDATE "Events" SET "AvailableTickets" = "AvailableTickets" - @qty WHERE "Id" = @eventId AND "AvailableTickets" >= @qty` kèm DB Check Constraint `AvailableTickets >= 0`.
- **Competing Consumers (`ProcessedByWorker`):** Hỗ trợ chạy nhiều `BookingWorker` song song (`run-multi-worker.bat`), lưu định danh Worker xử lý từng đơn để theo dõi trên Admin Dashboard.

### Cấu trúc thư mục

- `EventTicketSystem.sln`: Solution `.NET 10` gồm 3 project.
- `src/Contracts`: Domain models (`EventItem`, `Booking`), `TicketDbContext`, DTOs, `RabbitMqOptions`, `WorkerOptions`, `RabbitMqTopology`.
- `src/TicketApi`: ASP.NET Core Minimal API, `CorrelationIdMiddleware`, `RabbitMqPublisher`, Swagger UI và giao diện tĩnh trong `wwwroot/` (`index.html`, `admin.html`, `js/common.js`).
- `src/BookingWorker`: Worker Service tiêu thụ `booking-requests` với manual Ack/Nack, retry backoff, DLQ và worker identity.
- `docs/ARCHITECTURE.md`: Sơ đồ C4 Container và 4 Sequence Diagrams (Mermaid).
- `test-concurrency.ps1`: Script kiểm thử bắn đồng thời 15 request vào sự kiện 3 vé để kiểm chứng không overbooking.
- `run.bat` & `run-multi-worker.bat`: Script khởi chạy nhanh hệ thống và chế độ đa Worker.

---

## 2. Danh sách Port & Địa chỉ truy cập

| Thành phần | Port / URL | Ghi chú |
|---|---|---|
| **Customer Portal (TicketFlow)** | http://localhost:5258 | Đặt vé, Idempotency test, Vé điện tử QR, Demo Logs |
| **Admin Portal (SaaS Dashboard)** | http://localhost:5258/admin.html | KPI, Chart.js, CRUD sự kiện (`+5 vé`), Đơn đặt vé, Export CSV, Health |
| **Swagger / OpenAPI UI** | http://localhost:5258/swagger | Tài liệu & kiểm thử API trực tiếp |
| **Health Check Endpoint** | http://localhost:5258/health | Kiểm tra kết nối thực tới PostgreSQL & RabbitMQ |
| **PostgreSQL 16** | `5432` | DB: `ticketdb`, User: `postgres`, Pass: `password123` |
| **RabbitMQ AMQP** | `5672` | Queue: `booking-requests`, DLX: `booking-dlx`, DLQ: `booking-requests.dlq` |
| **RabbitMQ Management UI** | http://localhost:15672 | Tài khoản: `guest` / `guest` |

> Toàn bộ connection string, thông số RabbitMQ (`QueueName`, `DeadLetterExchange`, `DeadLetterQueue`, `MaxRetryCount`) và `Worker:InstanceName` được cấu hình qua `appsettings.json` hoặc biến môi trường, không hardcode trong mã nguồn.

---

## 3. Lưu ý QUAN TRỌNG: Làm mới DB & RabbitMQ khi nâng cấp từ volume cũ

Do bản nâng cấp bổ sung thêm các cột mới trong bảng `Bookings` (`IdempotencyKey`, `CorrelationId`, `ProcessedByWorker`) và khai báo tham số Dead-Letter Exchange (`x-dead-letter-exchange`) trên queue `booking-requests`, nếu trước đó bạn đã chạy phiên bản cũ và còn lưu Docker volume cũ, hãy làm mới volume trước khi khởi động:

```powershell
docker compose -f docker-compose.dev.yml down -v
docker compose -f docker-compose.dev.yml up -d
```

---

## 4. Hướng dẫn khởi chạy & kiểm thử

### Cách 1: Chạy nhanh một chạm (Windows)

Đứng tại thư mục `EventTicketSystem` (đảm bảo đã mở Docker Desktop):

```bat
run.bat
```

File `run.bat` sẽ tự động bật Docker Compose (`postgres:16`, `rabbitmq:3-management`), build solution, mở cửa sổ `TicketApi` (`:5258`), mở `BookingWorker`, và mở trình duyệt tới `http://localhost:5258`.

### Cách 2: Chạy thủ công từng bước

```powershell
# 1. Khởi động hạ tầng (nếu cần reset volume cũ, dùng down -v trước)
docker compose -f docker-compose.dev.yml up -d
docker compose -f docker-compose.dev.yml ps

# 2. Terminal 1: Chạy TicketApi
dotnet run --project src/TicketApi

# 3. Terminal 2: Chạy BookingWorker
dotnet run --project src/BookingWorker
```

### Cách 3: Demo Competing Consumers (2+ Worker song song)

```bat
run-multi-worker.bat
```

Mở đồng thời `Worker-1` và `Worker-2` cùng tiêu thụ queue `booking-requests`. Quan sát cột **Worker xử lý (`ProcessedByWorker`)** và biểu đồ phân tải tại `http://localhost:5258/admin.html`.

### Kiểm thử đồng thời chống Overbooking (`test-concurrency.ps1`)

```powershell
.\test-concurrency.ps1
```

Script sẽ:
1. Kiểm tra `GET /health` trước khi chạy.
2. Tạo 1 sự kiện test có `TotalTickets = 3`.
3. Bắn đồng thời **15 request `POST /bookings`** (mỗi request 1 vé).
4. Chờ 4 giây và in bảng tổng kết khẳng định đúng **3 `Confirmed`**, **12 `Rejected`**, `AvailableTickets = 0` (không bao giờ `< 0` và `Confirmed + AvailableTickets == TotalTickets`).

---

## 5. Danh sách API chính

- **Sự kiện:**
  - `GET /events` — Danh sách sự kiện và số vé còn lại.
  - `GET /events/{id}` — Chi tiết một sự kiện.
  - `POST /events` — Tạo sự kiện mới (`201 Created`).
  - `PUT /events/{id}` — Cập nhật thông tin hoặc cộng/điều chỉnh số vé (`AddTickets`, `TotalTickets`, `AvailableTickets`).
- **Đặt vé:**
  - `POST /bookings` — Tiếp nhận đơn đặt vé (hỗ trợ `Idempotency-Key` & `X-Correlation-Id`), lưu `Pending`, gửi RabbitMQ, trả `202 Accepted`.
  - `GET /bookings?status=Pending|Confirmed|Rejected` — Toàn bộ đơn đặt vé (mới nhất trước, kèm `EventName`, `ProcessedByWorker`, `CorrelationId`).
  - `GET /bookings/{id}` — Chi tiết & trạng thái một đơn đặt vé.
  - `GET /users/{userId}/bookings` — Lịch sử đặt vé của người dùng.
- **Giám sát:**
  - `GET /health` — Kiểm tra kết nối thực tế tới PostgreSQL và RabbitMQ (`200 Healthy` / `503 Unhealthy`).
