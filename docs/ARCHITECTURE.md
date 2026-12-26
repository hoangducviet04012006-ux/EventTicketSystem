# Kiến trúc hệ thống EventTicketSystem (C4 Model & Sequence Diagrams)

Tài liệu mô tả kiến trúc phân tán của **Đề tài 03 — Hệ thống đặt vé sự kiện phân tán** (`EventTicketSystem`) trên nền tảng `.NET 10`, `ASP.NET Core Minimal API`, `PostgreSQL 16` và `RabbitMQ 3`.

---

## 1. C4 Container Diagram

Sơ đồ container thể hiện các thành phần chạy độc lập, giao thức kết nối, hàng đợi chính, Dead-Letter Exchange/Queue và mô hình **Competing Consumers** với nhiều `BookingWorker`:

```mermaid
flowchart TB
    Customer["Người dùng / Khách hàng\n(Trình duyệt Web: index.html)"]
    Admin["Quản trị viên\n(SaaS Dashboard: admin.html)"]

    subgraph Platform["EventTicketSystem - Hệ thống Đặt vé Sự kiện Phân tán"]
        TicketApi["TicketApi\n(Container: .NET 10 Minimal API - Port 5258)\nCorrelationIdMiddleware, Idempotency-Key,\nEvent/Booking/Health APIs, Swagger, Static UI"]

        subgraph Broker["RabbitMQ 3 Management Broker (Port 5672 / 15672)"]
            MainQueue["Queue: booking-requests\n(durable: true,\nx-dead-letter-exchange: booking-dlx)"]
            DLX["Direct Exchange: booking-dlx\n(durable: true)"]
            DLQ["Dead-Letter Queue: booking-requests.dlq\n(durable: true)"]
        end

        Worker1["BookingWorker #1\n(Container: .NET 10 Worker Service)\nprefetchCount=1, Manual Ack, Retry Backoff"]
        Worker2["BookingWorker #2..N\n(Competing Consumers)\nProcessedByWorker = InstanceName@Host"]

        Postgres[("PostgreSQL 16 - ticketdb\n(Container: Database - Port 5432)\nBảng Events & Bookings,\nFOR UPDATE, Unique IdempotencyKey")]
    end

    Customer -->|"HTTPS/HTTP REST JSON\n(X-Correlation-Id, Idempotency-Key)"| TicketApi
    Admin -->|"HTTPS/HTTP REST JSON\n(/events, /bookings, /health)"| TicketApi

    TicketApi -->|"EF Core / Npgsql (TCP 5432)\nLưu Pending & kiểm tra IdempotencyKey"| Postgres
    TicketApi -->|"AMQP 0-9-1 (TCP 5672)\nBasicPublish persistent + CorrelationId"| MainQueue

    MainQueue -->|"Competing Consumers\nBasicDeliver (Manual Ack)"| Worker1
    MainQueue -->|"Competing Consumers\nBasicDeliver (Manual Ack)"| Worker2

    MainQueue -.->|"BasicNack(requeue: false)\nJSON hỏng / vượt MaxRetryCount"| DLX
    DLX -->|"Routing Key: booking-requests.dlq"| DLQ

    Worker1 -->|"DB Transaction + FOR UPDATE\n+ Atomic UPDATE Events"| Postgres
    Worker2 -->|"DB Transaction + FOR UPDATE\n+ Atomic UPDATE Events"| Postgres
```

---

## 2. Sequence Diagrams (4 luồng nghiệp vụ cốt lõi)

### 2.1. Đặt vé thành công (`Pending` -> `Confirmed` kèm `CorrelationId`)

