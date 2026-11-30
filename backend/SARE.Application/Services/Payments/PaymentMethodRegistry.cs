using SARE.Application.Common.Exceptions;
using SARE.Application.Common.Interfaces.Payments;

namespace SARE.Application.Services.Payments;

public sealed class PaymentMethodRegistry : IPaymentMethodRegistry
{
    private readonly Dictionary<string, IPaymentMethodHandler> _handlers;

    public PaymentMethodRegistry(IEnumerable<IPaymentMethodHandler> handlers)
    {
        _handlers = new Dictionary<string, IPaymentMethodHandler>(StringComparer.OrdinalIgnoreCase);
        foreach (var handler in handlers)
        {
            var key = handler.ProviderKey.Trim().ToLowerInvariant();
            if (string.IsNullOrWhiteSpace(key))
                throw new InvalidOperationException($"Payment handler '{handler.GetType().Name}' has an empty ProviderKey.");
            if (!_handlers.TryAdd(key, handler))
                throw new InvalidOperationException($"Duplicate payment handler registered for provider '{key}'.");
        }
    }

    public IReadOnlyCollection<string> RegisteredProviders => _handlers.Keys;

    public bool IsRegistered(string providerKey) =>
        !string.IsNullOrWhiteSpace(providerKey) && _handlers.ContainsKey(providerKey.Trim());

    public IPaymentMethodHandler? Find(string providerKey) =>
        string.IsNullOrWhiteSpace(providerKey) ? null : _handlers.GetValueOrDefault(providerKey.Trim());

    public IPaymentMethodHandler GetRequired(string providerKey) =>
        Find(providerKey) ?? throw new ConflictException(
            $"Payment provider '{providerKey}' is not registered on this server.",
            "PROVIDER_NOT_REGISTERED");
}
