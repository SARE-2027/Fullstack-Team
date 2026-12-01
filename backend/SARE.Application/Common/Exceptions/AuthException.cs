namespace SARE.Application.Common.Exceptions;

public class AuthException(string message, string? errorCode = "AUTH_ERROR")
    : AppException(message, 400, "Authentication error.", errorCode);
