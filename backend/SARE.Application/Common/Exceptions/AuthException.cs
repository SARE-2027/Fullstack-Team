namespace SARE.Application.Common.Exceptions;

public class AuthException(
    string message,
    int statusCode = 400,
    string title = "Authentication error.",
    string? errorCode = "AUTH_ERROR")
    : AppException(message, statusCode, title, errorCode);
