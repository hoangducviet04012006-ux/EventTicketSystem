using System.Linq.Expressions;
using System.Text.Json.Serialization;
using Contracts;
using Contracts.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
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
        Description = "Hệ thống đặt vé sự kiện phân tán (Đề tài 03): ASP.NET Core Minimal API, PostgreSQL 16 và RabbitMQ (Retry + DLQ + Idempotency + Correlation ID)."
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

Expression<Func<EventItem, EventDto>> projectEventDto = e => new EventDto(
    e.Id,
    e.Name,
    e.Description,
    e.Venue,
    e.EventDate,
    e.TotalTickets,
    e.AvailableTickets,
    e.CreatedAt);

Expression<Func<Booking, BookingDto>> projectBookingDto = b => new BookingDto(
    b.Id,
    b.EventId,
    b.Event != null ? b.Event.Name : string.Empty,
    b.UserId,
    b.Quantity,
    b.Status,
    b.Note,
    b.CreatedAt,
    b.UpdatedAt,
    b.CorrelationId,
    b.IdempotencyKey,
    b.ProcessedByWorker);

static EventDto ToEventDto(EventItem e) => new(
    e.Id,
    e.Name,
    e.Description,
    e.Venue,
    e.EventDate,
    e.TotalTickets,
    e.AvailableTickets,
    e.CreatedAt);

static DateTime NormalizeUtc(DateTime value) => value.Kind switch
{
    DateTimeKind.Utc => value,
    DateTimeKind.Local => value.ToUniversalTime(),
    _ => DateTime.SpecifyKind(value, DateTimeKind.Utc)
};

app.MapGet("/events", async (TicketDbContext db, CancellationToken ct) =>
{
    var events = await db.Events
        .AsNoTracking()
        .OrderBy(e => e.Id)
        .Select(projectEventDto)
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
        .Select(projectEventDto)
        .FirstOrDefaultAsync(ct);

    return eventItem is null
        ? Results.NotFound(new { message = $"Không tìm thấy sự kiện với Id = {id}." })
        : Results.Ok(eventItem);
})
.WithName("GetEventById")
.WithSummary("Lấy thông tin chi tiết một sự kiện")
.Produces<EventDto>(StatusCodes.Status200OK)
.Produces(StatusCodes.Status404NotFound);

app.MapPost("/events", async (CreateEventRequest request, TicketDbContext db, ILogger<Program> logger, CancellationToken ct) =>
{
    var name = request.Name?.Trim();
    var venue = !string.IsNullOrWhiteSpace(request.Venue) ? request.Venue.Trim() : request.Location?.Trim();
    var description = request.Description?.Trim() ?? string.Empty;

    if (string.IsNullOrWhiteSpace(name))
        return Results.BadRequest(new { message = "Tên sự kiện (Name) không được để trống." });
    if (name.Length > 200)
        return Results.BadRequest(new { message = "Tên sự kiện không được vượt quá 200 ký tự." });
    if (string.IsNullOrWhiteSpace(venue))
        return Results.BadRequest(new { message = "Địa điểm sự kiện (Venue/Location) không được để trống." });
    if (venue.Length > 300)
        return Results.BadRequest(new { message = "Địa điểm sự kiện không được vượt quá 300 ký tự." });
    if (description.Length > 1000)
        return Results.BadRequest(new { message = "Mô tả sự kiện không được vượt quá 1000 ký tự." });
    if (request.TotalTickets <= 0)
        return Results.BadRequest(new { message = "TotalTickets phải lớn hơn 0." });
    if (request.EventDate == default)
        return Results.BadRequest(new { message = "EventDate không hợp lệ." });

    var eventItem = new EventItem
    {
        Name = name,
        Description = description,
        Venue = venue,
        EventDate = NormalizeUtc(request.EventDate),
        TotalTickets = request.TotalTickets,
        AvailableTickets = request.TotalTickets,
        CreatedAt = DateTime.UtcNow
    };

    db.Events.Add(eventItem);
    await db.SaveChangesAsync(ct);

    logger.LogInformation(
        "Đã tạo sự kiện mới: EventId={EventId}, Name={Name}, TotalTickets={TotalTickets}",
        eventItem.Id,
        eventItem.Name,
        eventItem.TotalTickets);

    return Results.Created($"/events/{eventItem.Id}", ToEventDto(eventItem));
})
.WithName("CreateEvent")
.WithSummary("Tạo sự kiện mới (khởi tạo AvailableTickets = TotalTickets)")
.Produces<EventDto>(StatusCodes.Status201Created)
.Produces(StatusCodes.Status400BadRequest);

