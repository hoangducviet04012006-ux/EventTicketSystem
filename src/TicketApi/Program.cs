using System.Text.Json.Serialization;
using Contracts;
using Contracts.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.OpenApi;
using TicketApi.Data;
using TicketApi.Middleware;
using TicketApi.Services;

var builder = WebApplication.CreateBuilder(args);

var connectionString = builder.Configuration.GetConnectionString("DefaultConnection");
if (string.IsNullOrWhiteSpace(connectionString))
{
    throw new InvalidOperationException("Cấu hình 'ConnectionStrings:DefaultConnection' chưa được thiết lập.");
}

builder.Services
    .AddOptions<RabbitMqOptions>()
    .Bind(builder.Configuration.GetSection(RabbitMqOptions.SectionName))
    .Validate(options =>
    {
        options.Validate();
        return true;
    })
    .ValidateOnStart();

builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.Converters.Add(new JsonStringEnumConverter());
});

builder.Services.AddDbContext<TicketDbContext>(options =>
    options.UseNpgsql(connectionString));

builder.Services.AddSingleton<IRabbitMqPublisher, RabbitMqPublisher>();

builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(options =>
{
    options.SwaggerDoc("v1", new OpenApiInfo
    {
        Title = "Event Ticket System API",
        Version = "v1",
        Description = "Hệ thống đặt vé sự kiện phân tán (Đề tài 03 - Tuần 6): ASP.NET Core Minimal API, PostgreSQL và RabbitMQ."
    });
});

var app = builder.Build();

await DatabaseInitializer.InitializeAsync(app.Services, app.Logger, app.Lifetime.ApplicationStopping);

try
{
    var publisher = app.Services.GetRequiredService<IRabbitMqPublisher>();
    await publisher.InitializeQueueAsync(app.Lifetime.ApplicationStopping);
}
catch (Exception ex)
{
    app.Logger.LogWarning(
        ex,
        "Chưa thể kết nối RabbitMQ lúc khởi động API. API vẫn chạy và sẽ tự kết nối lại khi nhận request POST /bookings.");
}

app.UseMiddleware<CorrelationIdMiddleware>();

app.UseSwagger();
app.UseSwaggerUI(options =>
{
    options.SwaggerEndpoint("/swagger/v1/swagger.json", "Event Ticket System API v1");
});

app.UseDefaultFiles();
app.UseStaticFiles();

app.MapGet("/events", async (TicketDbContext db, CancellationToken ct) =>
{
    var events = await db.Events
        .AsNoTracking()
        .OrderBy(e => e.Id)
        .Select(e => new EventDto(
            e.Id,
            e.Name,
            e.Description,
            e.Venue,
            e.EventDate,
            e.TotalTickets,
            e.AvailableTickets))
        .ToListAsync(ct);

    return Results.Ok(events);
})
.WithName("GetEvents")
.WithSummary("Lấy danh sách tất cả sự kiện và số vé còn lại")
.Produces<List<EventDto>>(StatusCodes.Status200OK);

app.MapGet("/events/{id:int}", async (int id, TicketDbContext db, CancellationToken ct) =>
{
    var eventItem = await db.Events
        .AsNoTracking()
        .Where(e => e.Id == id)
        .Select(e => new EventDto(
            e.Id,
            e.Name,
            e.Description,
            e.Venue,
            e.EventDate,
            e.TotalTickets,
            e.AvailableTickets))
        .FirstOrDefaultAsync(ct);

    return eventItem is null
        ? Results.NotFound(new { message = $"Không tìm thấy sự kiện với Id = {id}." })
        : Results.Ok(eventItem);
})
.WithName("GetEventById")
.WithSummary("Lấy thông tin chi tiết một sự kiện")
.Produces<EventDto>(StatusCodes.Status200OK)
.Produces(StatusCodes.Status404NotFound);

