using System.IdentityModel.Tokens.Jwt;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using RobotMissionMS.Business.Features.Auth.Configuration;
using RobotMissionMS.Business.Features.Auth.Security;
using RobotMissionMS.Business.Features.Auth.Services;
using RobotMissionMS.Api.Authorization;
using RobotMissionMS.Api.Contracts;
using RobotMissionMS.DataAccess.Entities;
using RobotMissionMS.DataAccess.Persistence;
using RobotMissionMS.DataAccess.Repositories.Implementations;
using RobotMissionMS.DataAccess.Repositories.Interfaces;

namespace RobotMissionMS.Api.Extensions;

public static class AuthServiceCollectionExtensions
{
    /// <summary>
    /// Binds and validates authentication settings when the host starts. The JWT
    /// signing key must be supplied through User Secrets or environment variables.
    /// </summary>
    public static IServiceCollection AddAuthConfiguration(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        services.AddOptions<JwtOptions>()
            .Bind(configuration.GetSection(JwtOptions.SectionName))
            .ValidateDataAnnotations()
            .ValidateOnStart();
        services.AddOptions<AuthOptions>()
            .Bind(configuration.GetSection(AuthOptions.SectionName))
            .ValidateDataAnnotations()
            .ValidateOnStart();

        return services;
    }

    /// <summary>
    /// Configures bearer authentication from the already validated Jwt options.
    /// Claims retain the names issued by JwtAccessTokenIssuer: sub, name, role,
    /// sid, jti and iat.
    /// </summary>
    public static IServiceCollection AddJwtBearerAuthentication(this IServiceCollection services)
    {
        services.AddAuthorization(options =>
        {
            options.AddPolicy(AuthPolicies.AdminOnly, policy =>
                policy.RequireAuthenticatedUser().RequireRole("ADMIN"));
            options.AddPolicy(AuthPolicies.OperatorOnly, policy =>
                policy.RequireAuthenticatedUser().RequireRole("OPERATOR"));
            options.AddPolicy(AuthPolicies.OperatorOrAdmin, policy =>
                policy.RequireAuthenticatedUser().RequireRole("OPERATOR", "ADMIN"));
            options.AddPolicy(AuthPolicies.OperationsRead, policy =>
                policy.RequireAuthenticatedUser().RequireRole("OPERATOR", "SUPERVISOR", "ADMIN"));
            options.AddPolicy(AuthPolicies.SupervisorOnly, policy =>
                policy.RequireAuthenticatedUser().RequireRole("SUPERVISOR"));
            options.AddPolicy(AuthPolicies.SupervisorOrAdmin, policy =>
                policy.RequireAuthenticatedUser().RequireRole("SUPERVISOR", "ADMIN"));
        });
        services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
            .AddJwtBearer();
        services.AddScoped<IClaimsTransformation, CurrentUserClaimsTransformation>();
        services.AddOptions<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme)
            .Configure<IOptions<JwtOptions>>((bearer, jwtOptions) =>
            {
                var settings = jwtOptions.Value;
                bearer.MapInboundClaims = false;
                bearer.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidateIssuerSigningKey = true,
                    IssuerSigningKey = new SymmetricSecurityKey(Convert.FromBase64String(settings.SigningKey)),
                    RequireSignedTokens = true,
                    ValidAlgorithms = [SecurityAlgorithms.HmacSha256],
                    ValidateIssuer = true,
                    ValidIssuer = settings.Issuer,
                    ValidateAudience = true,
                    ValidAudience = settings.Audience,
                    ValidateLifetime = true,
                    RequireExpirationTime = true,
                    ClockSkew = TimeSpan.FromSeconds(30),
                    NameClaimType = "name",
                    RoleClaimType = "role"
                };
                bearer.Events = new JwtBearerEvents
                {
                    OnMessageReceived = context =>
                    {
                        if (context.HttpContext.Request.Path.StartsWithSegments("/hubs/ops"))
                            context.Token = context.Request.Query["access_token"];
                        return Task.CompletedTask;
                    },
                    OnTokenValidated = async context =>
                    {
                        var subject = context.Principal?.FindFirst(JwtRegisteredClaimNames.Sub)?.Value;
                        if (!Guid.TryParse(subject, out var userId))
                        {
                            context.Fail("The token subject is invalid.");
                            return;
                        }

                        var db = context.HttpContext.RequestServices.GetRequiredService<RobotMissionDbContext>();
                        // A locked account is stopped later with 403 ACCOUNT_LOCKED.
                        var user = await db.Users.AsNoTracking().Where(x => x.Id == userId && x.DeletedAt == null)
                            .Select(x => new { x.IsActive, x.MustChangePassword }).SingleOrDefaultAsync(context.HttpContext.RequestAborted);
                        if (user is null)
                        {
                            context.Fail("The user no longer exists.");
                            return;
                        }
                        // Logged out = the session (claim sid) has no live refresh token: the access token stops at once,
                        // not 30 minutes later. Locked or must-change-password users keep their own 403 answers instead.
                        if (!user.IsActive || user.MustChangePassword) return;
                        var sid = context.Principal?.FindFirst("sid")?.Value;
                        var now = DateTime.UtcNow;
                        if (!Guid.TryParse(sid, out var familyId) || !await db.RefreshTokens.AsNoTracking().AnyAsync(
                                x => x.FamilyId == familyId && x.UserId == userId && x.RevokedAt == null && x.ExpiresAt > now,
                                context.HttpContext.RequestAborted))
                            context.Fail("The session was logged out.");
                    },
                    OnChallenge = context =>
                    {
                        context.HandleResponse();
                        return context.Response.HasStarted ? Task.CompletedTask : FrontendProblems.Unauthenticated.WriteAsync(context.HttpContext);
                    },
                    OnForbidden = context =>
                        FrontendProblems.Forbidden(context.HttpContext.User.FindFirst("role")?.Value).WriteAsync(context.HttpContext)
                };
            });

        return services;
    }

    /// <summary>
    /// Registers Auth dependencies. The host must register RobotMissionDbContext
    /// and call AddAuthConfiguration before resolving Auth services.
    /// </summary>
    public static IServiceCollection AddAuthServices(this IServiceCollection services)
    {
        services.AddOptions();
        services.TryAddSingleton<TimeProvider>(TimeProvider.System);

        // Repository and service share the request's scoped DbContext.
        services.AddScoped<IAuthRepository, AuthRepository>();
        services.AddScoped<IAuthService, AuthService>();
        services.AddScoped<IPasswordHasher<User>, PasswordHasher<User>>();
        services.AddScoped<IPasswordService, PasswordService>();
        services.AddScoped<IAccessTokenIssuer, JwtAccessTokenIssuer>();
        services.AddScoped<IRefreshTokenGenerator, RefreshTokenGenerator>();
        services.AddSingleton<ITemporaryPasswordGenerator, TemporaryPasswordGenerator>();

        return services;
    }
}
