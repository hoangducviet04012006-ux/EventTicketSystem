using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Serialization;
using Contracts;
using Contracts.Data;
using Contracts.Helpers;
using Google.Apis.Auth;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using Microsoft.OpenApi;
using TicketApi.Data;
using TicketApi.Hubs;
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

builder.Services.Configure<JwtOptions>(builder.Configuration.GetSection(JwtOptions.SectionName));
builder.Services.Configure<GoogleAuthOptions>(builder.Configuration.GetSection(GoogleAuthOptions.SectionName));

builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.Converters.Add(new JsonStringEnumConverter());
});

builder.Services.AddDbContext<TicketDbContext>(options =>
    options.UseNpgsql(connectionString));

builder.Services.AddSingleton<JwtTokenService>();
builder.Services.AddSingleton<IRabbitMqPublisher, RabbitMqPublisher>();
builder.Services.AddSignalR();
builder.Services.AddHostedService<BookingStatusConsumer>();

var jwtOptions = builder.Configuration.GetSection(JwtOptions.SectionName).Get<JwtOptions>() ?? new JwtOptions();
builder.Services
    .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidIssuer = jwtOptions.Issuer,
            ValidateAudience = true,
            ValidAudience = jwtOptions.Audience,
            ValidateIssuerSigningKey = true,
            IssuerSigningKey = JwtTokenService.ResolveSigningKey(builder.Configuration),
            ValidateLifetime = true,
            ClockSkew = TimeSpan.FromMinutes(2)
        };
    });
builder.Services.AddAuthorization();

builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(options =>
{
    options.SwaggerDoc("v1", new OpenApiInfo
    {
        Title = "TicketFlow API",
        Version = "v1",
        Description = "Hệ thống đặt vé sự kiện phân tán: ASP.NET Core Minimal API, PostgreSQL 16, RabbitMQ và SignalR."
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
    options.SwaggerEndpoint("/swagger/v1/swagger.json", "TicketFlow API v1");
});

app.UseDefaultFiles();
app.UseStaticFiles();

app.UseAuthentication();
app.UseAuthorization();

static DateTime NormalizeUtc(DateTime value) => value.Kind switch
{
    DateTimeKind.Utc => value,
    DateTimeKind.Local => value.ToUniversalTime(),
    _ => DateTime.SpecifyKind(value, DateTimeKind.Utc)
};

static string ResolveCategoryCover(string? category)
{
    var lower = (category ?? string.Empty).Trim().ToLowerInvariant();
    if (lower.Contains("sân khấu") || lower.Contains("kịch")) return "/images/cover-theater.svg";
    if (lower.Contains("triển lãm") || lower.Contains("nghệ thuật")) return "/images/cover-exhibition.svg";
    if (lower.Contains("thể thao") || lower.Contains("chạy")) return "/images/cover-marathon.svg";
    if (lower.Contains("lễ hội") || lower.Contains("festival")) return "/images/cover-festival.svg";
    if (lower.Contains("âm nhạc") || lower.Contains("nhạc") || lower.Contains("concert")) return "/images/cover-concert.svg";
    return "/images/cover-acoustic.svg";
}

static EventDto ToEventDto(EventItem e, IEnumerable<EventSeat>? seats = null)
{
    var seatList = seats?.ToList() ?? e.Seats?.ToList() ?? [];
    var tiers = seatList.Count > 0 ? SeatMapGenerator.BuildTierSummaries(seatList) : [];
    var minPrice = e.MinPrice > 0
        ? e.MinPrice
        : (tiers.Count > 0 ? tiers.Min(t => t.Price) : 0m);

    return new EventDto(
        e.Id,
        e.Name,
        e.Description,
        e.Venue,
        e.Category,
        e.ImageUrl,
        minPrice,
        e.EventDate,
        e.TotalTickets,
        e.AvailableTickets,
        e.CreatedAt,
        tiers);
}

static BookingDto ToBookingDto(Booking b) => new(
    b.Id,
    b.EventId,
    b.Event?.Name ?? string.Empty,
    b.Event?.Venue ?? string.Empty,
    b.Event?.EventDate ?? DateTime.MinValue,
    b.UserId,
    b.CustomerName,
    b.CustomerEmail,
    b.Quantity,
    b.SeatCodes,
    b.UnitPrice,
    b.SubtotalAmount,
    b.DiscountAmount,
    b.TotalAmount,
    b.CouponCode,
    b.PaymentMethod,
    b.PaymentStatus,
    b.Status,
    b.Note,
    b.CreatedAt,
    b.UpdatedAt,
    b.CorrelationId,
    b.IdempotencyKey,
    b.ProcessedByWorker);

static UserDto ToUserDto(UserAccount u) => new(u.Id, u.Email, u.FullName, u.AvatarUrl, u.Role);

static CouponDto ToCouponDto(Coupon c) => new(
    c.Id,
    c.Code,
    c.Description,
    c.DiscountType,
    c.DiscountValue,
    c.MinOrderAmount,
    c.MaxDiscountAmount,
    c.IsActive,
    c.UsageCount,
    c.MaxUsage,
    c.ExpiresAt,
    c.CreatedAt);

// ============================================================
// AUTHENTICATION ENDPOINTS
// ============================================================

app.MapGet("/auth/config", (IOptions<GoogleAuthOptions> googleOpts) =>
{
    var opts = googleOpts.Value;
    return Results.Ok(new
    {
        googleClientId = opts.ClientId ?? string.Empty,
        allowDevFallback = opts.AllowDevFallback
    });
})
.WithName("GetAuthConfig")
.WithSummary("Lấy cấu hình đăng nhập cho giao diện khách hàng");

app.MapPost("/auth/register", async (
    RegisterRequest request,
    TicketDbContext db,
    JwtTokenService jwtService,
    CancellationToken ct) =>
{
    var email = request.Email?.Trim().ToLowerInvariant();
    var fullName = request.FullName?.Trim();
    var password = request.Password ?? string.Empty;

    if (string.IsNullOrWhiteSpace(email) || !email.Contains('@'))
        return Results.BadRequest(new { message = "Email không hợp lệ." });
    if (string.IsNullOrWhiteSpace(fullName) || fullName.Length < 2)
        return Results.BadRequest(new { message = "Họ và tên phải có ít nhất 2 ký tự." });
    if (password.Length < 6)
        return Results.BadRequest(new { message = "Mật khẩu phải có ít nhất 6 ký tự." });

    var exists = await db.Users.AsNoTracking().AnyAsync(u => u.Email == email, ct);
    if (exists)
        return Results.Conflict(new { message = "Email này đã được đăng ký tài khoản." });

    var user = new UserAccount
    {
        Email = email,
        FullName = fullName,
        PasswordHash = PasswordHasher.Hash(password),
        Role = "Customer",
        CreatedAt = DateTime.UtcNow
    };

    db.Users.Add(user);
    await db.SaveChangesAsync(ct);

    var token = jwtService.GenerateToken(user);
    return Results.Created($"/users/{user.Id}", new AuthResponse(token, ToUserDto(user)));
})
.WithName("RegisterUser")
.WithSummary("Đăng ký tài khoản khách hàng mới");

app.MapPost("/auth/login", async (
    LoginRequest request,
    TicketDbContext db,
    JwtTokenService jwtService,
    CancellationToken ct) =>
{
    var email = request.Email?.Trim().ToLowerInvariant();
    if (string.IsNullOrWhiteSpace(email) || string.IsNullOrWhiteSpace(request.Password))
        return Results.BadRequest(new { message = "Vui lòng nhập đầy đủ email và mật khẩu." });

    var user = await db.Users.FirstOrDefaultAsync(u => u.Email == email, ct);
    if (user is null || !PasswordHasher.Verify(request.Password, user.PasswordHash))
        return Results.Json(new { message = "Email hoặc mật khẩu không chính xác." }, statusCode: StatusCodes.Status401Unauthorized);

    var token = jwtService.GenerateToken(user);
    return Results.Ok(new AuthResponse(token, ToUserDto(user)));
})
.WithName("LoginUser")
.WithSummary("Đăng nhập bằng email và mật khẩu");

app.MapPost("/auth/google", async (
    GoogleAuthRequest request,
    TicketDbContext db,
    JwtTokenService jwtService,
    IOptions<GoogleAuthOptions> googleOpts,
    ILogger<Program> logger,
    CancellationToken ct) =>
{
    var opts = googleOpts.Value;
    string email;
    string fullName;
    string? avatarUrl = request.AvatarUrl;
    string subjectId;

    if (!string.IsNullOrWhiteSpace(opts.ClientId))
    {
        if (string.IsNullOrWhiteSpace(request.IdToken))
            return Results.BadRequest(new { message = "Thiếu mã xác thực từ Google." });

        try
        {
            var payload = await GoogleJsonWebSignature.ValidateAsync(
                request.IdToken,
                new GoogleJsonWebSignature.ValidationSettings
                {
                    Audience = [opts.ClientId]
                });

            email = payload.Email.Trim().ToLowerInvariant();
            fullName = string.IsNullOrWhiteSpace(payload.Name) ? email.Split('@')[0] : payload.Name.Trim();
            avatarUrl = payload.Picture;
            subjectId = payload.Subject;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Xác thực Google IdToken thất bại.");
            return Results.Json(new { message = "Phiên đăng nhập Google không hợp lệ hoặc đã hết hạn." }, statusCode: StatusCodes.Status401Unauthorized);
        }
    }
    else if (opts.AllowDevFallback)
    {
        var fallbackEmail = request.Email?.Trim().ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(fallbackEmail) || !fallbackEmail.Contains('@'))
        {
            fallbackEmail = "minhanh.google@gmail.com";
        }
        email = fallbackEmail;
        fullName = string.IsNullOrWhiteSpace(request.FullName)
            ? fallbackEmail.Split('@')[0]
            : request.FullName.Trim();
        subjectId = $"google-dev-{email}";
    }
    else
    {
        return Results.BadRequest(new { message = "Đăng nhập Google chưa được kích hoạt trên máy chủ." });
    }

    var user = await db.Users.FirstOrDefaultAsync(
        u => u.GoogleSubjectId == subjectId || u.Email == email,
        ct);

    if (user is null)
    {
        user = new UserAccount
        {
            Email = email,
            FullName = fullName,
            AvatarUrl = avatarUrl,
            GoogleSubjectId = subjectId,
            Role = "Customer",
            CreatedAt = DateTime.UtcNow
        };
        db.Users.Add(user);
    }
    else
    {
        if (string.IsNullOrWhiteSpace(user.GoogleSubjectId))
            user.GoogleSubjectId = subjectId;
        if (!string.IsNullOrWhiteSpace(avatarUrl))
            user.AvatarUrl = avatarUrl;
        if (!string.IsNullOrWhiteSpace(fullName) && string.IsNullOrWhiteSpace(user.FullName))
            user.FullName = fullName;
    }

    await db.SaveChangesAsync(ct);

    var token = jwtService.GenerateToken(user);
    return Results.Ok(new AuthResponse(token, ToUserDto(user)));
})
.WithName("GoogleLogin")
.WithSummary("Đăng nhập bằng Google Identity Services hoặc chế độ trải nghiệm nhanh");

app.MapGet("/auth/me", async (ClaimsPrincipal principal, TicketDbContext db, CancellationToken ct) =>
{
    var idClaim = principal.FindFirstValue(ClaimTypes.NameIdentifier) ?? principal.FindFirstValue("sub");
    if (!int.TryParse(idClaim, out var userId))
        return Results.Unauthorized();

    var user = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == userId, ct);
    return user is null ? Results.Unauthorized() : Results.Ok(ToUserDto(user));
})
.RequireAuthorization()
.WithName("GetCurrentUser")
.WithSummary("Lấy thông tin người dùng hiện tại từ JWT");

