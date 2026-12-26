using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.Tokens;

namespace Transfer.Infrastructure.Authentication;

public static class AuthenticationDependencyInjection
{
    public static IServiceCollection AddJwtAuthentication(this IServiceCollection services,
        IConfiguration configuration, bool isDevelopment = false)
    {
        var localKey = configuration["Jwt:DevelopmentSigningKey"];
        var authority = configuration["Jwt:Authority"];
        var audience = configuration["Jwt:Audience"];
        var issuer = configuration["Jwt:Issuer"];

        if (localKey is not null &&
            (!isDevelopment || !string.IsNullOrEmpty(authority) || Encoding.UTF8.GetByteCount(localKey) < 32 ||
             string.IsNullOrWhiteSpace(audience) || string.IsNullOrWhiteSpace(issuer)))
            throw new InvalidOperationException("Development JWT requires Development environment, issuer, audience and a signing key of at least 32 bytes, without Authority.");

        services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
            .AddJwtBearer(options =>
            {
                options.MapInboundClaims = false;
                if (localKey is null)
                {
                    options.Authority = authority;
                    options.Audience = audience;
                    return;
                }

                options.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidIssuer = issuer,
                    ValidAudience = audience,
                    IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(localKey)),
                    ValidateIssuer = true,
                    ValidateAudience = true,
                    ValidateIssuerSigningKey = true,
                    ValidateLifetime = true,
                    RequireExpirationTime = true,
                    RequireSignedTokens = true,
                    ValidAlgorithms = [SecurityAlgorithms.HmacSha256],
                    ClockSkew = TimeSpan.Zero
                };
            });

        return services;
    }
}
