using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.IdentityModel.Tokens;
using Npgsql;
using SARE.Domain.Catalog;
using SARE.Domain.Users;
using SARE.Infrastructure.Persistence;
using SARE.Infrastructure.Storage;
using SARE.Application.Common.Interfaces;
using Microsoft.Extensions.Logging;

namespace SARE.Api.Tests;

public sealed class CatalogApiFactory : WebApplicationFactory<Program>
{
    private const string Issuer = "sare-catalog-tests";
    private const string Audience = "sare-test-api";
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly SymmetricSecurityKey _signingKey = new(RandomNumberGenerator.GetBytes(32));
    public bool SimulateDeleteRace { get; set; }
    public bool SimulateProductCategoryRace { get; set; }
    public bool SimulateCatalogWriteRace { get; set; }
    public bool SimulateSessionWriteRace { get; set; }
    public bool SimulateSessionStartRace { get; set; }
    public bool SimulateMovementRace { get; set; }
    public bool SimulateShelfMovementRace { get; set; }
    public bool EnableAsyncShelfCorrelation { get; init; }
    public int? ShelfTelemetryRateLimitPerMinute { get; init; }
    public int? CartTelemetryRateLimitPerMinute { get; init; }
    public int? AuthRateLimitPerMinute { get; init; }
    public int? AuthEndpointsRateLimitPerMinute { get; init; }
    public int? PaymentWebhooksRateLimitPerMinute { get; init; }
    public string EnvironmentName { get; init; } = "Testing";
    public string[]? CorsAllowedOrigins { get; init; }
    public bool UseApplicationJwt { get; init; }
    public bool EnableMockProvider { get; init; } = true;
    public string TransferInboxSecret { get; init; } = "test-transfer-inbox-secret";
    public TimeProvider? TimeProviderOverride { get; set; }
    public string ImageRoot { get; } = Path.Combine(Path.GetTempPath(), "sare-image-tests", Guid.NewGuid().ToString("N"));

