using System.Security.Claims;
using System.Text;
using ApexFutures.Data.Models;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace ApexFutures.Services;

public sealed class JwtTokenService(string secret)
{
    public const string Issuer = "ApexFutures";
    public const string Audience = "ApexFutures.Terminal";

    private readonly SymmetricSecurityKey _key = new(Encoding.UTF8.GetBytes(secret));

    public string Create(User user, TimeSpan lifetime)
    {
        var descriptor = new SecurityTokenDescriptor
        {
            Subject = new ClaimsIdentity(new[]
            {
                new Claim("sub", user.Id.ToString()),
                new Claim("username", user.Username)
            }),
            Issuer = Issuer,
            Audience = Audience,
            Expires = DateTime.UtcNow.Add(lifetime),
            SigningCredentials = new SigningCredentials(_key, SecurityAlgorithms.HmacSha256)
        };

        return new JsonWebTokenHandler().CreateToken(descriptor);
    }
}
