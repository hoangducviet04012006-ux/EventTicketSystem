using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using Contracts;
using Microsoft.IdentityModel.Tokens;

namespace TicketApi.Services;

public sealed class JwtOptions
{
    public const string SectionName = "Jwt";
    public string Secret { get; set; } = "TicketFlow-Super-Secret-Signing-Key-2026-Vietnam-Events!";
    public string Issuer { get; set; } = "TicketFlow";
    public string Audience { get; set; } = "TicketFlowClients";
    public int ExpiryHours { get; set; } = 24;
}

public sealed class GoogleAuthOptions
{
    public const string SectionName = "Google";
    public string? ClientId { get; set; }
    public bool AllowDevFallback { get; set; } = true;
}

public sealed class JwtTokenService(IConfiguration configuration)
{
    public string GenerateToken(UserAccount user)
    {
        var opts = configuration.GetSection(JwtOptions.SectionName).Get<JwtOptions>() ?? new JwtOptions();
        var secret = string.IsNullOrWhiteSpace(opts.Secret) || opts.Secret.Length < 32
            ? "TicketFlow-Super-Secret-Signing-Key-2026-Vietnam-Events!"
            : opts.Secret;

        var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(secret));
        var credentials = new SigningCredentials(key, SecurityAlgorithms.HmacSha256);

        var claims = new List<Claim>
        {
            new(JwtRegisteredClaimNames.Sub, user.Id.ToString()),
            new(ClaimTypes.NameIdentifier, user.Id.ToString()),
            new(ClaimTypes.Email, user.Email),
            new(ClaimTypes.Name, user.FullName),
            new(ClaimTypes.Role, user.Role)
        };

        var token = new JwtSecurityToken(
            issuer: opts.Issuer,
            audience: opts.Audience,
            claims: claims,
            expires: DateTime.UtcNow.AddHours(Math.Max(1, opts.ExpiryHours)),
            signingCredentials: credentials);

        return new JwtSecurityTokenHandler().WriteToken(token);
    }

    public static SymmetricSecurityKey ResolveSigningKey(IConfiguration configuration)
    {
        var secret = configuration["Jwt:Secret"];
        if (string.IsNullOrWhiteSpace(secret) || secret.Length < 32)
            secret = "TicketFlow-Super-Secret-Signing-Key-2026-Vietnam-Events!";
        return new SymmetricSecurityKey(Encoding.UTF8.GetBytes(secret));
    }
}