// ============================================================
// EVENTS & SEATS ENDPOINTS
// ============================================================

app.MapGet("/events", async (TicketDbContext db, CancellationToken ct) =>
{
    var events = await db.Events
        .AsNoTracking()
        .Include(e => e.Seats)
        .OrderBy(e => e.Id)
        .ToListAsync(ct);

    return Results.Ok(events.Select(e => ToEventDto(e)).ToList());
})
.WithName("GetEvents")
.WithSummary("Lấy danh sách tất cả sự kiện, hạng vé và số vé còn lại")
.Produces<List<EventDto>>(StatusCodes.Status200OK);

app.MapGet("/events/{id:int}", async (int id, TicketDbContext db, CancellationToken ct) =>
{
    var eventItem = await db.Events
        .AsNoTracking()
        .Include(e => e.Seats)
        .FirstOrDefaultAsync(e => e.Id == id, ct);

    return eventItem is null
        ? Results.NotFound(new { message = $"Không tìm thấy sự kiện với Id = {id}." })
        : Results.Ok(ToEventDto(eventItem));
})
.WithName("GetEventById")
.WithSummary("Lấy thông tin chi tiết một sự kiện")
.Produces<EventDto>(StatusCodes.Status200OK)
.Produces(StatusCodes.Status404NotFound);

app.MapGet("/events/{id:int}/seats", async (int id, TicketDbContext db, CancellationToken ct) =>
{
    var eventItem = await db.Events
        .AsNoTracking()
        .Include(e => e.Seats)
        .FirstOrDefaultAsync(e => e.Id == id, ct);

    if (eventItem is null)
        return Results.NotFound(new { message = $"Không tìm thấy sự kiện với Id = {id}." });

    var orderedSeats = eventItem.Seats
        .OrderByDescending(s => s.Price)
        .ThenBy(s => s.Id)
        .ToList();

    var tiers = SeatMapGenerator.BuildTierSummaries(orderedSeats);
    var seatDtos = orderedSeats
        .Select(s => new EventSeatDto(s.Id, s.EventId, s.SeatCode, s.RowLabel, s.Zone, s.Price, s.Status))
        .ToList();

    return Results.Ok(new EventSeatsResponse(
        eventItem.Id,
        eventItem.Name,
        eventItem.Venue,
        eventItem.EventDate,
        eventItem.TotalTickets,
        eventItem.AvailableTickets,
        tiers,
        seatDtos));
})
.WithName("GetEventSeats")
.WithSummary("Lấy sơ đồ ghế theo khu vực, giá vé và trạng thái ghế")
.Produces<EventSeatsResponse>(StatusCodes.Status200OK)
.Produces(StatusCodes.Status404NotFound);

