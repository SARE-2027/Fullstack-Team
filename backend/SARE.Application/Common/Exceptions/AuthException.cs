namespace SARE.Application.Common.Exceptions;

public class AuthException : AppException
{
    public AuthException(string message, string? errorCode = "AUTH_ERROR")
        : base(message, 400, "Authentication error.", errorCode)
    {
    }

    public AuthException(
        string message,
        int statusCode,
        string title = "Authentication error.",
        string? errorCode = "AUTH_ERROR")
        : base(message, statusCode, title, errorCode)
    {
    }
}
