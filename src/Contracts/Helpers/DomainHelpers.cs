using System.Security.Cryptography;
using System.Text;

namespace Contracts.Helpers;

public static class PasswordHasher
{
    private const int SaltSize = 16;
    private const int KeySize = 32;
    private const int Iterations = 100_000;

    public static string Hash(string password)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(password);
        var salt = RandomNumberGenerator.GetBytes(SaltSize);
        var hash = Rfc2898DeriveBytes.Pbkdf2(password, salt, Iterations, HashAlgorithmName.SHA256, KeySize);
        return $"v1.{Convert.ToBase64String(salt)}.{Convert.ToBase64String(hash)}";
    }

    public static bool Verify(string password, string? storedHash)
    {
        if (string.IsNullOrWhiteSpace(password) || string.IsNullOrWhiteSpace(storedHash))
            return false;

        var parts = storedHash.Split('.');
        if (parts.Length != 3 || parts[0] != "v1")
            return false;

        try
        {
            var salt = Convert.FromBase64String(parts[1]);
            var expectedHash = Convert.FromBase64String(parts[2]);
            var actualHash = Rfc2898DeriveBytes.Pbkdf2(password, salt, Iterations, HashAlgorithmName.SHA256, expectedHash.Length);
            return CryptographicOperations.FixedTimeEquals(actualHash, expectedHash);
        }
        catch
        {
            return false;
        }
    }
}

public static class SeatMapGenerator
{
    public static List<EventSeat> GenerateSeats(
        IEnumerable<TicketTierInput> tiers,
        bool markAllSold = false,
        IReadOnlySet<string>? preSoldSeatCodes = null,
        int startIndexOffset = 0)
    {
        var seats = new List<EventSeat>();
        var usedCodes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var tier in tiers)
        {
            if (tier.Quantity <= 0)
                continue;

            var zone = string.IsNullOrWhiteSpace(tier.Zone) ? "Phổ thông" : tier.Zone.Trim();
            var prefix = ResolvePrefix(zone);
            var price = Math.Max(0, tier.Price);

            for (var i = 1; i <= tier.Quantity; i++)
            {
                var seq = startIndexOffset + i;
                var code = $"{prefix}-{seq}";
                while (!usedCodes.Add(code))
                {
                    seq++;
                    code = $"{prefix}-{seq}";
                }

                var rowIndex = (i - 1) / 8 + 1;
                var rowLabel = tier.Quantity <= 10 ? prefix : $"{prefix}{rowIndex}";
                var isSold = markAllSold || (preSoldSeatCodes is not null && preSoldSeatCodes.Contains(code));

                seats.Add(new EventSeat
                {
                    SeatCode = code,
                    RowLabel = rowLabel,
                    Zone = zone,
                    Price = price,
                    Status = isSold ? SeatStatus.Sold : SeatStatus.Available
                });
            }
        }

        return seats;
    }

    public static List<TicketTierSummaryDto> BuildTierSummaries(IEnumerable<EventSeat> seats)
    {
        return seats
            .GroupBy(s => new { s.Zone, s.Price })
            .Select(g => new TicketTierSummaryDto(
                g.Key.Zone,
                g.Key.Price,
                g.Count(),
                g.Count(s => s.Status == SeatStatus.Available)))
            .OrderByDescending(t => t.Price)
            .ThenBy(t => t.Zone)
            .ToList();
    }

    private static string ResolvePrefix(string zone)
    {
        var lower = zone.Trim().ToLowerInvariant();
        if (lower.Contains("svip")) return "SVIP";
        if (lower.Contains("vip")) return "VIP";
        if (lower.Contains("hạng a") || lower == "a") return "A";
        if (lower.Contains("hạng b") || lower == "b") return "B";
        if (lower.Contains("hạng c") || lower == "c") return "C";
        if (lower.Contains("hàng đầu")) return "HD";
        if (lower.Contains("phổ thông")) return "PT";
        if (lower.Contains("tiêu chuẩn")) return "TC";
        if (lower == "ga" || lower.Contains("general")) return "GA";
        if (lower.Contains("người lớn")) return "NL";
        if (lower.Contains("sinh viên")) return "SV";
        if (lower.Contains("marathon") || lower.Contains("bib")) return "BIB";

        var sb = new StringBuilder();
        foreach (var ch in zone.ToUpperInvariant())
        {
            if (char.IsLetterOrDigit(ch) && ch <= 'Z')
                sb.Append(ch);
            if (sb.Length >= 4)
                break;
        }
        return sb.Length > 0 ? sb.ToString() : "VE";
    }
}

public static class CouponCalculator
{
    public static (bool Valid, string Message, decimal DiscountAmount, decimal FinalAmount) Evaluate(
        Coupon? coupon,
        decimal subtotal,
        DateTime? nowUtc = null)
    {
        var cleanSubtotal = Math.Max(0, subtotal);
        var now = nowUtc ?? DateTime.UtcNow;

        if (coupon is null)
            return (false, "Mã giảm giá không tồn tại.", 0, cleanSubtotal);

        if (!coupon.IsActive)
            return (false, "Mã giảm giá hiện đang tạm ngưng áp dụng.", 0, cleanSubtotal);

        if (coupon.ExpiresAt.HasValue && coupon.ExpiresAt.Value < now)
            return (false, "Mã giảm giá đã hết hạn sử dụng.", 0, cleanSubtotal);

        if (coupon.MaxUsage.HasValue && coupon.UsageCount >= coupon.MaxUsage.Value)
            return (false, "Mã giảm giá đã hết lượt sử dụng.", 0, cleanSubtotal);

        if (cleanSubtotal < coupon.MinOrderAmount)
        {
            return (
                false,
                $"Đơn hàng tối thiểu {coupon.MinOrderAmount:N0}đ mới áp dụng được mã {coupon.Code}.",
                0,
                cleanSubtotal);
        }

        decimal discount;
        if (string.Equals(coupon.DiscountType, "Percent", StringComparison.OrdinalIgnoreCase))
        {
            discount = Math.Round(cleanSubtotal * coupon.DiscountValue / 100m, 0, MidpointRounding.AwayFromZero);
            if (coupon.MaxDiscountAmount.HasValue && discount > coupon.MaxDiscountAmount.Value)
                discount = coupon.MaxDiscountAmount.Value;
        }
        else
        {
            discount = coupon.DiscountValue;
        }

        discount = Math.Clamp(discount, 0, cleanSubtotal);
        var finalAmount = cleanSubtotal - discount;
        return (true, $"Áp dụng mã {coupon.Code} thành công (-{discount:N0}đ).", discount, finalAmount);
    }
}

