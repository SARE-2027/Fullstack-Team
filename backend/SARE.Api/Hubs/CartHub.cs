using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.SignalR;
using SARE.Application.Common.Interfaces;
using SARE.Application.Common.Interfaces.Payments;
using SARE.Application.Common.Security;
using Microsoft.AspNetCore.Authorization;
using SARE.Api.Authorization;
using SARE.Api.Services;
using SARE.Application.DTOs.Cart;
using SARE.Application.DTOs.Payments;
using SARE.Application.Common.Exceptions;
using Microsoft.EntityFrameworkCore;

namespace SARE.Api.Hubs;

public class CartHub(
    ICartRepository carts,
    ISessionRepository sessions,
    ISessionService sessionService,
    ICartService cartService,
    ICartMovementService movementService,
    IPaymentService paymentService,
    ISessionClaimService claimService,
    CartRegistrationGate registrationGate,
    CartConnectionRegistry connectionRegistry) : Hub
{
    private const string CartConnectionKey = "AuthenticatedCart";
    private const string SessionAdminsJoinedKey = "SessionAdminsJoined";
    private sealed record CartConnection(string CartId, string VerifiedTokenHash);
    public const string SessionAdminsGroup = "SessionAdmins";
    public const string CashierQueueGroup = "CashierQueue";

    public static string SessionCartGroup(string cartId) => $"session_cart_{cartId}";

    // First-time device provisioning is anonymous while an admin keeps registration open; it does not join any groups.
    [AllowAnonymous]
    public Task<CartRegistrationResponse> RegisterCart(CreateCartRequest request) => ExecuteAsync(async () =>
    {
        if (!await registrationGate.IsOpenAsync(Context.ConnectionAborted))
            throw new HubException("REGISTRATION_CLOSED: Cart registration is closed. An admin must open it first.");
        if (request is null) throw new HubException("VALIDATION_FAILED: Request is required.");
        if (Context.Items.ContainsKey(CartConnectionKey))
            throw new HubException("CART_ALREADY_JOINED: This connection already has a cart identity.");

        return await cartService.RegisterCartAsync(request, Context.ConnectionAborted);
    });

    [Authorize(Policy = AuthorizationPolicies.Admin)]
    public Task<bool> SetCartRegistrationOpen(bool open) =>
        registrationGate.SetAsync(open, Context.ConnectionAborted);

    [Authorize(Policy = AuthorizationPolicies.Admin)]
    public Task<bool> GetCartRegistrationOpen() =>
        registrationGate.IsOpenAsync(Context.ConnectionAborted);

    [Authorize(Policy = AuthorizationPolicies.Staff)]
    public async Task JoinSessionsGroup()
    {
        Context.Items[SessionAdminsJoinedKey] = true;
        await Groups.AddToGroupAsync(Context.ConnectionId, SessionAdminsGroup);
        if (Context.Items.TryGetValue(CartConnectionKey, out var value) && value is CartConnection connection)
        {
            await Groups.RemoveFromGroupAsync(Context.ConnectionId, SessionCartGroup(connection.CartId));
        }
    }

    [Authorize(Policy = AuthorizationPolicies.Staff)]
    public async Task LeaveSessionsGroup()
    {
        Context.Items.Remove(SessionAdminsJoinedKey);
        await Groups.RemoveFromGroupAsync(Context.ConnectionId, SessionAdminsGroup);
        if (Context.Items.TryGetValue(CartConnectionKey, out var value) && value is CartConnection connection)
        {
            var tokenHash = await carts.GetTokenHashNoTrackingAsync(connection.CartId, Context.ConnectionAborted);
            if (!string.IsNullOrWhiteSpace(tokenHash) && HashesEqual(connection.VerifiedTokenHash, tokenHash))
            {
                connectionRegistry.Track(connection.CartId, Context.ConnectionId);
                await Groups.AddToGroupAsync(Context.ConnectionId, SessionCartGroup(connection.CartId));
                // Re-verify fresh from DB after Track + AddToGroupAsync to close concurrent token-rotation TOCTOU.
                var latestHash = await carts.GetTokenHashNoTrackingAsync(connection.CartId, Context.ConnectionAborted);
                if (string.IsNullOrWhiteSpace(latestHash) || !HashesEqual(connection.VerifiedTokenHash, latestHash))
                {
                    await EvictCurrentCartConnectionAsync(connection.CartId);
                }
            }
            else
            {
                await EvictCurrentCartConnectionAsync(connection.CartId);
            }
        }
    }

    [Authorize(Policy = AuthorizationPolicies.Staff)]
    public Task JoinCashierQueueGroup()
    {
        return Groups.AddToGroupAsync(Context.ConnectionId, CashierQueueGroup);
    }

    [Authorize(Policy = AuthorizationPolicies.Staff)]
    public Task LeaveCashierQueueGroup()
    {
        return Groups.RemoveFromGroupAsync(Context.ConnectionId, CashierQueueGroup);
    }

    public Task<CartSummaryResponse?> JoinCartGroup(string cartId, string? hardwareToken = null) => ExecuteAsync(async () =>
    {
        if (string.IsNullOrWhiteSpace(cartId) || cartId.Length > 32)
            throw new HubException("INVALID_CART_ID: CartId is required and must not exceed 32 characters.");

        // Uniform error for missing cart or invalid/missing token to prevent cart ID enumeration.
        var tokenHash = await carts.GetTokenHashNoTrackingAsync(cartId, Context.ConnectionAborted);
        if (string.IsNullOrWhiteSpace(tokenHash) || string.IsNullOrWhiteSpace(hardwareToken)
            || !TokenHasher.VerifyToken(hardwareToken, tokenHash))
        {
            throw new HubException("INVALID_CART_TOKEN: Cart credentials are not valid.");
        }

        if (Context.Items.TryGetValue(CartConnectionKey, out var previous) && previous is CartConnection connection)
            await LeaveCartGroup(connection.CartId);

        await Groups.AddToGroupAsync(Context.ConnectionId, $"cart_{cartId}");
        // Avoid duplicate SessionUpdated/CartUpdated broadcasts if this connection already joined SessionAdmins.
        if (!Context.Items.ContainsKey(SessionAdminsJoinedKey))
        {
            await Groups.AddToGroupAsync(Context.ConnectionId, SessionCartGroup(cartId));
        }

        // Context.Items survives hub method calls; store verified TokenHash instead of raw token.
        Context.Items[CartConnectionKey] = new CartConnection(cartId, tokenHash);
        connectionRegistry.Track(cartId, Context.ConnectionId);

        // Close check-then-join TOCTOU with an AsNoTracking DB read (bypassing EF Identity Map caching).
        var latestTokenHash = await carts.GetTokenHashNoTrackingAsync(cartId, Context.ConnectionAborted);
        if (string.IsNullOrWhiteSpace(latestTokenHash) || !HashesEqual(tokenHash, latestTokenHash))
        {
            await EvictCurrentCartConnectionAsync(cartId);
            throw new HubException("INVALID_CART_TOKEN: Cart credentials are no longer valid.");
        }

        // Subscribe first, then read, so a change during synchronization is also delivered.
        return await sessions.GetActiveSummaryByCartIdAsync(cartId, Context.ConnectionAborted);
    });

    public async Task LeaveCartGroup(string cartId)
    {
        if (string.IsNullOrWhiteSpace(cartId)) return;
        await Groups.RemoveFromGroupAsync(Context.ConnectionId, $"cart_{cartId}");
        await Groups.RemoveFromGroupAsync(Context.ConnectionId, SessionCartGroup(cartId));
        connectionRegistry.Untrack(cartId, Context.ConnectionId);
        if (Context.Items.TryGetValue(CartConnectionKey, out var value)
            && value is CartConnection connection && connection.CartId == cartId)
        {
            Context.Items.Remove(CartConnectionKey);
        }
    }

    public override Task OnDisconnectedAsync(Exception? exception)
    {
        connectionRegistry.Untrack(Context.ConnectionId);
        return base.OnDisconnectedAsync(exception);
    }

    public Task<CartSummaryResponse> StartSession(CartStartSessionRequest request) => ExecuteAsync(async () =>
    {
        var connection = await RequireCartAsync();
        if (request is null) throw new HubException("VALIDATION_FAILED: Request is required.");
        return await sessionService.StartSessionAsync(
            new StartSessionRequest(connection.CartId, request.NfcUid), Context.ConnectionAborted);
    });

    public Task<CartTelemetryResponse> UpdateCartTelemetry(UpdateCartTelemetryRequest request) => ExecuteAsync(async () =>
    {
        var connection = await RequireCartAsync();
        if (request is null) throw new HubException("VALIDATION_FAILED: Request is required.");
        return await cartService.UpdateAuthenticatedTelemetryAsync(
            connection.CartId, request, Context.ConnectionAborted);
    });

    public Task<CartMovementResult> ReportCartMovement(Guid sessionId, CartMovementRequest request) => ExecuteAsync(async () =>
    {
        var connection = await RequireCartAsync();
        await RequireCartSessionAsync(connection.CartId, sessionId);
        if (request is null) throw new HubException("VALIDATION_FAILED: Request is required.");
        return await movementService.ReportAsync(sessionId, request, Context.ConnectionAborted);
    });

    // القرار يخص تقرير خروج ونسخة سيشن محددين، وبنفس تحقق ملكية العربة.
    public Task<CartMovementResult> ConfirmExitChoice(Guid sessionId, ConfirmExitChoiceRequest request) => ExecuteAsync(async () =>
    {
        var connection = await RequireCartAsync();
        await RequireCartSessionAsync(connection.CartId, sessionId);
        if (request is null) throw new HubException("VALIDATION_FAILED: Request is required.");
        return await movementService.ConfirmExitAsync(sessionId, request, Context.ConnectionAborted);
    });

    public Task<CartSummaryResponse> RemoveSessionItem(Guid sessionId, Guid itemId) => ExecuteAsync(async () =>
    {
        var connection = await RequireCartAsync();
        await RequireCartSessionAsync(connection.CartId, sessionId);
        return await movementService.SetRemovalRequestAsync(sessionId, itemId, true, Context.ConnectionAborted);
    });

    public Task<CartSummaryResponse> CancelItemRemoval(Guid sessionId, Guid itemId) => ExecuteAsync(async () =>
    {
        var connection = await RequireCartAsync();
        await RequireCartSessionAsync(connection.CartId, sessionId);
        return await movementService.SetRemovalRequestAsync(sessionId, itemId, false, Context.ConnectionAborted);
    });

    public Task<CartMovementResult> RequestStaff(Guid sessionId, CartAuditCommand request) => ExecuteAsync(async () =>
    {
        var connection = await RequireCartAsync();
        await RequireCartSessionAsync(connection.CartId, sessionId);
        if (request is null) throw new HubException("VALIDATION_FAILED: Request is required.");
        return await movementService.RequestStaffAsync(sessionId, request, Context.ConnectionAborted);
    });

    public Task<CartSummaryResponse> CloseSession(Guid sessionId) => ExecuteAsync(async () =>
    {
        var connection = await RequireCartAsync();
        await RequireCartSessionAsync(connection.CartId, sessionId);
        // A device closes its session without impersonating an administrative user.
        return await sessionService.CloseSessionAsync(sessionId, ct: Context.ConnectionAborted);
    });

    public Task<AvailablePaymentMethodsResponse> GetPaymentMethods(Guid sessionId) => ExecuteAsync(async () =>
    {
        var connection = await RequireCartAsync();
        await RequireCartSessionAsync(connection.CartId, sessionId);
        return await paymentService.GetAvailableMethodsAsync("kiosk", sessionId, userId: null, Context.ConnectionAborted);
    });

    public Task<PaymentInitiationResponse> InitiatePayment(Guid sessionId, InitiatePaymentRequest request) => ExecuteAsync(async () =>
    {
        var connection = await RequireCartAsync();
        await RequireCartSessionAsync(connection.CartId, sessionId);
        if (request is null) throw new HubException("VALIDATION_FAILED: Request is required.");
        return await paymentService.InitiateSessionPaymentAsync(
            sessionId, request, callerUserId: null, isDeviceOrAdmin: true, Context.ConnectionAborted);
    });

    public Task<PaymentTransactionResponse> SubmitTransferProof(
        Guid sessionId,
        Guid paymentId,
        SubmitTransferProofRequest request) => ExecuteAsync(async () =>
    {
        var connection = await RequireCartAsync();
        await RequireCartSessionAsync(connection.CartId, sessionId);
        if (request is null) throw new HubException("VALIDATION_FAILED: Request is required.");
        return await paymentService.SubmitTransferProofAsync(
            sessionId, paymentId, request, callerUserId: null, isDeviceOrAdmin: true, Context.ConnectionAborted);
    });

    public Task<PaymentTransactionResponse> CancelPayment(Guid sessionId, Guid paymentId) => ExecuteAsync(async () =>
    {
        var connection = await RequireCartAsync();
        await RequireCartSessionAsync(connection.CartId, sessionId);
        return await paymentService.CancelPaymentAsync(
            sessionId, paymentId, callerUserId: null, isDeviceOrAdmin: true, reason: "CANCELLED_BY_CART", Context.ConnectionAborted);
    });

    public Task<PaymentTransactionResponse?> GetSessionPayment(Guid sessionId) => ExecuteAsync(async () =>
    {
        var connection = await RequireCartAsync();
        await RequireCartSessionAsync(connection.CartId, sessionId);
        return await paymentService.GetLatestSessionPaymentAsync(sessionId, Context.ConnectionAborted);
    });

    public Task<SessionClaimCodeResponse> CreateSessionClaimCode(Guid sessionId) => ExecuteAsync(async () =>
    {
        var connection = await RequireCartAsync();
        await RequireCartSessionAsync(connection.CartId, sessionId);
        return await claimService.CreateClaimCodeAsync(sessionId, connection.CartId, Context.ConnectionAborted);
    });

    public Task<CartSummaryResponse> AttachCustomer(Guid sessionId, string nfcUid) => ExecuteAsync(async () =>
    {
        var connection = await RequireCartAsync();
        await RequireCartSessionAsync(connection.CartId, sessionId);
        return await claimService.AttachCustomerByNfcAsync(sessionId, connection.CartId, nfcUid, Context.ConnectionAborted);
    });

    private async Task<CartConnection> RequireCartAsync()
    {
        if (!Context.Items.TryGetValue(CartConnectionKey, out var value) || value is not CartConnection connection)
            throw new HubException("CART_NOT_JOINED: Call JoinCartGroup before sending cart commands.");

        var tokenHash = await carts.GetTokenHashNoTrackingAsync(connection.CartId, Context.ConnectionAborted);
        if (string.IsNullOrWhiteSpace(tokenHash) || !HashesEqual(connection.VerifiedTokenHash, tokenHash))
        {
            await EvictCurrentCartConnectionAsync(connection.CartId);
            throw new HubException("INVALID_CART_TOKEN: Cart credentials are no longer valid.");
        }
        return connection;
    }

    private async Task EvictCurrentCartConnectionAsync(string cartId)
    {
        Context.Items.Remove(CartConnectionKey);
        connectionRegistry.Untrack(cartId, Context.ConnectionId);
        await Groups.RemoveFromGroupAsync(Context.ConnectionId, $"cart_{cartId}");
        await Groups.RemoveFromGroupAsync(Context.ConnectionId, SessionCartGroup(cartId));
    }

    private static bool HashesEqual(string left, string right) =>
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(left), Encoding.UTF8.GetBytes(right));

    private async Task RequireCartSessionAsync(string cartId, Guid sessionId)
    {
        var session = await sessions.GetByIdAsync(sessionId, Context.ConnectionAborted);
        if (session is null || session.CartId != cartId)
            throw new HubException("SESSION_NOT_ACCESSIBLE: Session does not belong to this cart.");
    }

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
            throw new HubException("CONFLICT: Session changed concurrently. Synchronize and retry with the same eventId.");
        }
    }
}
