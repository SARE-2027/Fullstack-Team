using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using SARE.Application.Common.Interfaces.Payments;

namespace SARE.Infrastructure.Payments;

internal static class PaymentHandlerHelpers
{
    private const string ReferenceAlphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";

    public static string GenerateReferenceCode(string prefix = "SARE")
    {
        Span<byte> bytes = stackalloc byte[6];
        RandomNumberGenerator.Fill(bytes);
        Span<char> chars = stackalloc char[6];
        for (var i = 0; i < 6; i++)
        {
            chars[i] = ReferenceAlphabet[bytes[i] % ReferenceAlphabet.Length];
        }

        return $"{prefix}-{new string(chars)}";
    }

    public static string? ReadStringSetting(string? settingsJson, string key)
    {
        if (string.IsNullOrWhiteSpace(settingsJson)) return null;
        try
        {
            using var doc = JsonDocument.Parse(settingsJson);
            if (doc.RootElement.TryGetProperty(key, out var prop) && prop.ValueKind == JsonValueKind.String)
            {
                var value = prop.GetString()?.Trim();
                return string.IsNullOrEmpty(value) ? null : value;
            }
        }
        catch (JsonException)
        {
        }

        return null;
    }
}

public static class PaymentServiceCollectionExtensions
{
    /// <summary>
    /// Registers a pluggable payment method handler in the DI container.
    /// </summary>
    public static IServiceCollection AddPaymentMethod<THandler>(this IServiceCollection services)
        where THandler : class, IPaymentMethodHandler
    {
        services.AddScoped<IPaymentMethodHandler, THandler>();
        return services;
    }
}
