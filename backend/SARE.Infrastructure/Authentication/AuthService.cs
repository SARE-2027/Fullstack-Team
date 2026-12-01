using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using SARE.Application.Common.Exceptions;
using SARE.Application.Common.Interfaces;
using SARE.Application.Common.Security;
using SARE.Application.DTOs.Auth;
using SARE.Domain.Users;
using SARE.Infrastructure.Persistence;

namespace SARE.Infrastructure.Authentication;

public sealed class AuthService(
    UserManager<User> userManager,
    RoleManager<Role> roleManager,
    IJwtTokenGenerator tokenGenerator,
    AppDbContext dbContext,
    IOptions<JwtOptions> jwtOptions,
    TimeProvider? timeProvider = null) : IAuthService
{
    private readonly JwtOptions _jwtOptions = jwtOptions.Value;

    private DateTime UtcNow() => (timeProvider ?? TimeProvider.System).GetUtcNow().UtcDateTime;

    public async Task<AuthResponse> RegisterAsync(RegisterRequest request, CancellationToken cancellationToken = default)
    {
        var normalizedEmail = request.Email.Trim().ToLowerInvariant();
        var trimmedNfc = string.IsNullOrWhiteSpace(request.NfcUid) ? null : request.NfcUid.Trim();

        var existingUser = await userManager.FindByEmailAsync(normalizedEmail);
        if (existingUser != null)
        {
            throw new AuthException("User with this email already exists.", "EMAIL_ALREADY_EXISTS");
        }

        if (trimmedNfc is not null)
        {
            var nfcTaken = await dbContext.Users.AnyAsync(u => u.NfcUid == trimmedNfc, cancellationToken);
            if (nfcTaken)
            {
                throw new AuthException("User with this NFC UID already exists.", "NFC_UID_ALREADY_EXISTS");
            }
        }

        var user = new User
        {
            Id = Guid.NewGuid(),
            Name = request.Name.Trim(),
            Email = normalizedEmail,
            UserName = normalizedEmail,
            NfcUid = trimmedNfc,
            IsActive = true,
            CreatedAt = UtcNow()
        };

        var result = await userManager.CreateAsync(user, request.Password);
        if (!result.Succeeded)
        {
            var errors = string.Join(", ", result.Errors.Select(e => e.Description));
            throw new AuthException($"Registration failed: {errors}", "REGISTRATION_FAILED");
        }

        if (await roleManager.RoleExistsAsync(UserRoles.Customer))
        {
            var roleResult = await userManager.AddToRoleAsync(user, UserRoles.Customer);
            if (!roleResult.Succeeded)
            {
                await userManager.DeleteAsync(user);
                var errors = string.Join(", ", roleResult.Errors.Select(e => e.Description));
                throw new AuthException($"Registration failed while assigning role: {errors}", "REGISTRATION_FAILED");
            }
        }

        var roles = await userManager.GetRolesAsync(user);
        return await CreateAuthResponseAsync(user, roles, cancellationToken);
    }

    public async Task<AuthResponse> LoginAsync(LoginRequest request, CancellationToken cancellationToken = default)
    {
        var user = await userManager.FindByEmailAsync(request.Email.Trim().ToLowerInvariant());
        if (user == null || !user.IsActive)
        {
            throw new UnauthorizedException("Invalid credentials.", "INVALID_CREDENTIALS");
        }

        if (await userManager.IsLockedOutAsync(user))
        {
            throw new UnauthorizedException(
                "Account is temporarily locked due to multiple failed login attempts. Try again later.",
                "ACCOUNT_LOCKED");
        }

        var isPasswordValid = await userManager.CheckPasswordAsync(user, request.Password);
        if (!isPasswordValid)
        {
            await userManager.AccessFailedAsync(user);
            throw new UnauthorizedException("Invalid credentials.", "INVALID_CREDENTIALS");
        }

        await userManager.ResetAccessFailedCountAsync(user);
        var roles = await userManager.GetRolesAsync(user);
        return await CreateAuthResponseAsync(user, roles, cancellationToken);
    }

    public async Task<AuthResponse> LoginWithNfcAsync(NfcLoginRequest request, CancellationToken cancellationToken = default)
    {
        var trimmedNfc = request.NfcUid.Trim();
        var user = await dbContext.Users.FirstOrDefaultAsync(u => u.NfcUid == trimmedNfc, cancellationToken);
        if (user == null || !user.IsActive)
        {
            throw new UnauthorizedException("Invalid NFC credentials or user is inactive.", "INVALID_NFC_CREDENTIALS");
        }

        if (await userManager.IsLockedOutAsync(user))
        {
            throw new UnauthorizedException("Account is temporarily locked.", "ACCOUNT_LOCKED");
        }

        var roles = await userManager.GetRolesAsync(user);
        if (roles.Any(r =>
                string.Equals(r, UserRoles.Admin, StringComparison.OrdinalIgnoreCase)
                || string.Equals(r, UserRoles.Staff, StringComparison.OrdinalIgnoreCase)))
        {
            throw new UnauthorizedException(
                "NFC login is not permitted for staff or administrator accounts.",
                "NFC_LOGIN_FORBIDDEN");
        }

        return await CreateAuthResponseAsync(user, roles, cancellationToken);
    }

    public async Task<AuthResponse> RefreshTokenAsync(RefreshTokenRequest request, CancellationToken cancellationToken = default)
    {
        var principal = GetPrincipalFromExpiredToken(request.AccessToken);
        var userIdClaim = principal.FindFirst(ClaimTypes.NameIdentifier)?.Value;

        if (!Guid.TryParse(userIdClaim, out var userId))
        {
            throw new UnauthorizedException("Invalid access token.", "INVALID_ACCESS_TOKEN");
        }

        var user = await userManager.FindByIdAsync(userId.ToString());
        if (user == null || !user.IsActive)
        {
            throw new UnauthorizedException("User no longer exists or is inactive.", "USER_INACTIVE");
        }

        var now = UtcNow();
        var tokenHash = TokenHasher.HashToken(request.RefreshToken);

        // Atomic conditional revoke prevents concurrent refresh races from issuing duplicate token pairs.
        var revokedRows = await dbContext.RefreshTokens
            .Where(t => t.Token == tokenHash
                && t.UserId == userId
                && t.RevokedAtUtc == null
                && t.ExpiresAtUtc > now)
            .ExecuteUpdateAsync(
                setters => setters.SetProperty(t => t.RevokedAtUtc, now),
                cancellationToken);

        if (revokedRows == 0)
        {
            throw new UnauthorizedException("Invalid or expired refresh token.", "INVALID_REFRESH_TOKEN");
        }

        var roles = await userManager.GetRolesAsync(user);
        return await CreateAuthResponseAsync(user, roles, cancellationToken);
    }

    public async Task RevokeTokenAsync(Guid userId, string refreshToken, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(refreshToken))
            return;

        var now = UtcNow();
        var tokenHash = TokenHasher.HashToken(refreshToken);

        await dbContext.RefreshTokens
            .Where(t => t.Token == tokenHash && t.UserId == userId && t.RevokedAtUtc == null)
            .ExecuteUpdateAsync(
                setters => setters.SetProperty(t => t.RevokedAtUtc, now),
                cancellationToken);
    }

    public async Task<UserDto> GetCurrentUserAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        var user = await userManager.FindByIdAsync(userId.ToString());
        if (user == null)
        {
            throw new NotFoundException("User not found.", "USER_NOT_FOUND");
        }

        var roles = await userManager.GetRolesAsync(user);
        return new UserDto(
            user.Id,
            user.Name,
            user.Email ?? string.Empty,
            user.NfcUid,
            user.IsActive,
            roles.ToList(),
            user.CreatedAt);
    }

    private async Task<AuthResponse> CreateAuthResponseAsync(
        User user,
        IEnumerable<string> roles,
        CancellationToken cancellationToken)
    {
        var roleList = roles.ToList();
        var (accessToken, expiresAtUtc) = tokenGenerator.GenerateAccessToken(user, roleList);
        var (refreshTokenString, refreshExpiresAtUtc) = tokenGenerator.GenerateRefreshToken();

        var refreshTokenEntity = new RefreshToken
        {
            Id = Guid.NewGuid(),
            UserId = user.Id,
            Token = TokenHasher.HashToken(refreshTokenString),
            ExpiresAtUtc = refreshExpiresAtUtc,
            CreatedAtUtc = UtcNow()
        };

        dbContext.RefreshTokens.Add(refreshTokenEntity);
        await dbContext.SaveChangesAsync(cancellationToken);

        return new AuthResponse(
            user.Id,
            user.Name,
            user.Email ?? string.Empty,
            roleList,
            accessToken,
            refreshTokenString,
            expiresAtUtc);
    }

    private ClaimsPrincipal GetPrincipalFromExpiredToken(string token)
    {
        var tokenValidationParameters = new TokenValidationParameters
        {
            ValidateAudience = !string.IsNullOrWhiteSpace(_jwtOptions.Audience),
            ValidAudience = _jwtOptions.Audience,
            ValidateIssuer = !string.IsNullOrWhiteSpace(_jwtOptions.Issuer),
            ValidIssuer = _jwtOptions.Issuer,
            ValidateIssuerSigningKey = true,
            IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(_jwtOptions.SecretKey)),
            ValidateLifetime = false
        };

        var tokenHandler = new JwtSecurityTokenHandler();
        ClaimsPrincipal principal;
        SecurityToken securityToken;
        try
        {
            principal = tokenHandler.ValidateToken(token, tokenValidationParameters, out securityToken);
        }
        catch (Exception ex) when (ex is SecurityTokenException or ArgumentException)
        {
            throw new UnauthorizedException("Invalid access token.", "INVALID_ACCESS_TOKEN");
        }

        if (securityToken is not JwtSecurityToken jwtSecurityToken ||
            !jwtSecurityToken.Header.Alg.Equals(SecurityAlgorithms.HmacSha256, StringComparison.InvariantCultureIgnoreCase))
        {
            throw new UnauthorizedException("Invalid token signature algorithm.", "INVALID_ACCESS_TOKEN");
        }

        return principal;
    }
}
