using System.IdentityModel.Tokens.Jwt;
using System.Net.Http.Headers;
using System.Net.Http.Json;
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
using Microsoft.IdentityModel.Tokens;
using SARE.Application.Common.Interfaces.Payments;
using SARE.Application.Common.Security;
using SARE.Application.DTOs.Payments;
using SARE.Domain.Cart;
using SARE.Domain.Enums;
using SARE.Domain.Payments;
using SARE.Domain.Users;
using SARE.Infrastructure.Persistence;

namespace SARE.Api.Tests;

public sealed class BatchExpirationConcurrencyRegressionTests
{
    [Fact]
    public async Task BatchExpireConcurrencyConflictStillExpiresUntouchedOverduePaymentInFallback()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero));
        await using var factory = new CatalogApiFactory { TimeProviderOverride = clock };
        using var client = factory.CreateClient();

        var tx1Id = Guid.NewGuid();
        var tx2Id = Guid.NewGuid();
        var session1Id = Guid.NewGuid();
        var session2Id = Guid.NewGuid();

        await factory.InDatabaseAsync(async db =>
        {
            await db.Database.EnsureCreatedAsync();
            await DbInitializer.SeedDefaultPaymentMethodsAsync(db);

            db.Carts.AddRange(
                new Cart { Id = "P1A-CART-1", TokenHash = TokenHasher.HashToken("t1") },
                new Cart { Id = "P1A-CART-2", TokenHash = TokenHasher.HashToken("t2") });

            var t0 = clock.GetUtcNow().UtcDateTime;
            db.Sessions.AddRange(
                new Session { Id = session1Id, CartId = "P1A-CART-1", Status = SessionStatus.Open, TotalMinor = 1000, StartedAt = t0, LastActivityAt = t0 },
                new Session { Id = session2Id, CartId = "P1A-CART-2", Status = SessionStatus.Open, TotalMinor = 2000, StartedAt = t0, LastActivityAt = t0 });

            db.PaymentTransactions.AddRange(
                new PaymentTransaction
                {
                    Id = tx1Id,
                    Purpose = PaymentPurpose.SessionCheckout,
                    SessionId = session1Id,
                    PaymentMethodCode = "cash",
                    ProviderKey = "cashier",
                    AmountMinor = 1000,
                    Currency = "EGP",
                    Status = PaymentStatus.Pending,
                    IdempotencyKey = "p1a-1",
                    ReferenceCode = "SARE-P1A1",
                    ExpiresAtUtc = t0.AddMinutes(5),
                    CreatedAtUtc = t0,
                    UpdatedAtUtc = t0
                },
                new PaymentTransaction
                {
                    Id = tx2Id,
                    Purpose = PaymentPurpose.SessionCheckout,
                    SessionId = session2Id,
                    PaymentMethodCode = "cash",
                    ProviderKey = "cashier",
                    AmountMinor = 2000,
                    Currency = "EGP",
                    Status = PaymentStatus.Pending,
                    IdempotencyKey = "p1a-2",
                    ReferenceCode = "SARE-P1A2",
                    ExpiresAtUtc = t0.AddMinutes(5),
                    CreatedAtUtc = t0,
                    UpdatedAtUtc = t0
                });
            await db.SaveChangesAsync();
        });

        clock.Advance(TimeSpan.FromMinutes(10));

        await using var scope = factory.Services.CreateAsyncScope();
        var paymentsRepo = scope.ServiceProvider.GetRequiredService<IPaymentRepository>();
        var loaded = await paymentsRepo.GetPendingQueueAsync();
        Assert.Equal(2, loaded.Count);

        clock.Advance(TimeSpan.FromSeconds(5));
        await factory.InDatabaseAsync(async db2 =>
        {
            var concurrentTx1 = await db2.PaymentTransactions.SingleAsync(t => t.Id == tx1Id);
            concurrentTx1.Status = PaymentStatus.Cancelled;
            concurrentTx1.FailureCode = "CONCURRENT_CANCEL";
            concurrentTx1.UpdatedAtUtc = clock.GetUtcNow().UtcDateTime;
            await db2.SaveChangesAsync();
        });
        clock.Advance(TimeSpan.FromSeconds(5));

        var now = clock.GetUtcNow().UtcDateTime;
        foreach (var tx in loaded)
        {
            tx.Status = PaymentStatus.Expired;
            tx.FailureCode = "PAYMENT_EXPIRED";
            tx.FailureReason = "Payment attempt expired before confirmation.";
            tx.UpdatedAtUtc = now;
        }

        Assert.False(await paymentsRepo.TryUpdateTransactionsAsync(loaded));

        var tx1 = loaded.Single(t => t.Id == tx1Id);
        var tx2 = loaded.Single(t => t.Id == tx2Id);
        Assert.False(await paymentsRepo.TryUpdateTransactionAsync(tx1));
        Assert.Equal(PaymentStatus.Cancelled, tx1.Status);

        Assert.True(await paymentsRepo.TryUpdateTransactionAsync(tx2));
        Assert.Equal(PaymentStatus.Expired, tx2.Status);
    }

    [Fact]
    public async Task BatchExpireSameTimestampTickDoesNotOverwriteConcurrentlySettledPayment()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero));
        await using var factory = new CatalogApiFactory { TimeProviderOverride = clock };
        using var client = factory.CreateClient();

        var tx1Id = Guid.NewGuid();
        var tx2Id = Guid.NewGuid();
        var session1Id = Guid.NewGuid();
        var session2Id = Guid.NewGuid();

        await factory.InDatabaseAsync(async db =>
        {
            await db.Database.EnsureCreatedAsync();
            await DbInitializer.SeedDefaultPaymentMethodsAsync(db);

            db.Carts.AddRange(
                new Cart { Id = "P1B-CART-1", TokenHash = TokenHasher.HashToken("t1") },
                new Cart { Id = "P1B-CART-2", TokenHash = TokenHasher.HashToken("t2") });

            var t0 = clock.GetUtcNow().UtcDateTime;
            db.Sessions.AddRange(
                new Session { Id = session1Id, CartId = "P1B-CART-1", Status = SessionStatus.Open, TotalMinor = 1000, StartedAt = t0, LastActivityAt = t0 },
                new Session { Id = session2Id, CartId = "P1B-CART-2", Status = SessionStatus.Open, TotalMinor = 2000, StartedAt = t0, LastActivityAt = t0 });

            db.PaymentTransactions.AddRange(
                new PaymentTransaction
                {
                    Id = tx1Id,
                    Purpose = PaymentPurpose.SessionCheckout,
                    SessionId = session1Id,
                    PaymentMethodCode = "cash",
                    ProviderKey = "cashier",
                    AmountMinor = 1000,
                    Currency = "EGP",
                    Status = PaymentStatus.Pending,
                    IdempotencyKey = "p1b-1",
                    ReferenceCode = "SARE-P1B1",
                    ExpiresAtUtc = t0.AddMinutes(5),
                    CreatedAtUtc = t0,
                    UpdatedAtUtc = t0
                },
                new PaymentTransaction
                {
                    Id = tx2Id,
                    Purpose = PaymentPurpose.SessionCheckout,
                    SessionId = session2Id,
                    PaymentMethodCode = "cash",
                    ProviderKey = "cashier",
                    AmountMinor = 2000,
                    Currency = "EGP",
                    Status = PaymentStatus.Pending,
                    IdempotencyKey = "p1b-2",
                    ReferenceCode = "SARE-P1B2",
                    ExpiresAtUtc = t0.AddMinutes(5),
                    CreatedAtUtc = t0,
                    UpdatedAtUtc = t0
                });
            await db.SaveChangesAsync();
        });

        clock.Advance(TimeSpan.FromMinutes(10));

        await using var scope = factory.Services.CreateAsyncScope();
        var paymentsRepo = scope.ServiceProvider.GetRequiredService<IPaymentRepository>();
        var loaded = await paymentsRepo.GetPendingQueueAsync();
        Assert.Equal(2, loaded.Count);

        await factory.InDatabaseAsync(async db2 =>
        {
            var concurrentTx1 = await db2.PaymentTransactions.SingleAsync(t => t.Id == tx1Id);
            concurrentTx1.Status = PaymentStatus.Succeeded;
            concurrentTx1.ReceiptNumber = "RCP-20261201-RACE";
            concurrentTx1.UpdatedAtUtc = clock.GetUtcNow().UtcDateTime;
            await db2.SaveChangesAsync();
        });

        var now = clock.GetUtcNow().UtcDateTime;
        foreach (var tx in loaded)
        {
            tx.Status = PaymentStatus.Expired;
            tx.FailureCode = "PAYMENT_EXPIRED";
            tx.UpdatedAtUtc = now;
        }

        Assert.False(await paymentsRepo.TryUpdateTransactionsAsync(loaded));

        var tx1 = loaded.Single(t => t.Id == tx1Id);
        Assert.False(await paymentsRepo.TryUpdateTransactionAsync(tx1));
        Assert.Equal(PaymentStatus.Succeeded, tx1.Status);
    }

    [Fact]
    public async Task HttpPendingQueueEndpointBatchConflictStillExpiresUntouchedOverduePayment()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero));
        var tx1Id = Guid.NewGuid();
        var tx2Id = Guid.NewGuid();
        var session1Id = Guid.NewGuid();
        var session2Id = Guid.NewGuid();

        await using var raceFactory = new BatchPaymentRaceFactory(clock, tx1Id);
        using var client = raceFactory.CreateClient();

        await raceFactory.InDatabaseAsync(async db =>
        {
            await db.Database.EnsureCreatedAsync();
            await DbInitializer.SeedDefaultPaymentMethodsAsync(db);
            db.Carts.AddRange(
                new Cart { Id = "P1C-CART-1", TokenHash = TokenHasher.HashToken("t1") },
                new Cart { Id = "P1C-CART-2", TokenHash = TokenHasher.HashToken("t2") });
            var t0 = clock.GetUtcNow().UtcDateTime;
            db.Sessions.AddRange(
                new Session { Id = session1Id, CartId = "P1C-CART-1", Status = SessionStatus.Open, TotalMinor = 1000, StartedAt = t0, LastActivityAt = t0 },
                new Session { Id = session2Id, CartId = "P1C-CART-2", Status = SessionStatus.Open, TotalMinor = 2000, StartedAt = t0, LastActivityAt = t0 });
            db.PaymentTransactions.AddRange(
                new PaymentTransaction
                {
                    Id = tx1Id,
                    Purpose = PaymentPurpose.SessionCheckout,
                    SessionId = session1Id,
                    PaymentMethodCode = "cash",
                    ProviderKey = "cashier",
                    AmountMinor = 1000,
                    Currency = "EGP",
                    Status = PaymentStatus.Pending,
                    IdempotencyKey = "p1c-1",
                    ReferenceCode = "SARE-P1C1",
                    ExpiresAtUtc = t0.AddMinutes(5),
                    CreatedAtUtc = t0,
                    UpdatedAtUtc = t0
                },
                new PaymentTransaction
                {
                    Id = tx2Id,
                    Purpose = PaymentPurpose.SessionCheckout,
                    SessionId = session2Id,
                    PaymentMethodCode = "cash",
                    ProviderKey = "cashier",
                    AmountMinor = 2000,
                    Currency = "EGP",
                    Status = PaymentStatus.Pending,
                    IdempotencyKey = "p1c-2",
                    ReferenceCode = "SARE-P1C2",
                    ExpiresAtUtc = t0.AddMinutes(5),
                    CreatedAtUtc = t0,
                    UpdatedAtUtc = t0
                });
            await db.SaveChangesAsync();
        });

        clock.Advance(TimeSpan.FromMinutes(10));

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", raceFactory.CreateStaffToken());
        var queue = await client.GetFromJsonAsync<List<CashierQueueItemResponse>>("/api/v1/payments/pending");
        Assert.NotNull(queue);
        Assert.Empty(queue);

        await raceFactory.InDatabaseAsync(async db =>
        {
            var dbTx1 = await db.PaymentTransactions.SingleAsync(t => t.Id == tx1Id);
            var dbTx2 = await db.PaymentTransactions.SingleAsync(t => t.Id == tx2Id);
            Assert.Equal(PaymentStatus.Cancelled, dbTx1.Status);
            Assert.Equal(PaymentStatus.Expired, dbTx2.Status);
        });
    }

    private sealed class MutableTimeProvider(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _utcNow = start;
        public override DateTimeOffset GetUtcNow() => _utcNow;
        public void Advance(TimeSpan delta) => _utcNow = _utcNow.Add(delta);
    }

    private sealed class BatchPaymentRaceFactory : WebApplicationFactory<Program>
    {
        private readonly MutableTimeProvider _clock;
        private readonly Guid _raceTxId;
        private readonly SqliteConnection _connection = new("Data Source=:memory:");
        private readonly SymmetricSecurityKey _signingKey = new(RandomNumberGenerator.GetBytes(32));
        private bool _raced;

        public BatchPaymentRaceFactory(MutableTimeProvider clock, Guid raceTxId)
        {
            _clock = clock;
            _raceTxId = raceTxId;
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            _connection.Open();
            _connection.CreateFunction("now", () => DateTime.UtcNow.ToString("O"));
            builder.UseEnvironment("Testing");
            builder.ConfigureServices(services =>
            {
                var descriptors = services.Where(d =>
                    d.ServiceType == typeof(AppDbContext) ||
                    d.ServiceType == typeof(DbContextOptions<AppDbContext>) ||
                    (d.ServiceType.IsGenericType && d.ServiceType.GetGenericTypeDefinition() == typeof(IDbContextOptionsConfiguration<>))).ToList();
                foreach (var d in descriptors) services.Remove(d);

                services.AddDbContext<AppDbContext>(options =>
                    options.UseSqlite(_connection).AddInterceptors(new BatchRaceInterceptor(this)));
                services.AddScoped<AppDbContext>(provider => new SqlitePaymentDbContext(
                    provider.GetRequiredService<DbContextOptions<AppDbContext>>(),
                    provider.GetService<TimeProvider>()));

                var tpDescriptors = services.Where(d => d.ServiceType == typeof(TimeProvider)).ToList();
                foreach (var d in tpDescriptors) services.Remove(d);
                services.AddSingleton<TimeProvider>(_clock);

                services.PostConfigure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, options =>
                {
                    options.ConfigurationManager = null;
                    options.TokenValidationParameters = new TokenValidationParameters
                    {
                        ValidateIssuer = true,
                        ValidIssuer = "race-issuer",
                        ValidateAudience = true,
                        ValidAudience = "race-aud",
                        ValidateLifetime = true,
                        ClockSkew = TimeSpan.Zero,
                        ValidateIssuerSigningKey = true,
                        IssuerSigningKey = _signingKey,
                        RoleClaimType = ClaimTypes.Role
                    };
                });
            });
        }

        public string CreateStaffToken()
        {
            var now = DateTime.UtcNow;
            var token = new JwtSecurityToken(
                "race-issuer",
                "race-aud",
                [new Claim("sub", Guid.NewGuid().ToString()), new Claim("role", UserRoles.Staff)],
                notBefore: now.AddHours(-1),
                expires: now.AddMinutes(10),
                signingCredentials: new SigningCredentials(_signingKey, SecurityAlgorithms.HmacSha256));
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
        }

        private sealed class BatchRaceInterceptor(BatchPaymentRaceFactory factory) : SaveChangesInterceptor
        {
            public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
                DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
            {
                var modifiedPayments = eventData.Context!.ChangeTracker.Entries<PaymentTransaction>()
                    .Where(e => e.State == EntityState.Modified && e.Entity.Status == PaymentStatus.Expired)
                    .ToList();
                if (!factory._raced && modifiedPayments.Count >= 2)
                {
                    factory._raced = true;
                    var concurrentTs = factory._clock.GetUtcNow().UtcDateTime.AddSeconds(-1);
                    await eventData.Context.Database.ExecuteSqlInterpolatedAsync(
                        $"UPDATE payment_transactions SET status = 'cancelled', failure_code = 'CONCURRENT_CANCEL', updated_at_utc = {concurrentTs} WHERE id = {factory._raceTxId}",
                        cancellationToken);
                }
                return await base.SavingChangesAsync(eventData, result, cancellationToken);
            }
        }

        private sealed class SqlitePaymentDbContext(DbContextOptions<AppDbContext> options, TimeProvider? timeProvider = null)
            : AppDbContext(options, timeProvider)
        {
            protected override void OnModelCreating(ModelBuilder modelBuilder)
            {
                base.OnModelCreating(modelBuilder);
                modelBuilder.Entity<Cart>().Ignore("Version");
                modelBuilder.Entity<Cart>().Property(cart => cart.LastSeenAt).IsConcurrencyToken();
                modelBuilder.Entity<Shelf>().Ignore("Version");
                modelBuilder.Entity<Shelf>().Property(shelf => shelf.LastSeenAt).IsConcurrencyToken();
                modelBuilder.Entity<ShelfMovement>().Ignore("Version");
                modelBuilder.Entity<ShelfMovement>().Property(m => m.RemainingQuantity).IsConcurrencyToken();
                modelBuilder.Entity<ShelfMovement>().Property(m => m.ResolutionStatus).IsConcurrencyToken();
                modelBuilder.Entity<Session>().Ignore("Version");
                modelBuilder.Entity<Session>().Property(s => s.LastActivityAt).IsConcurrencyToken();
                modelBuilder.Entity<PaymentTransaction>().Ignore("Version");
                modelBuilder.Entity<PaymentTransaction>().Property(tx => tx.UpdatedAtUtc).IsConcurrencyToken();
                modelBuilder.Entity<UserWallet>().Ignore("Version");
                modelBuilder.Entity<UserWallet>().Property(w => w.UpdatedAtUtc).IsConcurrencyToken();
            }
        }
    }
}
