namespace SARE.Application.Common.Interfaces;

public sealed record ShelfCorrelationWorkItem(
    Guid SessionId,
    Guid CartMovementId,
    IReadOnlyDictionary<Guid, int> EnteredVariants);

public interface IShelfCorrelationQueue
{
    bool TryEnqueue(ShelfCorrelationWorkItem item);
    IAsyncEnumerable<ShelfCorrelationWorkItem> ReadAllAsync(CancellationToken ct);
}