```mermaid
sequenceDiagram
    autonumber
    actor User as Khách hàng (Browser)
    participant API as TicketApi + CorrelationIdMiddleware
    participant DB as PostgreSQL 16
    participant MQ as RabbitMQ (booking-requests)
    participant Worker as BookingWorker

    User->>API: POST /bookings (EventId, UserId, Qty, Idempotency-Key, X-Correlation-Id?)
    API->>API: Đọc hoặc sinh CorrelationId (Guid), mở Log Scope
    API->>DB: Kiểm tra IdempotencyKey & Event tồn tại
    API->>DB: INSERT Bookings (Status = Pending, CorrelationId, IdempotencyKey)
    DB-->>API: Saved OK
    API->>MQ: BasicPublishAsync(BookingRequestedMessage, BasicProperties.CorrelationId)
    MQ-->>API: Published
    API-->>User: 202 Accepted (BookingId, Status=Pending, Header X-Correlation-Id)

    MQ->>Worker: BasicDeliver (Payload + CorrelationId)
    Worker->>Worker: Mở ILogger.BeginScope(CorrelationId, BookingId, WorkerId)
    Worker->>DB: BEGIN TRANSACTION + SELECT ... FOR UPDATE
    Worker->>DB: UPDATE Events SET AvailableTickets = AvailableTickets - Qty WHERE AvailableTickets >= Qty
    DB-->>Worker: 1 row affected
    Worker->>DB: UPDATE Bookings SET Status=Confirmed, ProcessedByWorker=WorkerId + COMMIT
    Worker->>MQ: BasicAckAsync(DeliveryTag)

    loop Polling mỗi 1 giây
        User->>API: GET /bookings/{BookingId}
        API->>DB: SELECT BookingDto
        API-->>User: 200 OK (Status=Confirmed, ProcessedByWorker)
    end
```

### 2.2. Hết vé / Không đủ vé (`Pending` -> `Rejected`)

```mermaid
sequenceDiagram
    autonumber
    actor User as Khách hàng
    participant API as TicketApi
    participant DB as PostgreSQL 16
    participant MQ as RabbitMQ (booking-requests)
    participant Worker as BookingWorker

    User->>API: POST /bookings (EventId=3, Qty=1)
    API->>DB: INSERT Bookings (Status=Pending)
    API->>MQ: Publish BookingRequestedMessage
    API-->>User: 202 Accepted (Status=Pending)

    MQ->>Worker: BasicDeliver
    Worker->>DB: BEGIN TRANSACTION + SELECT ... FROM Bookings WHERE Id=... FOR UPDATE
    Worker->>DB: UPDATE Events SET AvailableTickets = AvailableTickets - 1 WHERE Id=3 AND AvailableTickets >= 1
    DB-->>Worker: 0 rows affected (AvailableTickets = 0)
    Worker->>DB: UPDATE Bookings SET Status=Rejected, Note="Không đủ số lượng vé", ProcessedByWorker=WorkerId
    Worker->>DB: COMMIT
    Worker->>MQ: BasicAckAsync

    User->>API: GET /bookings/{BookingId}
    API-->>User: 200 OK (Status=Rejected, Note="Không đủ số lượng vé")
```

### 2.3. Gửi trùng request với cùng `Idempotency-Key`

```mermaid
sequenceDiagram
    autonumber
    actor Client as Client (Retry / Double Click)
    participant API as TicketApi
    participant DB as PostgreSQL 16
    participant MQ as RabbitMQ

    Client->>API: POST /bookings (Idempotency-Key: "key-abc-123")
    API->>DB: SELECT * FROM Bookings WHERE IdempotencyKey = 'key-abc-123'
    DB-->>API: Không có (null)
    API->>DB: INSERT Bookings (Id=B1, Status=Pending, IdempotencyKey='key-abc-123')
    API->>MQ: Publish BookingRequestedMessage(B1)
    API-->>Client: 202 Accepted (BookingId=B1, IsDuplicate=false)

    Note over Client,API: Client bị timeout hoặc bấm gửi lại đúng Idempotency-Key

    Client->>API: POST /bookings (Idempotency-Key: "key-abc-123")
    API->>DB: SELECT * FROM Bookings WHERE IdempotencyKey = 'key-abc-123'
    DB-->>API: Tìm thấy Booking B1 (Status=Confirmed/Pending)
    Note over API,MQ: Không tạo Booking mới, không publish lại lên RabbitMQ
    API-->>Client: 202 Accepted (BookingId=B1, Status=hiện tại, IsDuplicate=true)
```

### 2.4. Lỗi tạm thời -> Retry (`1s`, `2s`, `3s`) -> Dead-Letter Queue (`booking-requests.dlq`)

