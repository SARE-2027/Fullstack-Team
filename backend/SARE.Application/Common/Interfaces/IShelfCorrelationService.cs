using SARE.Domain.Cart;

namespace SARE.Application.Common.Interfaces;

public interface IShelfCorrelationService
{
    // يعلّم سحوبات الرف المعلّقة المطابقة لدخول معتمد في الكارت بأنها رُبطت بالسلة (لا يغيّر الفاتورة).
    Task CorrelateCartMovementAsync(Guid sessionId, CartMovement movement, CancellationToken ct = default);
    Task ProcessWorkItemAsync(ShelfCorrelationWorkItem item, CancellationToken ct = default);
}