app.MapPut("/events/{id:int}", async (int id, UpdateEventRequest request, TicketDbContext db, ILogger<Program> logger, CancellationToken ct) =>
{
    await using var transaction = await db.Database.BeginTransactionAsync(ct);

    var lockedEvents = await db.Events
        .FromSqlInterpolated(
            $"""
            SELECT "Id", "Name", "Description", "Venue", "EventDate", "TotalTickets", "AvailableTickets", "CreatedAt"
            FROM "Events"
            WHERE "Id" = {id}
            FOR UPDATE
            """)
        .ToListAsync(ct);

    var eventItem = lockedEvents.FirstOrDefault();
    if (eventItem is null)
    {
        await transaction.RollbackAsync(ct);
        return Results.NotFound(new { message = $"Không tìm thấy sự kiện với Id = {id}." });
    }

    if (request.Name is not null)
    {
        var name = request.Name.Trim();
        if (string.IsNullOrWhiteSpace(name) || name.Length > 200)
            return Results.BadRequest(new { message = "Name phải khác rỗng và tối đa 200 ký tự." });
        eventItem.Name = name;
    }

    if (request.Description is not null)
    {
        var description = request.Description.Trim();
        if (description.Length > 1000)
            return Results.BadRequest(new { message = "Description tối đa 1000 ký tự." });
        eventItem.Description = description;
    }

    var incomingVenue = request.Venue ?? request.Location;
    if (incomingVenue is not null)
    {
        var venue = incomingVenue.Trim();
        if (string.IsNullOrWhiteSpace(venue) || venue.Length > 300)
            return Results.BadRequest(new { message = "Venue/Location phải khác rỗng và tối đa 300 ký tự." });
        eventItem.Venue = venue;
    }

    if (request.EventDate.HasValue)
    {
        if (request.EventDate.Value == default)
            return Results.BadRequest(new { message = "EventDate không hợp lệ." });
        eventItem.EventDate = NormalizeUtc(request.EventDate.Value);
    }

    if (request.AddTickets.HasValue && request.AddTickets.Value != 0)
    {
        var newTotal = eventItem.TotalTickets + request.AddTickets.Value;
        var newAvailable = eventItem.AvailableTickets + request.AddTickets.Value;
        if (newTotal <= 0 || newAvailable < 0)
        {
            return Results.BadRequest(new
            {
                message = $"Không thể điều chỉnh AddTickets = {request.AddTickets.Value} vì TotalTickets ({newTotal}) phải > 0 và AvailableTickets ({newAvailable}) phải >= 0."
            });
        }

        eventItem.TotalTickets = newTotal;
        eventItem.AvailableTickets = newAvailable;
    }
    else if (request.TotalTickets.HasValue && request.AvailableTickets.HasValue)
    {
        if (request.TotalTickets.Value <= 0 || request.AvailableTickets.Value < 0 || request.AvailableTickets.Value > request.TotalTickets.Value)
        {
            return Results.BadRequest(new { message = "TotalTickets phải > 0 và 0 <= AvailableTickets <= TotalTickets." });
        }

        eventItem.TotalTickets = request.TotalTickets.Value;
        eventItem.AvailableTickets = request.AvailableTickets.Value;
    }
    else if (request.TotalTickets.HasValue)
    {
        if (request.TotalTickets.Value <= 0)
            return Results.BadRequest(new { message = "TotalTickets phải lớn hơn 0." });

        var soldTickets = Math.Max(0, eventItem.TotalTickets - eventItem.AvailableTickets);
        if (request.TotalTickets.Value < soldTickets)
        {
            return Results.BadRequest(new
            {
                message = $"TotalTickets ({request.TotalTickets.Value}) không thể nhỏ hơn số vé đã bán ({soldTickets})."
            });
        }

        eventItem.TotalTickets = request.TotalTickets.Value;
        eventItem.AvailableTickets = request.TotalTickets.Value - soldTickets;
    }
    else if (request.AvailableTickets.HasValue)
    {
        if (request.AvailableTickets.Value < 0 || request.AvailableTickets.Value > eventItem.TotalTickets)
        {
            return Results.BadRequest(new
            {
                message = $"AvailableTickets phải nằm trong khoảng 0 đến {eventItem.TotalTickets}."
            });
        }

        eventItem.AvailableTickets = request.AvailableTickets.Value;
    }

    await db.SaveChangesAsync(ct);
    await transaction.CommitAsync(ct);

    logger.LogInformation(
        "Đã cập nhật sự kiện Id={EventId}: Name={Name}, AvailableTickets={AvailableTickets}/{TotalTickets}",
        eventItem.Id,
        eventItem.Name,
        eventItem.AvailableTickets,
        eventItem.TotalTickets);

    return Results.Ok(ToEventDto(eventItem));
})
.WithName("UpdateEvent")
.WithSummary("Cập nhật thông tin hoặc cộng/sửa số vé sự kiện")
.Produces<EventDto>(StatusCodes.Status200OK)
.Produces(StatusCodes.Status400BadRequest)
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
    var rawIdempotencyKey = httpContext.Request.Headers["Idempotency-Key"].FirstOrDefault();
    var idempotencyKey = string.IsNullOrWhiteSpace(rawIdempotencyKey) ? null : rawIdempotencyKey.Trim();

    if (idempotencyKey is not null && idempotencyKey.Length > 128)
    {
        return Results.BadRequest(new { message = "Header Idempotency-Key không được vượt quá 128 ký tự." });
    }

    logger.LogInformation(
        "Nhận request đặt vé: EventId={EventId}, UserId={UserId}, Quantity={Quantity}, CorrelationId={CorrelationId}, IdempotencyKey={IdempotencyKey}",
        request.EventId,
        request.UserId,
        request.Quantity,
        correlationId,
        idempotencyKey ?? "(none)");

    if (request.Quantity <= 0)
    {
        return Results.BadRequest(new { message = "Quantity phải lớn hơn 0." });
    }

    if (string.IsNullOrWhiteSpace(request.UserId))
    {
        return Results.BadRequest(new { message = "UserId không được để trống." });
    }

    if (idempotencyKey is not null)
    {
        var existing = await db.Bookings
            .AsNoTracking()
            .FirstOrDefaultAsync(b => b.IdempotencyKey == idempotencyKey, ct);

        if (existing is not null)
        {
            logger.LogInformation(
                "Phát hiện trùng Idempotency-Key={IdempotencyKey}. Trả về đơn cũ BookingId={BookingId} (Status={Status}).",
                idempotencyKey,
                existing.Id,
                existing.Status);

            return Results.Accepted($"/bookings/{existing.Id}", new CreateBookingResponse(
                existing.Id,
                existing.Status,
                "Yêu cầu trùng Idempotency-Key: trả về đơn đặt vé đã tạo trước đó.",
                existing.CorrelationId ?? correlationId,
                existing.IdempotencyKey,
                IsDuplicate: true));
        }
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
        IdempotencyKey = idempotencyKey,
        CorrelationId = correlationId,
        CreatedAt = DateTime.UtcNow
    };

    db.Bookings.Add(booking);
    try
    {
        await db.SaveChangesAsync(ct);
    }
    catch (DbUpdateException) when (idempotencyKey is not null)
    {
        db.ChangeTracker.Clear();
        var concurrentExisting = await db.Bookings
            .AsNoTracking()
            .FirstOrDefaultAsync(b => b.IdempotencyKey == idempotencyKey, ct);

        if (concurrentExisting is not null)
        {
            logger.LogInformation(
                "Race Idempotency-Key={IdempotencyKey} được xử lý an toàn. Trả về BookingId={BookingId}.",
                idempotencyKey,
                concurrentExisting.Id);

            return Results.Accepted($"/bookings/{concurrentExisting.Id}", new CreateBookingResponse(
                concurrentExisting.Id,
                concurrentExisting.Status,
                "Yêu cầu trùng Idempotency-Key: trả về đơn đặt vé đã tạo trước đó.",
                concurrentExisting.CorrelationId ?? correlationId,
                concurrentExisting.IdempotencyKey,
                IsDuplicate: true));
        }

        throw;
    }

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
        correlationId,
        idempotencyKey,
        IsDuplicate: false);

    return Results.Accepted($"/bookings/{booking.Id}", response);
})
.WithName("CreateBooking")
.WithSummary("Tạo đơn đặt vé mới (hỗ trợ Idempotency-Key & X-Correlation-Id, trả về 202 Accepted)")
.Produces<CreateBookingResponse>(StatusCodes.Status202Accepted)
.Produces(StatusCodes.Status400BadRequest)
.Produces(StatusCodes.Status404NotFound)
.Produces(StatusCodes.Status503ServiceUnavailable);