    public CatalogApiFactory()
    {
        _connection.Open();
        _connection.CreateFunction("now", () => DateTime.UtcNow.ToString("O"));
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment(EnvironmentName);
        if (CorsAllowedOrigins is not null)
        {
            for (var i = 0; i < CorsAllowedOrigins.Length; i++)
                builder.UseSetting($"Cors:AllowedOrigins:{i}", CorsAllowedOrigins[i]);
        }
        builder.ConfigureServices(services =>
        {
            services.RemoveAll<AppDbContext>();
            services.RemoveAll<DbContextOptions<AppDbContext>>();
            services.RemoveAll<IDbContextOptionsConfiguration<AppDbContext>>();
            services.AddDbContext<AppDbContext>(options => options.UseSqlite(_connection)
                .AddInterceptors(new DeleteRaceInterceptor(this)));
            services.AddScoped<AppDbContext>(provider => new SqliteCatalogDbContext(
                provider.GetRequiredService<DbContextOptions<AppDbContext>>(),
                provider.GetService<TimeProvider>()));
            if (TimeProviderOverride is not null)
            {
                services.RemoveAll<TimeProvider>();
                services.AddSingleton(TimeProviderOverride);
            }
            services.RemoveAll<IProductImageStore>();
            services.AddSingleton<IProductImageStore>(provider => new LocalProductImageStore(
                ImageRoot, provider.GetRequiredService<ILogger<LocalProductImageStore>>()));
            services.PostConfigure<SARE.Application.Common.ShelfOptions>(options =>
            {
                options.UseBackgroundCorrelation = EnableAsyncShelfCorrelation;
                options.TelemetryRateLimitPerMinute = ShelfTelemetryRateLimitPerMinute ?? 0;
            });

            services.PostConfigure<SARE.Application.Common.RateLimitingOptions>(options =>
            {
                options.CartHardwareTelemetryPermitLimit = CartTelemetryRateLimitPerMinute ?? 0;
                options.AuthEndpointsPermitLimit = AuthEndpointsRateLimitPerMinute ?? AuthRateLimitPerMinute ?? 0;
                options.PaymentWebhooksPermitLimit = PaymentWebhooksRateLimitPerMinute ?? 0;
            });

            services.PostConfigure<SARE.Application.Common.PaymentOptions>(opts =>
            {
                opts.EnableMockProvider = EnableMockProvider;
                opts.TransferInboxSecret = TransferInboxSecret;
            });

            services.PostConfigure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, options =>
            {
                if (UseApplicationJwt) return;
                options.ConfigurationManager = null;
                options.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidateIssuer = true, ValidIssuer = Issuer,
                    ValidateAudience = true, ValidAudience = Audience,
                    ValidateLifetime = true, ClockSkew = TimeSpan.Zero,
                    ValidateIssuerSigningKey = true, IssuerSigningKey = _signingKey,
                    RoleClaimType = ClaimTypes.Role
                };
            });
        });
    }

    public string CreateToken(string role = "admin", bool expired = false, bool invalidSignature = false, string? subject = null)
    {
        role = UserRoles.All.FirstOrDefault(name => string.Equals(name, role, StringComparison.OrdinalIgnoreCase)) ?? role;
        var now = DateTime.UtcNow;
        var token = new JwtSecurityToken(Issuer, Audience,
            [new Claim(JwtRegisteredClaimNames.Sub, subject ?? Guid.NewGuid().ToString()), new Claim("role", role)],
            notBefore: now.AddHours(-1), expires: expired ? now.AddMinutes(-1) : now.AddMinutes(10),
            signingCredentials: new SigningCredentials(
                invalidSignature ? new SymmetricSecurityKey(RandomNumberGenerator.GetBytes(32)) : _signingKey,
                SecurityAlgorithms.HmacSha256));
        return new JwtSecurityTokenHandler().WriteToken(token);
    }

    public async Task InDatabaseAsync(Func<AppDbContext, Task> action)
    {
        await using var scope = Services.CreateAsyncScope();
        await action(scope.ServiceProvider.GetRequiredService<AppDbContext>());
    }

    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        await _connection.DisposeAsync();
        if (Directory.Exists(ImageRoot)) Directory.Delete(ImageRoot, recursive: true);
    }

    private sealed class DeleteRaceInterceptor(CatalogApiFactory factory) : SaveChangesInterceptor
    {
        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            var receipt = eventData.Context!.ChangeTracker.Entries<SARE.Domain.Cart.CartEventReceipt>()
                .FirstOrDefault(entry => entry.State == EntityState.Added)?.Entity;
            if (factory.SimulateMovementRace && receipt is not null)
            {
                factory.SimulateMovementRace = false;
                var movement = eventData.Context.ChangeTracker.Entries<SARE.Domain.Cart.CartMovement>()
                    .Single(entry => entry.Entity.Id == receipt.MovementId).Entity;
                var request = new SARE.Application.DTOs.Cart.CartMovementRequest(receipt.Id, movement.Id,
                    receipt.Sequence, receipt.DeviceBootId, movement.StartedAtUtc, movement.EndedAtUtc,
                    movement.Items.OrderBy(item => item.Position).Select(item => new SARE.Application.DTOs.Cart.CartMovementItemRequest(
                        item.Action, item.DetectedBarcode, item.Source, item.Confidence, item.TargetSessionItemId,
                        item.TrackId, item.CameraId)).ToArray(),
                    movement.HasBasketChange ? new SARE.Application.DTOs.Cart.BasketWeightDto(movement.WeightBeforeG!.Value,
                        movement.WeightAfterG!.Value, true) : null,
                    true, movement.ModelVersion);
                await using var winningScope = factory.Services.CreateAsyncScope();
                await winningScope.ServiceProvider.GetRequiredService<ICartMovementService>()
                    .ReportAsync(receipt.SessionId, request, cancellationToken);
            }
            var shelfMovement = eventData.Context!.ChangeTracker.Entries<SARE.Domain.Cart.ShelfMovement>()
                .FirstOrDefault(entry => entry.State == EntityState.Added)?.Entity;
            if (factory.SimulateShelfMovementRace && shelfMovement is not null)
            {
                factory.SimulateShelfMovementRace = false;
                var request = new SARE.Application.DTOs.Shelves.ReportShelfMovementRequest(
                    shelfMovement.EventId, shelfMovement.Sequence, shelfMovement.WeightBeforeG,
                    shelfMovement.WeightAfterG, true, shelfMovement.OccurredAtUtc);
                await using var winningScope = factory.Services.CreateAsyncScope();
                await winningScope.ServiceProvider.GetRequiredService<IShelfService>()
                    .ReportMovementAsync(shelfMovement.ShelfId, request, cancellationToken);
            }
            var newSession = eventData.Context!.ChangeTracker.Entries<SARE.Domain.Cart.Session>()
                .FirstOrDefault(entry => entry.State == EntityState.Added);
            if (factory.SimulateSessionStartRace && newSession is not null)
            {
                factory.SimulateSessionStartRace = false;
                // Commit a competing start after the service check, before this insert.
                await factory.InDatabaseAsync(async db =>
                {
                    db.Sessions.Add(new SARE.Domain.Cart.Session
                    {
                        Id = Guid.NewGuid(), CartId = newSession.Entity.CartId,
                        StartedAt = DateTime.UtcNow, LastActivityAt = DateTime.UtcNow
                    });
                    await db.SaveChangesAsync(cancellationToken);
                });
            }

            var changedProduct = eventData.Context!.ChangeTracker.Entries<Product>()
                .FirstOrDefault(entry => entry.State == EntityState.Modified);
            if (factory.SimulateCatalogWriteRace && changedProduct is not null)
            {
                factory.SimulateCatalogWriteRace = false;
                await eventData.Context.Database.ExecuteSqlInterpolatedAsync(
                    $"UPDATE products SET updated_at = {DateTime.UtcNow.AddMinutes(1)}, name_en = {"Concurrent edit"} WHERE id = {changedProduct.Entity.Id}", cancellationToken);
            }
            var changedSession = eventData.Context.ChangeTracker.Entries<SARE.Domain.Cart.Session>()
                .FirstOrDefault(entry => entry.State == EntityState.Modified);
            if (factory.SimulateSessionWriteRace && changedSession is not null)
            {
                factory.SimulateSessionWriteRace = false;
                await eventData.Context.Database.ExecuteSqlInterpolatedAsync(
                    $"UPDATE sessions SET last_activity_at = {DateTime.UtcNow.AddMinutes(1)} WHERE id = {changedSession.Entity.Id}", cancellationToken);
            }
            if ((factory.SimulateDeleteRace && eventData.Context!.ChangeTracker.Entries<Category>()
                    .Any(entry => entry.State == EntityState.Deleted))
                || (factory.SimulateProductCategoryRace && eventData.Context!.ChangeTracker.Entries<Product>()
                    .Any(entry => entry.State is EntityState.Added or EntityState.Modified)))
            {
                // Simulate PostgreSQL rejecting a delete after a concurrent product insert.
                throw new DbUpdateException("Concurrent product reference.", new PostgresException(
                    "Category is referenced by products.", "ERROR", "ERROR", PostgresErrorCodes.ForeignKeyViolation,
                    constraintName: "fk_products_categories_category_id"));
            }

            return await base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    private sealed class SqliteCatalogDbContext(DbContextOptions<AppDbContext> options, TimeProvider? timeProvider = null)
        : AppDbContext(options, timeProvider)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            // SQLite has no PostgreSQL xmin; use timestamps to exercise stale-write behavior in these tests.
            modelBuilder.Entity<SARE.Domain.Cart.Cart>().Ignore("Version");
            modelBuilder.Entity<SARE.Domain.Cart.Cart>().Property(cart => cart.LastSeenAt).IsConcurrencyToken();
            modelBuilder.Entity<SARE.Domain.Cart.Shelf>().Ignore("Version");
            modelBuilder.Entity<SARE.Domain.Cart.Shelf>().Property(shelf => shelf.LastSeenAt).IsConcurrencyToken();
            modelBuilder.Entity<SARE.Domain.Cart.ShelfMovement>().Ignore("Version");
            modelBuilder.Entity<SARE.Domain.Cart.ShelfMovement>().Property(movement => movement.RemainingQuantity).IsConcurrencyToken();
            modelBuilder.Entity<SARE.Domain.Cart.ShelfMovement>().Property(movement => movement.ResolutionStatus).IsConcurrencyToken();
            modelBuilder.Entity<SARE.Domain.Cart.Session>().Ignore("Version");
            modelBuilder.Entity<SARE.Domain.Cart.Session>().Property(session => session.LastActivityAt).IsConcurrencyToken();
            modelBuilder.Entity<SARE.Domain.Payments.PaymentTransaction>().Ignore("Version");
            modelBuilder.Entity<SARE.Domain.Payments.PaymentTransaction>().Property(tx => tx.UpdatedAtUtc).IsConcurrencyToken();
            modelBuilder.Entity<SARE.Domain.Payments.UserWallet>().Ignore("Version");
            modelBuilder.Entity<SARE.Domain.Payments.UserWallet>().Property(w => w.UpdatedAtUtc).IsConcurrencyToken();
        }
    }
}
