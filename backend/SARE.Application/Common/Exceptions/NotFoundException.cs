namespace SARE.Application.Common.Exceptions;

public class NotFoundException : AppException
{
    public NotFoundException(string message, string? errorCode = "NOT_FOUND")
        : base(message, 404, "Resource not found.", errorCode)
    {
    }

    public NotFoundException(string entityName, object key, string? errorCode = "NOT_FOUND")
        : base($"Resource '{entityName}' with identifier ({key}) was not found.", 404, "Resource not found.", errorCode)
    {
    }
}
