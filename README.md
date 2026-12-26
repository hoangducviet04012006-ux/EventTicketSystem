# TicketFlow — Nền tảng đặt vé sự kiện trực tuyến (`EventTicketSystem`)

Hệ thống đặt vé sự kiện phân tán thương mại xây dựng trên **`.NET 10`**, **`ASP.NET Core Minimal API`**, **`EF Core + PostgreSQL 16`**, **`RabbitMQ 3`** và **`SignalR`**, hỗ trợ sơ đồ chọn ghế theo hạng vé, thanh toán mô phỏng (VietQR, MoMo, ZaloPay), mã giảm giá, đăng nhập Google và giao diện khách hàng/quản trị 100% thuần tiếng Việt.

> 📖 **Tài liệu kiến trúc chi tiết (C4 Model & Sequence Diagrams):** Xem tại [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md).

---

## 1. Khởi chạy toàn bộ hệ thống bằng Docker Compose (Khuyên dùng)

Khi nâng cấp từ phiên bản cũ hoặc khởi tạo dữ liệu mẫu mới (6 sự kiện Việt Nam, sơ đồ ghế, tài khoản và mã giảm giá), hãy chạy lệnh làm mới volume và build toàn bộ container:

```powershell
docker compose down -v && docker compose up --build -d
```

Hoặc nếu chỉ khởi chạy hạ tầng DB & RabbitMQ để debug trực tiếp bằng `.NET SDK` trên máy local:

```bat
run.bat
```

---

## 2. Tài khoản & Mã giảm giá mẫu (Seed tự động)

### Tài khoản hệ thống

| Vai trò | Email | Mật khẩu | Ghi chú |
|---|---|---|---|
| **Quản trị viên (Admin)** | `admin@ticketflow.vn` | `Admin@123` | Truy cập trang quản trị `/admin.html` |
| **Khách hàng** | `khachhang@ticketflow.vn` | `123456` | Đặt vé, quản lý vé điện tử QR |
| **Đăng nhập Google** | Chọn nhanh Gmail trong modal | *(Không cần mật khẩu)* | Hỗ trợ cả Google Identity Services (`Google__ClientId`) và chế độ trải nghiệm nhanh (`Google__AllowDevFallback=true`) |

### Mã giảm giá mẫu

| Mã ưu đãi | Mức giảm | Điều kiện |
|---|---|---|
| `CHAOMUNG10` | Giảm **10%** tổng giá trị đơn | Áp dụng cho mọi đơn hàng |
| `TICKETFLOW50` | Giảm **50.000đ** | Đơn hàng từ **500.000đ** trở lên |

---

## 3. Sự kiện mẫu & Sơ đồ ghế

Khi khởi động lần đầu, hệ thống tự động tạo 6 sự kiện tại Việt Nam kèm sơ đồ ghế chia khu vực:
1. **Đêm Nhạc Acoustic: Những Mùa Mưa Đi Qua** — Nhà hát Lớn Hà Nội *(VIP 1.200.000đ, Hạng A 750.000đ, Phổ thông 450.000đ)*
2. **Live Concert: Thanh Âm Đại Ngàn 2026** — Cung Văn hóa Hữu nghị Việt Xô, Hà Nội *(VIP 1.800.000đ, Tiêu chuẩn 900.000đ)*
3. **Hài Kịch: Chuyện Nhà Phố Cổ** — Nhà hát Tuổi Trẻ, Hà Nội *(Hàng đầu 550.000đ, Phổ thông 300.000đ)*
4. **Lễ Hội Âm Nhạc Mùa Đông: Winter Vibes** — Công viên Sáng tạo TP.HCM *(SVIP 1.500.000đ, GA 650.000đ)*
5. **Triển Lãm Nghệ Thuật Ánh Sáng: Sắc Màu Phương Đông** — VCCA Hà Nội *(Vé người lớn 250.000đ, Sinh viên 150.000đ)*
6. **Giải Chạy Marathon: Bước Chân Di Sản** — Hồ Hoàn Kiếm, Hà Nội *(Trạng thái Đã hết vé)*

---

## 4. Danh sách địa chỉ truy cập & Endpoint chấm thi

| Thành phần | URL / Port | Ghi chú |
|---|---|---|
| **Trang Khách hàng (TicketFlow)** | http://localhost:5258 | Khám phá sự kiện, chọn ghế, thanh toán, vé điện tử QR, Google Auth |
| **Trang Quản trị (Admin)** | http://localhost:5258/admin.html | Doanh thu, biểu đồ, cấu hình hạng vé, đơn hàng, mã giảm giá, xuất CSV |
| **Swagger / OpenAPI UI** | http://localhost:5258/swagger | Tài liệu & kiểm thử API |
| **Health Check** | http://localhost:5258/health | Kiểm tra kết nối PostgreSQL 16 & RabbitMQ 3 |
| **RabbitMQ Management UI** | http://localhost:15672 | Tài khoản: `guest` / `guest` |
| **PostgreSQL 16** | `5432` | DB: `ticketdb`, User: `postgres`, Pass: `password123` |

---

## 5. Kiến trúc & Bảo đảm chống bán trùng ghế

- **Chống bán trùng ghế nguyên tử:** `BookingWorker` mở Database Transaction và khóa các dòng ghế được chọn bằng `SELECT ... FROM "EventSeats" WHERE ... FOR UPDATE`. Nếu tất cả ghế còn `Available`, hệ thống chuyển sang `Sold` và xác nhận đơn (`Confirmed`); nếu có bất kỳ ghế nào đã bị người khác mua trước, giao dịch giữ nguyên ghế cũ và chuyển đơn sang `Rejected`.
- **Cập nhật thời gian thực (`StatusExchange` → SignalR):** Sau khi `BookingWorker` commit transaction, thông báo được phát lên fanout exchange `booking-status-exchange`, `TicketApi` tiêu thụ qua `BookingStatusConsumer` và đẩy trực tiếp về trình duyệt.
- **Idempotency & Correlation ID:** Hỗ trợ header `Idempotency-Key` (chống tạo trùng đơn) và `X-Correlation-Id` xuyên suốt API → RabbitMQ → Worker.
- **Kiểm thử đồng thời:**
  ```powershell
  .\test-concurrency.ps1
  ```

---

## 6. Cấu trúc dự án

- `src/Contracts`: Domain models (`EventItem`, `EventSeat`, `Booking`, `UserAccount`, `Coupon`), `TicketDbContext`, `DomainHelpers`, `RabbitMqTopology`.
- `src/TicketApi`: Minimal API, Auth & Google Login, Seat/Coupon/Booking APIs, `TicketHub` (SignalR), `BookingStatusConsumer`, `DatabaseInitializer`, giao diện web `wwwroot/`.
- `src/BookingWorker`: Background Worker tiêu thụ `booking-requests`, khóa ghế `FOR UPDATE`, retry backoff, DLQ và phát `StatusExchange`.
- `docker-compose.yml`: Chạy trọn bộ `postgres`, `rabbitmq`, `ticketapi`, `bookingworker`.
- `docker-compose.dev.yml` & `run.bat`: Chạy hạ tầng DB + RabbitMQ để debug trực tiếp trên máy host.