app.MapGet("/bookings", async (string? status, TicketDbContext db, CancellationToken ct) =>
{
    var query = db.Bookings.AsNoTracking();

    if (!string.IsNullOrWhiteSpace(status))
    {
        if (!Enum.TryParse<BookingStatus>(status.Trim(), ignoreCase: true, out var parsedStatus)
            || !Enum.IsDefined(parsedStatus))
        {
            return Results.BadRequest(new
            {
                message = $"Trạng thái status='{status}' không hợp lệ. Giá trị hợp lệ: Pending, Confirmed, Rejected."
            });
        }

        query = query.Where(b => b.Status == parsedStatus);
    }

    var bookings = await query
        .OrderByDescending(b => b.CreatedAt)
        .Select(projectBookingDto)
        .ToListAsync(ct);

    return Results.Ok(bookings);
})
.WithName("GetBookings")
.WithSummary("Lấy toàn bộ đơn đặt vé cho Admin (hỗ trợ ?status=Pending|Confirmed|Rejected)")
.Produces<List<BookingDto>>(StatusCodes.Status200OK)
.Produces(StatusCodes.Status400BadRequest);

app.MapGet("/bookings/{id:guid}", async (Guid id, TicketDbContext db, CancellationToken ct) =>
{
    var booking = await db.Bookings
        .AsNoTracking()
        .Where(b => b.Id == id)
        .Select(projectBookingDto)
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
        .Select(projectBookingDto)
        .ToListAsync(ct);

    return Results.Ok(bookings);
})
.WithName("GetUserBookings")
.WithSummary("Tra cứu danh sách đơn đặt vé của một người dùng")
.Produces<List<BookingDto>>(StatusCodes.Status200OK)
.Produces(StatusCodes.Status400BadRequest);

