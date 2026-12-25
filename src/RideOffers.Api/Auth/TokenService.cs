using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using Microsoft.IdentityModel.Tokens;

namespace RideOffers.Api.Auth;

public static class ClaimNames
{
    public const string TenantId = "tenant_id";
    public const string DriverId = "driver_id";
    public const string Role = "role";

    public const string Operator = "operator";
    public const string Driver = "driver";
}

/// <summary>
/// Mints the symmetric-key JWTs used by this service. In production these would come
/// from a real identity provider; here they are only a stand-in so the API can be
/// exercised end to end.
/// </summary>
public sealed class TokenService
{
    private readonly SymmetricSecurityKey _key;
    private readonly string _issuer;
    private readonly string _audience;
    private readonly TimeSpan _lifetime;

    public TokenService(IConfiguration configuration)
    {
        var section = configuration.GetSection("Auth");
        var key = section["Key"]
            ?? throw new InvalidOperationException("Auth:Key is required.");
        _key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(key));
        _issuer = section["Issuer"] ?? "resq-rides";
        _audience = section["Audience"] ?? "resq-rides";
        _lifetime = TimeSpan.FromHours(
            section.GetValue("TokenLifetimeHours", 8));
    }

    public string CreateToken(string role, Guid tenantId, Guid? driverId, DateTimeOffset now)
    {
        var claims = new List<Claim>
        {
            new(ClaimNames.Role, role),
            new(ClaimNames.TenantId, tenantId.ToString())
        };
        if (driverId is { } id)
        {
            claims.Add(new Claim(ClaimNames.DriverId, id.ToString()));
        }

        var token = new JwtSecurityToken(
            issuer: _issuer,
            audience: _audience,
            claims: claims,
            notBefore: now.UtcDateTime,
            expires: now.Add(_lifetime).UtcDateTime,
            signingCredentials: new SigningCredentials(_key, SecurityAlgorithms.HmacSha256));

        return new JwtSecurityTokenHandler().WriteToken(token);
    }
}