app.MapPost("/events", async (CreateEventRequest request, TicketDbContext db, ILogger<Program> logger, CancellationToken ct) =>
{
    var name = request.Name?.Trim();
    var venue = !string.IsNullOrWhiteSpace(request.Venue) ? request.Venue.Trim() : request.Location?.Trim();
    var description = request.Description?.Trim() ?? string.Empty;
    var category = string.IsNullOrWhiteSpace(request.Category) ? "Âm nhạc" : request.Category.Trim();
    var imageUrl = string.IsNullOrWhiteSpace(request.ImageUrl) ? ResolveCategoryCover(category) : request.ImageUrl.Trim();

    if (string.IsNullOrWhiteSpace(name))
        return Results.BadRequest(new { message = "Tên sự kiện không được để trống." });
    if (name.Length > 200)
        return Results.BadRequest(new { message = "Tên sự kiện không được vượt quá 200 ký tự." });
    if (string.IsNullOrWhiteSpace(venue))
        return Results.BadRequest(new { message = "Địa điểm sự kiện không được để trống." });
    if (venue.Length > 300)
        return Results.BadRequest(new { message = "Địa điểm sự kiện không được vượt quá 300 ký tự." });
    if (description.Length > 1000)
        return Results.BadRequest(new { message = "Mô tả sự kiện không được vượt quá 1000 ký tự." });
    if (request.EventDate == default)
        return Results.BadRequest(new { message = "Ngày diễn ra sự kiện không hợp lệ." });

    var validTiers = (request.Tiers ?? [])
        .Where(t => !string.IsNullOrWhiteSpace(t.Zone) && t.Quantity > 0 && t.Price >= 0)
        .ToList();

    if (validTiers.Count == 0)
    {
        if (request.TotalTickets <= 0)
            return Results.BadRequest(new { message = "Tổng số vé hoặc cấu hình hạng vé phải lớn hơn 0." });

        var defaultPrice = request.DefaultPrice is >= 0 ? request.DefaultPrice.Value : 500_000m;
        validTiers.Add(new TicketTierInput("Phổ thông", defaultPrice, request.TotalTickets));
    }

    var seats = SeatMapGenerator.GenerateSeats(validTiers);
    var totalTickets = seats.Count;
    var minPrice = seats.Count > 0 ? seats.Min(s => s.Price) : 0m;

    var eventItem = new EventItem
    {
        Name = name,
        Description = description,
        Venue = venue,
        Category = category,
        ImageUrl = imageUrl,
        MinPrice = minPrice,
        EventDate = NormalizeUtc(request.EventDate),
        TotalTickets = totalTickets,
        AvailableTickets = totalTickets,
        CreatedAt = DateTime.UtcNow,
        Seats = seats
    };

    db.Events.Add(eventItem);
    await db.SaveChangesAsync(ct);

    logger.LogInformation(
        "Đã tạo sự kiện mới: EventId={EventId}, Name={Name}, TotalTickets={TotalTickets}",
        eventItem.Id,
        eventItem.Name,
        eventItem.TotalTickets);

    return Results.Created($"/events/{eventItem.Id}", ToEventDto(eventItem, seats));
})
.WithName("CreateEvent")
.WithSummary("Tạo sự kiện mới kèm cấu hình hạng vé và sơ đồ ghế tự động")
.Produces<EventDto>(StatusCodes.Status201Created)
.Produces(StatusCodes.Status400BadRequest);

