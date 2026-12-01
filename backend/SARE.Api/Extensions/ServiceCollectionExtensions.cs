using System.Text;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using Microsoft.OpenApi;
using SARE.Api.Services;
using SARE.Application.Common;
using SARE.Application.Common.Interfaces;
using SARE.Application.Common.Interfaces.Payments;
using SARE.Infrastructure.Authentication;
using SARE.Api.Authorization;
using SARE.Api.Middlewares;
using SARE.Domain.Users;

namespace SARE.Api.Extensions;

public static class ServiceCollectionExtensions
{
    private const string DefaultDevJwtSecret = "sare_super_secret_jwt_key_which_should_be_long_and_secure_2026!";
    private const string DefaultDevTransferSecret = "sare_dev_transfer_inbox_secret_2026!";

    public static IServiceCollection AddApiServices(
        this IServiceCollection services,
        IConfiguration configuration,
        IHostEnvironment environment)
    {
        if (environment.IsProduction())
        {
            ValidateProductionSecrets(configuration);
        }
        services.AddHttpContextAccessor();
        services.AddScoped<ICurrentUserService, CurrentUserService>();
        services.AddScoped<CartNotificationService>();
        services.AddScoped<ICartNotificationService>(sp => sp.GetRequiredService<CartNotificationService>());
        services.AddScoped<IPaymentNotificationService>(sp => sp.GetRequiredService<CartNotificationService>());
        services.AddSingleton<CartRegistrationGate>();
        services.AddSingleton<HardwarePresenceBackgroundService>();
        services.AddHostedService(sp => sp.GetRequiredService<HardwarePresenceBackgroundService>());
        services.AddScoped<IShelfNotificationService, ShelfNotificationService>();
        services.AddSingleton<ShelfRegistrationGate>();
        services.AddDistributedMemoryCache();
        services.AddHostedService<ShelfCorrelationWorker>();
        services.AddHostedService<ShelfMaintenanceBackgroundService>();
        services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.AddPolicy("ShelfHardwareTelemetry", httpContext =>
            {
                var limit = httpContext.RequestServices.GetRequiredService<IOptions<ShelfOptions>>().Value.TelemetryRateLimitPerMinute;
                if (limit <= 0)
                    return RateLimitPartition.GetNoLimiter("disabled");

                var shelfId = httpContext.Request.RouteValues["shelfId"]?.ToString() ?? "unknown";
                var remoteIp = httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
                return RateLimitPartition.GetFixedWindowLimiter(
                    partitionKey: $"{shelfId}:{remoteIp}",
                    factory: _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = limit,
                        Window = TimeSpan.FromMinutes(1),
                        QueueLimit = 0,
                        AutoReplenishment = true
                    });
            });
            options.AddPolicy("CartHardwareTelemetry", httpContext =>
            {
                var limit = httpContext.RequestServices.GetRequiredService<IConfiguration>()
                    .GetValue<int?>("CartFleet:TelemetryRateLimitPerMinute") ?? 60;
                if (limit <= 0)
                    return RateLimitPartition.GetNoLimiter("disabled");

                var cartId = httpContext.Request.RouteValues["cartId"]?.ToString() ?? "unknown";
                var remoteIp = httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
                return RateLimitPartition.GetFixedWindowLimiter(
                    partitionKey: $"{cartId}:{remoteIp}",
                    factory: _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = limit,
                        Window = TimeSpan.FromMinutes(1),
                        QueueLimit = 0,
                        AutoReplenishment = true
                    });
            });
            options.AddPolicy("AuthRateLimit", httpContext =>
            {
                var limit = httpContext.RequestServices.GetRequiredService<IConfiguration>()
                    .GetValue<int?>("Auth:RateLimitPerMinute") ?? 20;
                if (limit <= 0)
                    return RateLimitPartition.GetNoLimiter("disabled");

                var remoteIp = httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
                return RateLimitPartition.GetFixedWindowLimiter(
                    partitionKey: remoteIp,
                    factory: _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = limit,
                        Window = TimeSpan.FromMinutes(1),
                        QueueLimit = 0,
                        AutoReplenishment = true
                    });
            });
        });

        services.AddControllers();
        services.AddProblemDetails();
        services.AddExceptionHandler<GlobalExceptionHandler>();
        services.AddSignalR()
            .AddHubOptions<SARE.Api.Hubs.CartHub>(options => options.MaximumReceiveMessageSize = 256 * 1024)
            .AddHubOptions<SARE.Api.Hubs.ShelfHub>(options => options.MaximumReceiveMessageSize = 256 * 1024);

        var allowedOrigins = configuration.GetSection("Cors:AllowedOrigins").Get<string[]>()?
            .Where(origin => !string.IsNullOrWhiteSpace(origin))
            .Select(origin => origin.Trim().TrimEnd('/'))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray() ?? [];

        services.AddCors(options =>
        {
            options.AddPolicy("ConfiguredCors", policy =>
            {
                if (allowedOrigins.Length > 0)
                {
                    policy.WithOrigins(allowedOrigins)
                          .AllowAnyMethod()
                          .AllowAnyHeader()
                          .AllowCredentials();
                }
                else if (!environment.IsProduction())
                {
                    policy.SetIsOriginAllowed(_ => true)
                          .AllowAnyMethod()
                          .AllowAnyHeader()
                          .AllowCredentials();
                }
            });
        });

        services.AddJwtAuthentication(configuration);
        services.AddSwaggerDocumentation();

        return services;
    }

    private static void ValidateProductionSecrets(IConfiguration configuration)
    {
        var jwtSecret = configuration["Jwt:SecretKey"];
        if (string.IsNullOrWhiteSpace(jwtSecret)
            || jwtSecret.Length < 32
            || string.Equals(jwtSecret, DefaultDevJwtSecret, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "Production requires a unique Jwt:SecretKey of at least 32 characters (do not use the default development secret).");
        }

        var transferSecret = configuration["Payments:TransferInboxSecret"];
        if (string.Equals(transferSecret, DefaultDevTransferSecret, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "Production must override Payments:TransferInboxSecret (do not use the default development secret).");
        }
    }

    private static IServiceCollection AddJwtAuthentication(this IServiceCollection services, IConfiguration configuration)
    {
        var jwtSection = configuration.GetSection(JwtOptions.SectionName);
        var secretKey = jwtSection["SecretKey"] ?? throw new InvalidOperationException("JWT SecretKey is missing.");

        services.AddAuthentication(options =>
        {
            options.DefaultAuthenticateScheme = JwtBearerDefaults.AuthenticationScheme;
            options.DefaultChallengeScheme = JwtBearerDefaults.AuthenticationScheme;
        })
        .AddJwtBearer(options =>
        {
            options.RequireHttpsMetadata = false;
            options.SaveToken = true;
            options.Events = new JwtBearerEvents
            {
                OnMessageReceived = context =>
                {
                    if (context.Request.Path.StartsWithSegments("/hubs") &&
                        context.Request.Query.TryGetValue("access_token", out var token))
                        context.Token = token;
                    return Task.CompletedTask;
                }
            };
            options.TokenValidationParameters = new TokenValidationParameters
            {
                ValidateIssuer = !string.IsNullOrWhiteSpace(jwtSection["Issuer"]),
                ValidIssuer = jwtSection["Issuer"],
                ValidateAudience = !string.IsNullOrWhiteSpace(jwtSection["Audience"]),
                ValidAudience = jwtSection["Audience"],
                ValidateIssuerSigningKey = true,
                IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(secretKey)),
                ValidateLifetime = true,
                ClockSkew = TimeSpan.FromSeconds(30)
            };
        });

        services.AddAuthorizationBuilder()
            .AddPolicy(AuthorizationPolicies.Admin, policy => policy.RequireAuthenticatedUser().RequireRole(UserRoles.Admin))
            .AddPolicy(AuthorizationPolicies.Staff, policy => policy.RequireAuthenticatedUser().RequireRole(UserRoles.Admin, UserRoles.Staff));

        return services;
    }

    private static IServiceCollection AddSwaggerDocumentation(this IServiceCollection services)
    {
        services.AddEndpointsApiExplorer();
        services.AddSwaggerGen(options =>
        {
            options.SwaggerDoc("v1", new OpenApiInfo { Title = "SARE API", Version = "v1" });

            options.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme
            {
                Name = "Authorization",
                Type = SecuritySchemeType.Http,
                Scheme = "bearer",
                BearerFormat = "JWT",
                In = ParameterLocation.Header,
                Description = "Enter JWT Bearer token directly without 'Bearer'"
            });

            options.AddSecurityRequirement(doc => new OpenApiSecurityRequirement
            {
                {
                    new OpenApiSecuritySchemeReference("Bearer", doc),
                    []
                }
            });
        });

        return services;
    }
}
