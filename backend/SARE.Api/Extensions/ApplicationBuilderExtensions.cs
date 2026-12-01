using Microsoft.EntityFrameworkCore;
using SARE.Api.Hubs;
using SARE.Infrastructure.Persistence;

namespace SARE.Api.Extensions;

public static class ApplicationBuilderExtensions
{
    public static WebApplication UseApiPipeline(this WebApplication app)
    {
        if (app.Configuration.GetValue<bool>("ForwardedHeaders:Enabled"))
        {
            app.UseForwardedHeaders();
        }

        if (!app.Environment.IsDevelopment() && !app.Environment.IsEnvironment("Testing"))
        {
            var startupLogger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("StartupSecurity");
            var allowedOrigins = app.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>();
            if (allowedOrigins is null || allowedOrigins.All(string.IsNullOrWhiteSpace))
            {
                startupLogger.LogWarning("Cors:AllowedOrigins is empty in {Environment}; browser cross-origin requests are blocked.", app.Environment.EnvironmentName);
            }
            if (string.Equals(app.Configuration["Payments:TransferInboxSecret"], "sare_dev_transfer_inbox_secret_2026!", StringComparison.Ordinal))
            {
                startupLogger.LogWarning("Payments:TransferInboxSecret is still using the development placeholder in {Environment}.", app.Environment.EnvironmentName);
            }
        }

        app.UseExceptionHandler();
        app.UseStatusCodePages();
        if (app.Configuration.GetValue<bool?>("Swagger:Enabled") ?? app.Environment.IsDevelopment())
        {
            app.UseSwagger();
            app.UseSwaggerUI();
        }

        app.UseCors("ConfiguredCors");

        app.UseAuthentication();
        app.UseAuthorization();
        app.UseRateLimiter();

        app.MapControllers();
        app.MapHub<CartHub>("/hubs/cart");
        app.MapHub<ShelfHub>("/hubs/shelf");

        app.MapGet("/", () => "SARE API is running!");
        app.MapGet("/health", async (AppDbContext db, CancellationToken ct) =>
        {
            try
            {
                if (await db.Database.CanConnectAsync(ct))
                    return Results.Ok(new { status = "healthy", database = "connected" });
            }
            catch
            {
                // Fall through to 503 unhealthy response.
            }

            return Results.Json(
                new { status = "unhealthy", database = "unreachable" },
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }).AllowAnonymous();

        return app;
    }

    public static async Task SeedDatabaseAsync(this WebApplication app)
    {
        var applyMigrations = app.Configuration.GetValue<bool>("Database:ApplyMigrationsOnStartup");
        var seedOnStartup = app.Configuration.GetValue<bool?>("Database:SeedOnStartup") ?? app.Environment.IsDevelopment();

        if (!applyMigrations && !seedOnStartup) return;

        using var scope = app.Services.CreateScope();
        var logger = scope.ServiceProvider.GetRequiredService<ILoggerFactory>().CreateLogger("DatabaseInitializer");

        if (applyMigrations)
        {
            var dbContext = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            const int maxAttempts = 5;
            for (var attempt = 1; attempt <= maxAttempts; attempt++)
            {
                try
                {
                    logger.LogInformation("Applying database migrations (attempt {Attempt}/{MaxAttempts})...", attempt, maxAttempts);
                    await dbContext.Database.MigrateAsync();
                    logger.LogInformation("Database migrations applied successfully.");
                    break;
                }
                catch (Exception ex) when (attempt < maxAttempts)
                {
                    logger.LogWarning(ex, "Database migration attempt {Attempt} failed; retrying in 2s...", attempt);
                    await Task.Delay(TimeSpan.FromSeconds(2));
                }
            }
        }

        if (!seedOnStartup) return;

        try
        {
            var initializer = scope.ServiceProvider.GetRequiredService<DbInitializer>();
            await initializer.SeedAsync();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not run database initializer on startup. Make sure the database exists and migrations are applied.");
        }
    }
}
