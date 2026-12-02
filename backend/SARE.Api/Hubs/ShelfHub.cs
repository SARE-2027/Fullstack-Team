using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using SARE.Api.Authorization;
using SARE.Api.Services;
using SARE.Application.Common.Exceptions;
using SARE.Application.Common.Interfaces;
using SARE.Application.Common.Security;
using SARE.Application.DTOs.Shelves;

namespace SARE.Api.Hubs;

public class ShelfHub(
    IShelfRepository shelves,
    IShelfService shelfService,
    ShelfRegistrationGate registrationGate,
    ShelfConnectionRegistry connectionRegistry) : Hub
{
    private const string ShelfConnectionKey = "AuthenticatedShelf";
    private const string ShelfAdminsJoinedKey = "ShelfAdminsJoined";
    private sealed record ShelfConnection(string ShelfId, string VerifiedTokenHash);
    public const string ShelfAdminsGroup = "ShelfAdmins";

    public static string ShelfGroup(string shelfId) => $"shelf_{shelfId}";

    // التجهيز الأول للرف مجهول الهوية طالما الأدمن فاتح التسجيل؛ لا ينضم لأي جروب.
    [AllowAnonymous]
    public Task<ShelfRegistrationResponse> RegisterShelf(CreateShelfRequest request) => ExecuteAsync(async () =>
    {
        if (!await registrationGate.IsOpenAsync(Context.ConnectionAborted))
            throw new HubException("REGISTRATION_CLOSED: Shelf registration is closed. An admin must open it first.");
        if (request is null) throw new HubException("VALIDATION_FAILED: Request is required.");
        if (Context.Items.ContainsKey(ShelfConnectionKey))
            throw new HubException("SHELF_ALREADY_JOINED: This connection already has a shelf identity.");

        return await shelfService.RegisterShelfAsync(request, Context.ConnectionAborted);
    });

    [Authorize(Policy = AuthorizationPolicies.Admin)]
    public Task<bool> SetShelfRegistrationOpen(bool open) =>
        registrationGate.SetAsync(open, Context.ConnectionAborted);

    [Authorize(Policy = AuthorizationPolicies.Admin)]
    public Task<bool> GetShelfRegistrationOpen() =>
        registrationGate.IsOpenAsync(Context.ConnectionAborted);

    [Authorize(Policy = AuthorizationPolicies.Staff)]
    public async Task JoinShelvesGroup()
    {
        Context.Items[ShelfAdminsJoinedKey] = true;
        await Groups.AddToGroupAsync(Context.ConnectionId, ShelfAdminsGroup);
        if (Context.Items.TryGetValue(ShelfConnectionKey, out var value) && value is ShelfConnection connection)
        {
            await Groups.RemoveFromGroupAsync(Context.ConnectionId, ShelfGroup(connection.ShelfId));
        }
    }

    [Authorize(Policy = AuthorizationPolicies.Staff)]
    public async Task LeaveShelvesGroup()
    {
        Context.Items.Remove(ShelfAdminsJoinedKey);
        await Groups.RemoveFromGroupAsync(Context.ConnectionId, ShelfAdminsGroup);
        if (Context.Items.TryGetValue(ShelfConnectionKey, out var value) && value is ShelfConnection connection)
        {
            var tokenHash = await shelves.GetTokenHashNoTrackingAsync(connection.ShelfId, Context.ConnectionAborted);
            if (!string.IsNullOrWhiteSpace(tokenHash) && HashesEqual(connection.VerifiedTokenHash, tokenHash))
            {
                connectionRegistry.Track(connection.ShelfId, Context.ConnectionId);
                await Groups.AddToGroupAsync(Context.ConnectionId, ShelfGroup(connection.ShelfId));
                // Re-verify fresh from DB after Track + AddToGroupAsync to close concurrent token-rotation TOCTOU.
                var latestHash = await shelves.GetTokenHashNoTrackingAsync(connection.ShelfId, Context.ConnectionAborted);
                if (string.IsNullOrWhiteSpace(latestHash) || !HashesEqual(connection.VerifiedTokenHash, latestHash))
                {
                    await EvictCurrentShelfConnectionAsync(connection.ShelfId);
                }
            }
            else
            {
                await EvictCurrentShelfConnectionAsync(connection.ShelfId);
            }
        }
    }

    public Task<ShelfSummaryResponse> JoinShelfGroup(string shelfId, string? hardwareToken = null) => ExecuteAsync(async () =>
    {
        if (string.IsNullOrWhiteSpace(shelfId) || shelfId.Length > 32)
            throw new HubException("INVALID_SHELF_ID: ShelfId is required and must not exceed 32 characters.");

        // Uniform error for missing shelf or invalid/missing token to prevent shelf ID enumeration.
        var tokenHash = await shelves.GetTokenHashNoTrackingAsync(shelfId, Context.ConnectionAborted);
        if (string.IsNullOrWhiteSpace(tokenHash) || string.IsNullOrWhiteSpace(hardwareToken)
            || !TokenHasher.VerifyToken(hardwareToken, tokenHash))
            throw new HubException("INVALID_SHELF_TOKEN: Shelf credentials are not valid.");

        if (Context.Items.TryGetValue(ShelfConnectionKey, out var previous) && previous is ShelfConnection connection)
            await LeaveShelfGroup(connection.ShelfId);

        if (!Context.Items.ContainsKey(ShelfAdminsJoinedKey))
            await Groups.AddToGroupAsync(Context.ConnectionId, ShelfGroup(shelfId));

        Context.Items[ShelfConnectionKey] = new ShelfConnection(shelfId, tokenHash);
        connectionRegistry.Track(shelfId, Context.ConnectionId);

        // Close check-then-join TOCTOU with an AsNoTracking DB read (bypassing EF Identity Map caching).
        var latestTokenHash = await shelves.GetTokenHashNoTrackingAsync(shelfId, Context.ConnectionAborted);
        if (string.IsNullOrWhiteSpace(latestTokenHash) || !HashesEqual(tokenHash, latestTokenHash))
        {
            await EvictCurrentShelfConnectionAsync(shelfId);
            throw new HubException("INVALID_SHELF_TOKEN: Shelf credentials are no longer valid.");
        }

        // Returns LastMovementSequence/NextSequence so the device can resume sequence tracking after reconnect.
        return await shelfService.GetShelfSummaryAsync(shelfId, Context.ConnectionAborted);
    });

    public async Task LeaveShelfGroup(string shelfId)
    {
        if (string.IsNullOrWhiteSpace(shelfId)) return;
        await Groups.RemoveFromGroupAsync(Context.ConnectionId, ShelfGroup(shelfId));
        connectionRegistry.Untrack(shelfId, Context.ConnectionId);
        if (Context.Items.TryGetValue(ShelfConnectionKey, out var value)
            && value is ShelfConnection connection && connection.ShelfId == shelfId)
            Context.Items.Remove(ShelfConnectionKey);
    }

    public override Task OnDisconnectedAsync(Exception? exception)
    {
        connectionRegistry.Untrack(Context.ConnectionId);
        return base.OnDisconnectedAsync(exception);
    }

    public Task<ShelfTelemetryResponse> UpdateShelfTelemetry(UpdateShelfTelemetryRequest request) => ExecuteAsync(async () =>
    {
        var connection = await RequireShelfAsync();
        if (request is null) throw new HubException("VALIDATION_FAILED: Request is required.");
        return await shelfService.UpdateAuthenticatedTelemetryAsync(
            connection.ShelfId, request, Context.ConnectionAborted);
    });

    public Task<ShelfMovementResult> ReportShelfMovement(ReportShelfMovementRequest request) => ExecuteAsync(async () =>
    {
        var connection = await RequireShelfAsync();
        if (request is null) throw new HubException("VALIDATION_FAILED: Request is required.");
        return await shelfService.ReportMovementAsync(connection.ShelfId, request, Context.ConnectionAborted);
    });

    private async Task<ShelfConnection> RequireShelfAsync()
    {
        if (!Context.Items.TryGetValue(ShelfConnectionKey, out var value) || value is not ShelfConnection connection)
            throw new HubException("SHELF_NOT_JOINED: Call JoinShelfGroup before sending shelf commands.");

        var tokenHash = await shelves.GetTokenHashNoTrackingAsync(connection.ShelfId, Context.ConnectionAborted);
        if (string.IsNullOrWhiteSpace(tokenHash) || !HashesEqual(connection.VerifiedTokenHash, tokenHash))
        {
            await EvictCurrentShelfConnectionAsync(connection.ShelfId);
            throw new HubException("INVALID_SHELF_TOKEN: Shelf credentials are no longer valid.");
        }
        return connection;
    }

    private async Task EvictCurrentShelfConnectionAsync(string shelfId)
    {
        Context.Items.Remove(ShelfConnectionKey);
        connectionRegistry.Untrack(shelfId, Context.ConnectionId);
        await Groups.RemoveFromGroupAsync(Context.ConnectionId, ShelfGroup(shelfId));
    }

    private static bool HashesEqual(string left, string right) =>
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(left), Encoding.UTF8.GetBytes(right));

    private static async Task<T> ExecuteAsync<T>(Func<Task<T>> command)
    {
        try
        {
            return await command();
        }
        catch (AppException exception)
        {
            var details = exception.Errors is { Count: > 0 }
                ? string.Join("; ", exception.Errors.SelectMany(pair => pair.Value).Distinct())
                : exception.Message;
            throw new HubException($"{exception.ErrorCode}: {details}");
        }
        catch (FluentValidation.ValidationException exception)
        {
            throw new HubException($"VALIDATION_FAILED: {string.Join("; ", exception.Errors.Select(error => error.ErrorMessage))}");
        }
        catch (DbUpdateConcurrencyException)
        {
            throw new HubException("CONFLICT: Shelf changed concurrently. Synchronize and retry with the same eventId.");
        }
    }
}