app.MapGet("/health", async (
    TicketDbContext db,
    IRabbitMqPublisher publisher,
    IOptions<RabbitMqOptions> rabbitOptions,
    CancellationToken ct) =>
{
    var dbHealthy = false;
    string? dbError = null;
    try
    {
        using var dbCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        dbCts.CancelAfter(TimeSpan.FromSeconds(3));
        dbHealthy = await db.Database.CanConnectAsync(dbCts.Token);
        if (!dbHealthy)
            dbError = "PostgreSQL CanConnectAsync trả về false.";
    }
    catch (Exception ex)
    {
        dbError = ex.Message;
    }

    var (mqHealthy, mqError) = await publisher.CheckHealthAsync(ct);

    var errors = new List<string>();
    if (!string.IsNullOrWhiteSpace(dbError)) errors.Add($"PostgreSQL: {dbError}");
    if (!string.IsNullOrWhiteSpace(mqError)) errors.Add($"RabbitMQ: {mqError}");

    var overallHealthy = dbHealthy && mqHealthy;
    var payload = new HealthCheckResponse(
        Status: overallHealthy ? "Healthy" : "Unhealthy",
        Database: dbHealthy ? "Healthy" : "Unhealthy",
        Rabbitmq: mqHealthy ? "Healthy" : "Unhealthy",
        Timestamp: DateTime.UtcNow,
        Details: new HealthCheckDetails(
            DatabaseConnected: dbHealthy,
            RabbitmqConnected: mqHealthy,
            QueueName: rabbitOptions.Value.QueueName,
            DeadLetterQueue: rabbitOptions.Value.DeadLetterQueue,
            Error: errors.Count > 0 ? string.Join(" | ", errors) : null));

    return overallHealthy
        ? Results.Ok(payload)
        : Results.Json(payload, statusCode: StatusCodes.Status503ServiceUnavailable);
})
.WithName("HealthCheck")
.WithSummary("Kiểm tra kết nối thực tế tới PostgreSQL và RabbitMQ")
.Produces<HealthCheckResponse>(StatusCodes.Status200OK)
.Produces<HealthCheckResponse>(StatusCodes.Status503ServiceUnavailable);

app.Run();