app.MapPut("/events/{id:int}", async (int id, UpdateEventRequest request, TicketDbContext db, ILogger<Program> logger, CancellationToken ct) =>
{
    await using var transaction = await db.Database.BeginTransactionAsync(ct);

    var lockedEvents = await db.Events
        .FromSqlInterpolated(
            $"""
            SELECT *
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
            return Results.BadRequest(new { message = "Tên sự kiện phải khác rỗng và tối đa 200 ký tự." });
        eventItem.Name = name;
    }

    if (request.Description is not null)
    {
        var description = request.Description.Trim();
        if (description.Length > 1000)
            return Results.BadRequest(new { message = "Mô tả tối đa 1000 ký tự." });
        eventItem.Description = description;
    }

    var incomingVenue = request.Venue ?? request.Location;
    if (incomingVenue is not null)
    {
        var venue = incomingVenue.Trim();
        if (string.IsNullOrWhiteSpace(venue) || venue.Length > 300)
            return Results.BadRequest(new { message = "Địa điểm phải khác rỗng và tối đa 300 ký tự." });
        eventItem.Venue = venue;
    }

    if (!string.IsNullOrWhiteSpace(request.Category))
    {
        eventItem.Category = request.Category.Trim();
        if (string.IsNullOrWhiteSpace(request.ImageUrl))
            eventItem.ImageUrl = ResolveCategoryCover(eventItem.Category);
    }

    if (!string.IsNullOrWhiteSpace(request.ImageUrl))
        eventItem.ImageUrl = request.ImageUrl.Trim();

    if (request.EventDate.HasValue)
    {
        if (request.EventDate.Value == default)
            return Results.BadRequest(new { message = "Ngày diễn ra không hợp lệ." });
        eventItem.EventDate = NormalizeUtc(request.EventDate.Value);
    }

    var existingSeats = await db.EventSeats
        .Where(s => s.EventId == id)
        .OrderBy(s => s.Id)
        .ToListAsync(ct);

    if (request.Tiers is { Count: > 0 } && existingSeats.All(s => s.Status == SeatStatus.Available))
    {
        var validTiers = request.Tiers
            .Where(t => !string.IsNullOrWhiteSpace(t.Zone) && t.Quantity > 0 && t.Price >= 0)
            .ToList();

        if (validTiers.Count > 0)
        {
            db.EventSeats.RemoveRange(existingSeats);
            var rebuiltSeats = SeatMapGenerator.GenerateSeats(validTiers);
            foreach (var s in rebuiltSeats)
                s.EventId = id;
            db.EventSeats.AddRange(rebuiltSeats);
            existingSeats = rebuiltSeats;

            eventItem.TotalTickets = rebuiltSeats.Count;
            eventItem.AvailableTickets = rebuiltSeats.Count;
            eventItem.MinPrice = rebuiltSeats.Min(s => s.Price);
        }
    }
    else if (request.AddTickets.HasValue && request.AddTickets.Value != 0)
    {
        var newTotal = eventItem.TotalTickets + request.AddTickets.Value;
        var newAvailable = eventItem.AvailableTickets + request.AddTickets.Value;
        if (newTotal <= 0 || newAvailable < 0)
        {
            return Results.BadRequest(new
            {
                message = $"Không thể điều chỉnh {request.AddTickets.Value} vé vì tổng vé ({newTotal}) phải > 0 và vé còn lại ({newAvailable}) phải >= 0."
            });
        }

        if (request.AddTickets.Value > 0)
        {
            var baseZone = existingSeats.LastOrDefault()?.Zone ?? "Phổ thông";
            var basePrice = request.DefaultPrice ?? existingSeats.LastOrDefault()?.Price ?? (eventItem.MinPrice > 0 ? eventItem.MinPrice : 500_000m);
            var addedSeats = SeatMapGenerator.GenerateSeats(
                [new TicketTierInput(baseZone, basePrice, request.AddTickets.Value)],
                startIndexOffset: existingSeats.Count);
            foreach (var s in addedSeats)
            {
                s.EventId = id;
                existingSeats.Add(s);
            }
            db.EventSeats.AddRange(addedSeats);
        }

        eventItem.TotalTickets = newTotal;
        eventItem.AvailableTickets = newAvailable;
    }
    else if (request.TotalTickets.HasValue && request.AvailableTickets.HasValue)
    {
        if (request.TotalTickets.Value <= 0 || request.AvailableTickets.Value < 0 || request.AvailableTickets.Value > request.TotalTickets.Value)
        {
            return Results.BadRequest(new { message = "Tổng số vé phải > 0 và 0 <= vé còn lại <= tổng số vé." });
        }

        eventItem.TotalTickets = request.TotalTickets.Value;
        eventItem.AvailableTickets = request.AvailableTickets.Value;
    }
    else if (request.TotalTickets.HasValue)
    {
        if (request.TotalTickets.Value <= 0)
            return Results.BadRequest(new { message = "Tổng số vé phải lớn hơn 0." });

        var soldTickets = Math.Max(0, eventItem.TotalTickets - eventItem.AvailableTickets);
        if (request.TotalTickets.Value < soldTickets)
        {
            return Results.BadRequest(new
            {
                message = $"Tổng số vé ({request.TotalTickets.Value}) không thể nhỏ hơn số vé đã bán ({soldTickets})."
            });
        }

        var delta = request.TotalTickets.Value - eventItem.TotalTickets;
        if (delta > 0)
        {
            var baseZone = existingSeats.LastOrDefault()?.Zone ?? "Phổ thông";
            var basePrice = request.DefaultPrice ?? existingSeats.LastOrDefault()?.Price ?? (eventItem.MinPrice > 0 ? eventItem.MinPrice : 500_000m);
            var addedSeats = SeatMapGenerator.GenerateSeats(
                [new TicketTierInput(baseZone, basePrice, delta)],
                startIndexOffset: existingSeats.Count);
            foreach (var s in addedSeats)
            {
                s.EventId = id;
                existingSeats.Add(s);
            }
            db.EventSeats.AddRange(addedSeats);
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
                message = $"Vé còn lại phải nằm trong khoảng 0 đến {eventItem.TotalTickets}."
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

    return Results.Ok(ToEventDto(eventItem, existingSeats));
})
.WithName("UpdateEvent")
.WithSummary("Cập nhật thông tin hoặc cấu hình vé sự kiện")
.Produces<EventDto>(StatusCodes.Status200OK)
.Produces(StatusCodes.Status400BadRequest)
.Produces(StatusCodes.Status404NotFound);

// ============================================================
// COUPONS ENDPOINTS
// ============================================================

app.MapPost("/coupons/validate", async (ValidateCouponRequest request, TicketDbContext db, CancellationToken ct) =>
{
    var code = request.Code?.Trim().ToUpperInvariant();
    if (string.IsNullOrWhiteSpace(code))
    {
        return Results.BadRequest(new ValidateCouponResponse(
            false,
            string.Empty,
            "Vui lòng nhập mã giảm giá.",
            0,
            Math.Max(0, request.SubtotalAmount)));
    }

    var coupon = await db.Coupons
        .AsNoTracking()
        .FirstOrDefaultAsync(c => c.Code == code, ct);

    var (valid, message, discount, finalAmount) = CouponCalculator.Evaluate(coupon, request.SubtotalAmount);
    return Results.Ok(new ValidateCouponResponse(
        valid,
        coupon?.Code ?? code,
        message,
        discount,
        finalAmount,
        coupon?.Description));
})
.WithName("ValidateCoupon")
.WithSummary("Kiểm tra mã giảm giá và tính số tiền được giảm");

app.MapGet("/coupons", async (TicketDbContext db, CancellationToken ct) =>
{
    var coupons = await db.Coupons
        .AsNoTracking()
        .OrderByDescending(c => c.CreatedAt)
        .ToListAsync(ct);

    return Results.Ok(coupons.Select(ToCouponDto).ToList());
})
.WithName("GetCoupons")
.WithSummary("Lấy danh sách mã giảm giá");

app.MapPost("/coupons", async (CreateCouponRequest request, ClaimsPrincipal user, TicketDbContext db, CancellationToken ct) =>
{
    if (!user.IsInRole("Admin"))
        return Results.Forbid();

    var code = request.Code?.Trim().ToUpperInvariant();
    var description = request.Description?.Trim() ?? string.Empty;
    var type = string.Equals(request.DiscountType?.Trim(), "Fixed", StringComparison.OrdinalIgnoreCase) ? "Fixed" : "Percent";

    if (string.IsNullOrWhiteSpace(code) || code.Length < 3 || code.Length > 50)
        return Results.BadRequest(new { message = "Mã giảm giá phải từ 3 đến 50 ký tự." });
    if (request.DiscountValue <= 0)
        return Results.BadRequest(new { message = "Giá trị giảm phải lớn hơn 0." });
    if (type == "Percent" && request.DiscountValue > 100)
        return Results.BadRequest(new { message = "Phần trăm giảm giá tối đa là 100%." });

    var exists = await db.Coupons.AsNoTracking().AnyAsync(c => c.Code == code, ct);
    if (exists)
        return Results.Conflict(new { message = $"Mã giảm giá '{code}' đã tồn tại." });

    var coupon = new Coupon
    {
        Code = code,
        Description = string.IsNullOrWhiteSpace(description)
            ? (type == "Percent" ? $"Giảm {request.DiscountValue:N0}%" : $"Giảm {request.DiscountValue:N0}đ")
            : description,
        DiscountType = type,
        DiscountValue = request.DiscountValue,
        MinOrderAmount = Math.Max(0, request.MinOrderAmount),
        MaxDiscountAmount = request.MaxDiscountAmount,
        MaxUsage = request.MaxUsage,
        ExpiresAt = request.ExpiresAt.HasValue ? NormalizeUtc(request.ExpiresAt.Value) : null,
        IsActive = true,
        CreatedAt = DateTime.UtcNow
    };

    db.Coupons.Add(coupon);
    await db.SaveChangesAsync(ct);

    return Results.Created($"/coupons/{coupon.Id}", ToCouponDto(coupon));
})
.RequireAuthorization()
.WithName("CreateCoupon")
.WithSummary("Tạo mã giảm giá mới (Admin)");

app.MapPut("/coupons/{id:int}/toggle", async (int id, ClaimsPrincipal user, TicketDbContext db, CancellationToken ct) =>
{
    if (!user.IsInRole("Admin"))
        return Results.Forbid();

    var coupon = await db.Coupons.FirstOrDefaultAsync(c => c.Id == id, ct);
    if (coupon is null)
        return Results.NotFound(new { message = "Không tìm thấy mã giảm giá." });

    coupon.IsActive = !coupon.IsActive;
    await db.SaveChangesAsync(ct);
    return Results.Ok(ToCouponDto(coupon));
})
.RequireAuthorization()
.WithName("ToggleCoupon")
.WithSummary("Bật hoặc tạm ngưng mã giảm giá (Admin)");

// ============================================================
// BOOKINGS ENDPOINTS
// ============================================================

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
        return Results.BadRequest(new { message = "Mã chống trùng đơn vượt quá độ dài cho phép." });
    }

    if (idempotencyKey is not null)
    {
        var existing = await db.Bookings
            .AsNoTracking()
            .FirstOrDefaultAsync(b => b.IdempotencyKey == idempotencyKey, ct);

        if (existing is not null)
        {
            return Results.Accepted($"/bookings/{existing.Id}", new CreateBookingResponse(
                existing.Id,
                existing.Status,
                "Yêu cầu trùng khớp: trả về đơn đặt vé đã tạo trước đó.",
                existing.CorrelationId ?? correlationId,
                existing.IdempotencyKey,
                IsDuplicate: true,
                SeatCodes: existing.SeatCodes,
                SubtotalAmount: existing.SubtotalAmount,
                DiscountAmount: existing.DiscountAmount,
                TotalAmount: existing.TotalAmount));
        }
    }

    var authEmail = httpContext.User.FindFirstValue(ClaimTypes.Email);
    var authName = httpContext.User.FindFirstValue(ClaimTypes.Name);
    var authSub = httpContext.User.FindFirstValue(ClaimTypes.NameIdentifier);
    int? authUserAccountId = int.TryParse(authSub, out var uid) ? uid : null;

    var normalizedUserId = !string.IsNullOrWhiteSpace(authEmail)
        ? authEmail.Trim().ToLowerInvariant()
        : request.UserId?.Trim();

    if (string.IsNullOrWhiteSpace(normalizedUserId))
    {
        return Results.BadRequest(new { message = "Vui lòng đăng nhập hoặc cung cấp thông tin người đặt vé." });
    }

    var eventItem = await db.Events
        .AsNoTracking()
        .FirstOrDefaultAsync(e => e.Id == request.EventId, ct);

    if (eventItem is null)
    {
        return Results.NotFound(new { message = $"Không tìm thấy sự kiện với Id = {request.EventId}." });
    }

    var requestedSeatIds = (request.SeatIds ?? [])
        .Where(id => id > 0)
        .Distinct()
        .ToList();

    var requestedSeatCodes = (request.SeatCodes ?? [])
        .Where(c => !string.IsNullOrWhiteSpace(c))
        .Select(c => c.Trim().ToUpperInvariant())
        .Distinct()
        .ToList();

    List<EventSeat> selectedSeats = [];

    if (requestedSeatIds.Count > 0 || requestedSeatCodes.Count > 0)
    {
        if (requestedSeatIds.Count > 0)
        {
            selectedSeats = await db.EventSeats
                .AsNoTracking()
                .Where(s => s.EventId == request.EventId && requestedSeatIds.Contains(s.Id))
                .OrderBy(s => s.Id)
                .ToListAsync(ct);

            if (selectedSeats.Count != requestedSeatIds.Count)
                return Results.BadRequest(new { message = "Một hoặc nhiều ghế được chọn không hợp lệ cho sự kiện này." });
        }
        else
        {
            selectedSeats = await db.EventSeats
                .AsNoTracking()
                .Where(s => s.EventId == request.EventId && requestedSeatCodes.Contains(s.SeatCode.ToUpper()))
                .OrderBy(s => s.Id)
                .ToListAsync(ct);

            if (selectedSeats.Count != requestedSeatCodes.Count)
                return Results.BadRequest(new { message = "Một hoặc nhiều mã ghế được chọn không tồn tại." });
        }

        if (selectedSeats.Any(s => s.Status != SeatStatus.Available))
        {
            return Results.Conflict(new
            {
                message = "Một hoặc nhiều ghế bạn chọn vừa có người đặt trước. Vui lòng chọn ghế khác."
            });
        }
    }
    else if (request.Quantity <= 0)
    {
        return Results.BadRequest(new { message = "Vui lòng chọn ít nhất 1 ghế hoặc nhập số lượng vé hợp lệ." });
    }

    var quantity = selectedSeats.Count > 0 ? selectedSeats.Count : request.Quantity;
    var subtotal = selectedSeats.Count > 0
        ? selectedSeats.Sum(s => s.Price)
        : (eventItem.MinPrice > 0 ? eventItem.MinPrice : 500_000m) * quantity;
    var unitPrice = quantity > 0 ? Math.Round(subtotal / quantity, 0, MidpointRounding.AwayFromZero) : 0m;

    string? appliedCouponCode = null;
    decimal discountAmount = 0m;
    decimal totalAmount = subtotal;

    if (!string.IsNullOrWhiteSpace(request.CouponCode))
    {
        var code = request.CouponCode.Trim().ToUpperInvariant();
        var coupon = await db.Coupons.AsNoTracking().FirstOrDefaultAsync(c => c.Code == code, ct);
        var (valid, msg, discount, finalAmt) = CouponCalculator.Evaluate(coupon, subtotal);
        if (!valid)
            return Results.BadRequest(new { message = msg });

        appliedCouponCode = coupon!.Code;
        discountAmount = discount;
        totalAmount = finalAmt;
    }

    var paymentMethod = string.IsNullOrWhiteSpace(request.PaymentMethod) ? "VietQR" : request.PaymentMethod.Trim();
    var seatCodesStr = selectedSeats.Count > 0 ? string.Join(", ", selectedSeats.Select(s => s.SeatCode)) : null;
    var seatIdsList = selectedSeats.Select(s => s.Id).ToList();

    var booking = new Booking
    {
        Id = Guid.NewGuid(),
        EventId = request.EventId,
        UserId = normalizedUserId,
        UserAccountId = authUserAccountId,
        CustomerName = !string.IsNullOrWhiteSpace(request.CustomerName) ? request.CustomerName.Trim() : authName ?? normalizedUserId,
        CustomerEmail = !string.IsNullOrWhiteSpace(request.CustomerEmail) ? request.CustomerEmail.Trim() : authEmail ?? (normalizedUserId.Contains('@') ? normalizedUserId : null),
        Quantity = quantity,
        SeatCodes = seatCodesStr,
        SeatIdsJson = seatIdsList.Count > 0 ? JsonSerializer.Serialize(seatIdsList) : null,
        UnitPrice = unitPrice,
        SubtotalAmount = subtotal,
        DiscountAmount = discountAmount,
        TotalAmount = totalAmount,
        CouponCode = appliedCouponCode,
        PaymentMethod = paymentMethod,
        PaymentStatus = "Unpaid",
        Status = BookingStatus.Pending,
        Note = "Đang xác nhận giữ ghế của bạn...",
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
            return Results.Accepted($"/bookings/{concurrentExisting.Id}", new CreateBookingResponse(
                concurrentExisting.Id,
                concurrentExisting.Status,
                "Yêu cầu trùng khớp: trả về đơn đặt vé đã tạo trước đó.",
                concurrentExisting.CorrelationId ?? correlationId,
                concurrentExisting.IdempotencyKey,
                IsDuplicate: true,
                SeatCodes: concurrentExisting.SeatCodes,
                SubtotalAmount: concurrentExisting.SubtotalAmount,
                DiscountAmount: concurrentExisting.DiscountAmount,
                TotalAmount: concurrentExisting.TotalAmount));
        }

        throw;
    }

    logger.LogInformation(
        "Đã tiếp nhận đơn đặt vé: BookingId={BookingId}, EventId={EventId}, Seats={SeatCodes}, Total={TotalAmount}, CorrelationId={CorrelationId}",
        booking.Id,
        booking.EventId,
        booking.SeatCodes ?? $"(qty:{booking.Quantity})",
        booking.TotalAmount,
        correlationId);

    var message = new BookingRequestedMessage(
        booking.Id,
        booking.EventId,
        booking.UserId,
        booking.Quantity,
        correlationId,
        seatIdsList.Count > 0 ? seatIdsList : null,
        appliedCouponCode);

    try
    {
        await publisher.PublishBookingRequestedAsync(message, ct);
    }
    catch (Exception ex)
    {
        logger.LogError(ex, "Lỗi khi gửi BookingId={BookingId} vào RabbitMQ.", booking.Id);

        booking.Status = BookingStatus.Rejected;
        booking.Note = "Hệ thống đặt vé đang bận. Vui lòng thử lại sau ít phút.";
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
            title: "Dịch vụ tạm gián đoạn",
            detail: "Không thể chuyển yêu cầu đặt vé vào hàng đợi xử lý. Vui lòng thử lại sau.",
            statusCode: StatusCodes.Status503ServiceUnavailable);
    }

    var response = new CreateBookingResponse(
        booking.Id,
        BookingStatus.Pending,
        "Yêu cầu đặt vé đang được hệ thống xác nhận.",
        correlationId,
        idempotencyKey,
        IsDuplicate: false,
        SeatCodes: booking.SeatCodes,
        SubtotalAmount: booking.SubtotalAmount,
        DiscountAmount: booking.DiscountAmount,
        TotalAmount: booking.TotalAmount);

    return Results.Accepted($"/bookings/{booking.Id}", response);
})
.WithName("CreateBooking")
.WithSummary("Tạo đơn đặt vé mới (hỗ trợ chọn ghế, mã giảm giá, thanh toán và Idempotency-Key)")
.Produces<CreateBookingResponse>(StatusCodes.Status202Accepted)
.Produces(StatusCodes.Status400BadRequest)
.Produces(StatusCodes.Status404NotFound)
.Produces(StatusCodes.Status409Conflict)
.Produces(StatusCodes.Status503ServiceUnavailable);

app.MapGet("/bookings", async (string? status, TicketDbContext db, CancellationToken ct) =>
{
    var query = db.Bookings
        .AsNoTracking()
        .Include(b => b.Event)
        .AsQueryable();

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
        .ToListAsync(ct);

    return Results.Ok(bookings.Select(ToBookingDto).ToList());
})
.WithName("GetBookings")
.WithSummary("Lấy toàn bộ đơn đặt vé cho Admin")
.Produces<List<BookingDto>>(StatusCodes.Status200OK)
.Produces(StatusCodes.Status400BadRequest);

app.MapGet("/bookings/{id:guid}", async (Guid id, TicketDbContext db, CancellationToken ct) =>
{
    var booking = await db.Bookings
        .AsNoTracking()
        .Include(b => b.Event)
        .FirstOrDefaultAsync(b => b.Id == id, ct);

    return booking is null
        ? Results.NotFound(new { message = $"Không tìm thấy đơn đặt vé với mã {id}." })
        : Results.Ok(ToBookingDto(booking));
})
.WithName("GetBookingById")
.WithSummary("Tra cứu trạng thái một đơn đặt vé")
.Produces<BookingDto>(StatusCodes.Status200OK)
.Produces(StatusCodes.Status404NotFound);

app.MapGet("/users/{userId}/bookings", async (string userId, TicketDbContext db, CancellationToken ct) =>
{
    if (string.IsNullOrWhiteSpace(userId))
        return Results.BadRequest(new { message = "UserId không được để trống." });

    var normalizedUserId = userId.Trim();
    var lower = normalizedUserId.ToLowerInvariant();

    var bookings = await db.Bookings
        .AsNoTracking()
        .Include(b => b.Event)
        .Where(b => b.UserId == normalizedUserId || b.UserId.ToLower() == lower || (b.CustomerEmail != null && b.CustomerEmail.ToLower() == lower))
        .OrderByDescending(b => b.CreatedAt)
        .ToListAsync(ct);

    return Results.Ok(bookings.Select(ToBookingDto).ToList());
})
.WithName("GetUserBookings")
.WithSummary("Tra cứu danh sách đơn đặt vé của một người dùng")
.Produces<List<BookingDto>>(StatusCodes.Status200OK);

app.MapGet("/my/bookings", async (ClaimsPrincipal principal, TicketDbContext db, CancellationToken ct) =>
{
    var email = principal.FindFirstValue(ClaimTypes.Email)?.Trim().ToLowerInvariant();
    var sub = principal.FindFirstValue(ClaimTypes.NameIdentifier);
    int? accountId = int.TryParse(sub, out var parsed) ? parsed : null;

    var bookings = await db.Bookings
        .AsNoTracking()
        .Include(b => b.Event)
        .Where(b =>
            (accountId.HasValue && b.UserAccountId == accountId.Value) ||
            (!string.IsNullOrEmpty(email) && (b.UserId.ToLower() == email || (b.CustomerEmail != null && b.CustomerEmail.ToLower() == email))))
        .OrderByDescending(b => b.CreatedAt)
        .ToListAsync(ct);

    return Results.Ok(bookings.Select(ToBookingDto).ToList());
})
.RequireAuthorization()
.WithName("GetMyBookings")
.WithSummary("Tra cứu danh sách vé của tài khoản đang đăng nhập");

// ============================================================
// HEALTH & SIGNALR HUB
// ============================================================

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

app.MapHub<TicketHub>("/realtime/tickets");

app.Run();