app.MapPost("/bookings", async (
    CreateBookingRequest request,
    HttpContext httpContext,
    TicketDbContext db,
    IRabbitMqPublisher publisher,
    ILogger<Program> logger,
    CancellationToken ct) =>
{
    var correlationId = httpContext.GetCorrelationId();

    logger.LogInformation(
        "Nhận request đặt vé: EventId={EventId}, UserId={UserId}, Quantity={Quantity}, CorrelationId={CorrelationId}",
        request.EventId,
        request.UserId,
        request.Quantity,
        correlationId);

    if (request.Quantity <= 0)
    {
        return Results.BadRequest(new { message = "Quantity phải lớn hơn 0." });
    }

    if (string.IsNullOrWhiteSpace(request.UserId))
    {
        return Results.BadRequest(new { message = "UserId không được để trống." });
    }

    var normalizedUserId = request.UserId.Trim();

    var eventExists = await db.Events
        .AsNoTracking()
        .AnyAsync(e => e.Id == request.EventId, ct);

    if (!eventExists)
    {
        logger.LogWarning("Từ chối request đặt vé: EventId={EventId} không tồn tại.", request.EventId);
        return Results.NotFound(new { message = $"Không tìm thấy sự kiện với EventId = {request.EventId}." });
    }

    var booking = new Booking
    {
        Id = Guid.NewGuid(),
        EventId = request.EventId,
        UserId = normalizedUserId,
        Quantity = request.Quantity,
        Status = BookingStatus.Pending,
        Note = "Đang chờ xử lý trong hàng đợi",
        CorrelationId = correlationId,
        CreatedAt = DateTime.UtcNow
    };

    db.Bookings.Add(booking);
    await db.SaveChangesAsync(ct);

    logger.LogInformation(
        "Đã lưu đơn đặt vé vào PostgreSQL: BookingId={BookingId}, Status={Status}, CorrelationId={CorrelationId}",
        booking.Id,
        booking.Status,
        correlationId);

    var message = new BookingRequestedMessage(
        booking.Id,
        booking.EventId,
        booking.UserId,
        booking.Quantity,
        correlationId);

    try
    {
        await publisher.PublishBookingRequestedAsync(message, ct);
    }
    catch (Exception ex)
    {
        logger.LogError(
            ex,
            "Lỗi khi publish BookingId={BookingId} vào RabbitMQ. Cập nhật trạng thái đơn sang Rejected.",
            booking.Id);

        booking.Status = BookingStatus.Rejected;
        booking.Note = "Không thể gửi yêu cầu tới hàng đợi RabbitMQ";
        booking.UpdatedAt = DateTime.UtcNow;

        try
        {
            await db.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception saveEx)
        {
            logger.LogError(saveEx, "Không thể cập nhật trạng thái lỗi cho BookingId={BookingId}.", booking.Id);
        }

        return Results.Problem(
            title: "Lỗi hàng đợi tin nhắn",
            detail: "Đã tạo đơn nhưng không thể gửi yêu cầu tới RabbitMQ. Vui lòng thử lại sau.",
            statusCode: StatusCodes.Status503ServiceUnavailable);
    }

    var response = new CreateBookingResponse(
        booking.Id,
        BookingStatus.Pending,
        "Yêu cầu đặt vé đã được tiếp nhận và đưa vào hàng đợi xử lý.",
        correlationId);

    return Results.Accepted($"/bookings/{booking.Id}", response);
})
.WithName("CreateBooking")
.WithSummary("Tạo đơn đặt vé mới (trả về 202 Accepted và xử lý bất đồng bộ qua RabbitMQ)")
.Produces<CreateBookingResponse>(StatusCodes.Status202Accepted)
.Produces(StatusCodes.Status400BadRequest)
.Produces(StatusCodes.Status404NotFound)
.Produces(StatusCodes.Status503ServiceUnavailable);

app.MapGet("/bookings/{id:guid}", async (Guid id, TicketDbContext db, CancellationToken ct) =>
{
    var booking = await db.Bookings
        .AsNoTracking()
        .Where(b => b.Id == id)
        .Select(b => new BookingDto(
            b.Id,
            b.EventId,
            b.Event != null ? b.Event.Name : string.Empty,
            b.UserId,
            b.Quantity,
            b.Status,
            b.Note,
            b.CreatedAt,
            b.UpdatedAt))
        .FirstOrDefaultAsync(ct);

    return booking is null
        ? Results.NotFound(new { message = $"Không tìm thấy đơn đặt vé với Id = {id}." })
        : Results.Ok(booking);
})
.WithName("GetBookingById")
.WithSummary("Tra cứu trạng thái một đơn đặt vé")
.Produces<BookingDto>(StatusCodes.Status200OK)
.Produces(StatusCodes.Status404NotFound);

app.MapGet("/users/{userId}/bookings", async (string userId, TicketDbContext db, CancellationToken ct) =>
{
    if (string.IsNullOrWhiteSpace(userId))
    {
        return Results.BadRequest(new { message = "UserId không được để trống." });
    }

    var normalizedUserId = userId.Trim();

    var bookings = await db.Bookings
        .AsNoTracking()
        .Where(b => b.UserId == normalizedUserId)
        .OrderByDescending(b => b.CreatedAt)
        .Select(b => new BookingDto(
            b.Id,
            b.EventId,
            b.Event != null ? b.Event.Name : string.Empty,
            b.UserId,
            b.Quantity,
            b.Status,
            b.Note,
            b.CreatedAt,
            b.UpdatedAt))
        .ToListAsync(ct);

    return Results.Ok(bookings);
})
.WithName("GetUserBookings")
.WithSummary("Tra cứu danh sách đơn đặt vé của một người dùng")
.Produces<List<BookingDto>>(StatusCodes.Status200OK)
.Produces(StatusCodes.Status400BadRequest);

app.Run();
