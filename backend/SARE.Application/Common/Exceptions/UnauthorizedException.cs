namespace SARE.Application.Common.Exceptions;

public class UnauthorizedException(string message = "You are not authorized to perform this action.", string? errorCode = "UNAUTHORIZED")
    : AppException(message, 401, "Unauthorized.", errorCode);
