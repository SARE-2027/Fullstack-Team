using SARE.Domain.Enums;

namespace SARE.Application.DTOs.Cart;

public sealed record SessionQuery(
    SessionStatus? Status = null,
    string? CartId = null,
    BasketState? BasketState = null,
    int Page = 1,
    int PageSize = 20);
