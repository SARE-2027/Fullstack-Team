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
    ShelfRegistrationGate registrationGate) : Hub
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
            await Groups.AddToGroupAsync(Context.ConnectionId, ShelfGroup(connection.ShelfId));
        }
    }

    public Task<ShelfSummaryResponse> JoinShelfGroup(string shelfId, string? hardwareToken = null) => ExecuteAsync(async () =>
    {
        if (string.IsNullOrWhiteSpace(shelfId) || shelfId.Length > 32)
            throw new HubException("INVALID_SHELF_ID: ShelfId is required and must not exceed 32 characters.");

        // نفس الرسالة لرف غير موجود أو توكن خطأ حتى لا نكشف وجود الرفوف.
        var shelf = await shelves.GetByIdAsync(shelfId, Context.ConnectionAborted);
        if (shelf is null || string.IsNullOrWhiteSpace(hardwareToken)
            || !TokenHasher.VerifyToken(hardwareToken, shelf.TokenHash))
            throw new HubException("INVALID_SHELF_TOKEN: Shelf credentials are not valid.");

        if (Context.Items.TryGetValue(ShelfConnectionKey, out var previous) && previous is ShelfConnection connection)
            await LeaveShelfGroup(connection.ShelfId);

        if (!Context.Items.ContainsKey(ShelfAdminsJoinedKey))
            await Groups.AddToGroupAsync(Context.ConnectionId, ShelfGroup(shelfId));
        Context.Items[ShelfConnectionKey] = new ShelfConnection(shelfId, shelf.TokenHash);
        // يرجع LastMovementSequence/NextSequence ليكمل الجهاز التسلسل بعد إعادة التشغيل.
        return await shelfService.GetShelfSummaryAsync(shelfId, Context.ConnectionAborted);
    });

    public async Task LeaveShelfGroup(string shelfId)
    {
        if (string.IsNullOrWhiteSpace(shelfId)) return;
        await Groups.RemoveFromGroupAsync(Context.ConnectionId, ShelfGroup(shelfId));
        if (Context.Items.TryGetValue(ShelfConnectionKey, out var value)
            && value is ShelfConnection connection && connection.ShelfId == shelfId)
            Context.Items.Remove(ShelfConnectionKey);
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

        var shelf = await shelves.GetByIdAsync(connection.ShelfId, Context.ConnectionAborted);
        if (shelf is null || string.IsNullOrWhiteSpace(shelf.TokenHash)
            || !HashesEqual(connection.VerifiedTokenHash, shelf.TokenHash))
            throw new HubException("INVALID_SHELF_TOKEN: Shelf credentials are no longer valid.");
        return connection;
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
            throw new HubException($"{exception.ErrorCode}: {exception.Message}");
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
