using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;
using SARE.Application.Common;
using SARE.Application.Common.Exceptions;
using SARE.Application.Common.Interfaces;
using SARE.Application.Common.Interfaces.Payments;
using SARE.Application.DTOs.Cart;
using SARE.Application.DTOs.Payments;
using SARE.Domain.Enums;

namespace SARE.Application.Services.Payments;

public sealed class SessionClaimService(
    ISessionRepository sessions,
    IUserRepository users,
    ISessionService sessionService,
    ICartNotificationService notifications,
    IOptions<PaymentOptions> options,
    TimeProvider timeProvider) : ISessionClaimService
{
    public async Task<SessionClaimCodeResponse> CreateClaimCodeAsync(Guid sessionId, string cartId, CancellationToken ct = default)
    {
        var session = await sessions.GetByIdAsync(sessionId, ct)
            ?? throw new NotFoundException("Session", sessionId);

        if (session.CartId != cartId)
            throw new ForbiddenException("Session does not belong to this cart.");
        if (session.Status != SessionStatus.Open)
            throw new ConflictException("Session is closed.", "SESSION_CLOSED");
        if (session.UserId.HasValue)
            throw new ConflictException("Session is already linked to a customer.", "SESSION_ALREADY_CLAIMED");

        var ttl = Math.Clamp(options.Value.ClaimCodeExpirationSeconds, 30, 3600);
        var now = timeProvider.GetUtcNow().UtcDateTime;
        var expiresAt = now.AddSeconds(ttl);
        var expiresUnix = new DateTimeOffset(expiresAt).ToUnixTimeSeconds();
        var signature = ComputeSignature(session.Id, session.CartId, expiresUnix);
        var claimCode = $"{expiresUnix}.{signature}";

        return new SessionClaimCodeResponse(session.Id, session.CartId, claimCode, expiresAt);
    }

    public async Task<CartSummaryResponse> ClaimSessionAsync(Guid sessionId, string claimCode, Guid userId, CancellationToken ct = default)
    {
        if (userId == Guid.Empty)
            throw new UnauthorizedException("Authentication is required to claim a session.");
        if (string.IsNullOrWhiteSpace(claimCode))
            throw new BusinessRuleException("Claim code is required.", "INVALID_CLAIM_CODE");

        var parts = claimCode.Trim().Split('.', 2);
        if (parts.Length != 2 || !long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var expiresUnix))
            throw new BusinessRuleException("Invalid claim code format.", "INVALID_CLAIM_CODE");

        var nowUnix = timeProvider.GetUtcNow().ToUnixTimeSeconds();
        if (expiresUnix < nowUnix)
            throw new ConflictException("Claim code has expired. Generate a new QR code on the cart.", "CLAIM_CODE_EXPIRED");

        var session = await sessions.GetByIdAsync(sessionId, ct)
            ?? throw new NotFoundException("Session", sessionId);
        if (session.Status != SessionStatus.Open)
            throw new ConflictException("Session is closed.", "SESSION_CLOSED");

        var expectedSignature = ComputeSignature(session.Id, session.CartId, expiresUnix);
        var providedBytes = Encoding.UTF8.GetBytes(parts[1]);
        var expectedBytes = Encoding.UTF8.GetBytes(expectedSignature);
        if (providedBytes.Length != expectedBytes.Length
            || !CryptographicOperations.FixedTimeEquals(providedBytes, expectedBytes))
        {
            throw new ForbiddenException("Invalid claim code.");
        }

        if (session.UserId.HasValue)
        {
            if (session.UserId == userId)
                return await sessionService.GetSessionSummaryAsync(sessionId, ct);
            throw new ConflictException("Session is already linked to another customer.", "SESSION_ALREADY_CLAIMED");
        }

        var user = await users.GetByIdAsync(userId, ct)
            ?? throw new NotFoundException("User", userId);
        if (!user.IsActive)
            throw new BusinessRuleException("User account is inactive.", "USER_INACTIVE");

        session.UserId = user.Id;
        await sessions.UpdateAsync(session, ct);

        var summary = await sessionService.GetSessionSummaryAsync(sessionId, ct);
        await notifications.NotifySessionUpdatedAsync(summary, ct);
        return summary;
    }

    public async Task<CartSummaryResponse> AttachCustomerByNfcAsync(Guid sessionId, string cartId, string nfcUid, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(nfcUid) || nfcUid.Trim().Length > 64)
            throw new BusinessRuleException("Valid NFC UID is required.", "VALIDATION_FAILED");

        var session = await sessions.GetByIdAsync(sessionId, ct)
            ?? throw new NotFoundException("Session", sessionId);
        if (session.CartId != cartId)
            throw new ForbiddenException("Session does not belong to this cart.");
        if (session.Status != SessionStatus.Open)
            throw new ConflictException("Session is closed.", "SESSION_CLOSED");

        var user = await users.GetByNfcUidAsync(nfcUid.Trim(), ct)
            ?? throw new NotFoundException("User with the provided NFC UID was not found.");
        if (!user.IsActive)
            throw new BusinessRuleException("User account is inactive.", "USER_INACTIVE");

        if (session.UserId.HasValue)
        {
            if (session.UserId == user.Id)
                return await sessionService.GetSessionSummaryAsync(sessionId, ct);
            throw new ConflictException("Session is already linked to another customer.", "SESSION_ALREADY_CLAIMED");
        }

        session.UserId = user.Id;
        await sessions.UpdateAsync(session, ct);

        var summary = await sessionService.GetSessionSummaryAsync(sessionId, ct);
        await notifications.NotifySessionUpdatedAsync(summary, ct);
        return summary;
    }

    private string ComputeSignature(Guid sessionId, string cartId, long expiresUnix)
    {
        var secret = options.Value.ClaimSigningSecret;
        if (string.IsNullOrWhiteSpace(secret))
            throw new InvalidOperationException("Payment claim signing secret is not configured.");

        var payload = $"{sessionId:N}:{cartId}:{expiresUnix}";
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(secret));
        var hash = hmac.ComputeHash(Encoding.UTF8.GetBytes(payload));
        return Convert.ToHexStringLower(hash)[..32];
    }
}