```mermaid
sequenceDiagram
    autonumber
    participant MQ as RabbitMQ (booking-requests)
    participant Worker as BookingWorker (MaxRetryCount=3)
    participant DB as PostgreSQL 16
    participant DLX as booking-dlx
    participant DLQ as booking-requests.dlq

    MQ->>Worker: Deliver message (x-retry-count = 0)
    Worker->>DB: Mở DB Transaction
    DB--xWorker: Lỗi tạm thời (Mất kết nối PostgreSQL / Timeout)
    Worker->>Worker: retryCount (0) < MaxRetryCount (3) -> chờ 1s
    Worker->>MQ: BasicPublish (x-retry-count = 1)
    Worker->>MQ: BasicAck message cũ

    MQ->>Worker: Deliver message (x-retry-count = 1)
    Worker->>DB: Thử xử lý lại
    DB--xWorker: Vẫn lỗi DB -> chờ 2s
    Worker->>MQ: BasicPublish (x-retry-count = 2) + BasicAck cũ

    MQ->>Worker: Deliver message (x-retry-count = 2)
    Worker->>DB: Thử xử lý lại
    DB--xWorker: Vẫn lỗi DB -> chờ 3s
    Worker->>MQ: BasicPublish (x-retry-count = 3) + BasicAck cũ

    MQ->>Worker: Deliver message (x-retry-count = 3)
    Worker->>DB: Thử xử lý lần cuối
    DB--xWorker: Vẫn lỗi DB -> retryCount (3) >= MaxRetryCount (3)
    Worker->>Worker: LogCritical cảnh báo nghiêm trọng
    Worker->>MQ: BasicNackAsync(requeue: false)
    MQ->>DLX: Dead-letter message (routing-key: booking-requests.dlq)
    DLX->>DLQ: Lưu trữ message lỗi để Admin kiểm tra / xử lý lại

    Note over MQ,DLQ: Nếu payload JSON hỏng ngay từ đầu -> BasicNack(requeue: false) vào thẳng DLQ không retry
```

---

## 3. Bảng tổng hợp các Pattern Phân tán đã áp dụng

| Pattern Phân tán | Thành phần cài đặt | Mục đích & Giá trị thực tế |
|---|---|---|
| **Asynchronous Request-Reply (202 + Polling)** | `TicketApi` (`POST /bookings`) + `wwwroot/index.html` | Giải phóng API nhanh chóng dưới tải cao, không giữ kết nối chờ DB lock. |
| **Correlation ID & Log Scope** | `CorrelationIdMiddleware`, `RabbitMqPublisher`, `BookingWorker` | Truy vết đầu-cuối một đơn đặt vé từ HTTP Request -> AMQP Message -> Worker -> PostgreSQL. |
| **Distributed Idempotency Key** | Header `Idempotency-Key` + Unique Filtered Index trên `Bookings` | Đảm bảo client gửi lại request do mất mạng hoặc bấm đúp không bao giờ tạo 2 đơn hoặc trừ vé 2 lần. |
| **Pessimistic Row Lock + Atomic Conditional Update** | `BookingWorker` (`FOR UPDATE` + `UPDATE Events ... WHERE AvailableTickets >= qty`) + DB Check Constraint | Chống race condition & overbooking tuyệt đối ngay cả khi 15+ request đánh vào cùng lúc. |
| **Competing Consumers** | Nhiều instance `BookingWorker` (`prefetchCount = 1`) + `ProcessedByWorker` | Chia tải ngang (horizontal scaling) trên cùng queue `booking-requests`, theo dõi rõ Worker xử lý. |
| **Retry with Backoff** | `BookingWorker` đọc/tăng header `x-retry-count` (`1s`, `2s`, `3s`) | Tự phục hồi khi gặp lỗi tạm thời (DB khởi động chậm, network blip) mà không làm mất message. |
| **Dead-Letter Exchange & Queue (DLX/DLQ)** | `RabbitMqTopology` (`booking-dlx` -> `booking-requests.dlq`) + `BasicNack(requeue: false)` | Cách ly poison messages (JSON lỗi hoặc vượt quá `MaxRetryCount`) khỏi hàng đợi chính, tránh kẹt consumer. |
| **Real Dependency Health Check** | `GET /health` (`CanConnectAsync` + `IRabbitMqPublisher.CheckHealthAsync`) | Giám sát tình trạng thực tế của PostgreSQL 16 và RabbitMQ 3, hiển thị realtime trên Navbar & Admin Portal. |

