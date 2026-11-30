using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using SARE.Application.Common.Interfaces;

namespace SARE.Application.Services;

public sealed class ShelfCorrelationChannel(ILogger<ShelfCorrelationChannel> logger) : IShelfCorrelationQueue
{
    private readonly Channel<ShelfCorrelationWorkItem> _channel = Channel.CreateBounded<ShelfCorrelationWorkItem>(
        new BoundedChannelOptions(10_000)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false
        });

    public bool TryEnqueue(ShelfCorrelationWorkItem item)
    {
        var written = _channel.Writer.TryWrite(item);
        if (!written)
        {
            logger.LogWarning(
                "Shelf correlation queue could not enqueue cart movement {CartMovementId} for session {SessionId}.",
                item.CartMovementId, item.SessionId);
        }
        return written;
    }

    public IAsyncEnumerable<ShelfCorrelationWorkItem> ReadAllAsync(CancellationToken ct) =>
        _channel.Reader.ReadAllAsync(ct);
}
