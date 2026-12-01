namespace SARE.Application.Common.Exceptions;

public class ForbiddenException(string message = "You do not have permission to perform this action.", string? errorCode = "FORBIDDEN")
    : AppException(message, 403, "Forbidden.", errorCode);
