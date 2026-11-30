using FluentValidation;
using SARE.Application.Common.Exceptions;
using SARE.Application.Common.Interfaces.Payments;
using SARE.Application.DTOs.Payments;
using SARE.Domain.Payments;

namespace SARE.Application.Services.Payments;

public sealed class PaymentMethodAdminService(
    IPaymentRepository payments,
    IPaymentMethodRegistry registry,
    IValidator<CreatePaymentMethodRequest> createValidator,
    IValidator<UpdatePaymentMethodRequest> updateValidator) : IPaymentMethodAdminService
{
    public async Task<IReadOnlyList<PaymentMethodAdminResponse>> GetAllAsync(CancellationToken ct = default)
    {
        var methods = await payments.GetPaymentMethodsAsync(enabledOnly: false, ct);
        return methods.Select(ToAdminResponse).ToList();
    }

    public async Task<PaymentMethodAdminResponse> GetByCodeAsync(string code, CancellationToken ct = default)
    {
        var normalized = NormalizeCode(code);
        var method = await payments.GetPaymentMethodByCodeAsync(normalized, ct)
            ?? throw new NotFoundException("PaymentMethod", normalized);
        return ToAdminResponse(method);
    }

    public async Task<PaymentMethodAdminResponse> CreateAsync(CreatePaymentMethodRequest request, CancellationToken ct = default)
    {
        var normalized = request with
        {
            Code = NormalizeCode(request.Code),
            ProviderKey = NormalizeCode(request.ProviderKey),
            NameAr = request.NameAr.Trim(),
            NameEn = request.NameEn.Trim(),
            DescriptionAr = TrimOrNull(request.DescriptionAr),
            DescriptionEn = TrimOrNull(request.DescriptionEn),
            IconKey = TrimOrNull(request.IconKey),
            SettingsJson = TrimOrNull(request.SettingsJson)
        };
        await createValidator.ValidateAndThrowAsync(normalized, ct);

        if (!registry.IsRegistered(normalized.ProviderKey))
        {
            throw new BusinessRuleException(
                $"Unknown payment provider '{normalized.ProviderKey}'. Registered providers: {string.Join(", ", registry.RegisteredProviders)}.",
                "UNKNOWN_PAYMENT_PROVIDER");
        }

        if (await payments.GetPaymentMethodByCodeAsync(normalized.Code, ct) is not null)
            throw new ConflictException($"Payment method '{normalized.Code}' already exists.", "PAYMENT_METHOD_EXISTS");

        var method = new PaymentMethod
        {
            Code = normalized.Code,
            ProviderKey = normalized.ProviderKey,
            NameAr = normalized.NameAr,
            NameEn = normalized.NameEn,
            DescriptionAr = normalized.DescriptionAr,
            DescriptionEn = normalized.DescriptionEn,
            IconKey = normalized.IconKey,
            IsEnabled = normalized.IsEnabled,
            SortOrder = normalized.SortOrder,
            RequiresAuthenticatedUser = normalized.RequiresAuthenticatedUser,
            SupportsKiosk = normalized.SupportsKiosk,
            SupportsMobile = normalized.SupportsMobile,
            SupportsWalletTopUp = normalized.SupportsWalletTopUp,
            MinAmountMinor = normalized.MinAmountMinor,
            MaxAmountMinor = normalized.MaxAmountMinor,
            ExpiresInSeconds = normalized.ExpiresInSeconds,
            SettingsJson = normalized.SettingsJson,
            UpdatedAtUtc = DateTime.UtcNow
        };

        await payments.AddPaymentMethodAsync(method, ct);
        return ToAdminResponse(method);
    }

    public async Task<PaymentMethodAdminResponse> UpdateAsync(string code, UpdatePaymentMethodRequest request, CancellationToken ct = default)
    {
        var normalizedCode = NormalizeCode(code);
        var normalized = request with
        {
            NameAr = request.NameAr.Trim(),
            NameEn = request.NameEn.Trim(),
            DescriptionAr = TrimOrNull(request.DescriptionAr),
            DescriptionEn = TrimOrNull(request.DescriptionEn),
            IconKey = TrimOrNull(request.IconKey),
            SettingsJson = TrimOrNull(request.SettingsJson)
        };
        await updateValidator.ValidateAndThrowAsync(normalized, ct);

        var method = await payments.GetPaymentMethodByCodeAsync(normalizedCode, ct)
            ?? throw new NotFoundException("PaymentMethod", normalizedCode);

        method.NameAr = normalized.NameAr;
        method.NameEn = normalized.NameEn;
        method.DescriptionAr = normalized.DescriptionAr;
        method.DescriptionEn = normalized.DescriptionEn;
        method.IconKey = normalized.IconKey;
        method.IsEnabled = normalized.IsEnabled;
        method.SortOrder = normalized.SortOrder;
        method.RequiresAuthenticatedUser = normalized.RequiresAuthenticatedUser;
        method.SupportsKiosk = normalized.SupportsKiosk;
        method.SupportsMobile = normalized.SupportsMobile;
        method.SupportsWalletTopUp = normalized.SupportsWalletTopUp;
        method.MinAmountMinor = normalized.MinAmountMinor;
        method.MaxAmountMinor = normalized.MaxAmountMinor;
        method.ExpiresInSeconds = normalized.ExpiresInSeconds;
        method.SettingsJson = normalized.SettingsJson;
        method.UpdatedAtUtc = DateTime.UtcNow;

        await payments.UpdatePaymentMethodAsync(method, ct);
        return ToAdminResponse(method);
    }

    public async Task<PaymentMethodAdminResponse> UpdateStatusAsync(string code, UpdatePaymentMethodStatusRequest request, CancellationToken ct = default)
    {
        var normalizedCode = NormalizeCode(code);
        var method = await payments.GetPaymentMethodByCodeAsync(normalizedCode, ct)
            ?? throw new NotFoundException("PaymentMethod", normalizedCode);

        method.IsEnabled = request.IsEnabled;
        method.UpdatedAtUtc = DateTime.UtcNow;
        await payments.UpdatePaymentMethodAsync(method, ct);
        return ToAdminResponse(method);
    }

    private PaymentMethodAdminResponse ToAdminResponse(PaymentMethod method)
    {
        var handler = registry.Find(method.ProviderKey);
        return new PaymentMethodAdminResponse(
            method.Code,
            method.ProviderKey,
            method.NameAr,
            method.NameEn,
            method.DescriptionAr,
            method.DescriptionEn,
            method.IconKey,
            method.IsEnabled,
            method.SortOrder,
            method.RequiresAuthenticatedUser,
            method.SupportsKiosk,
            method.SupportsMobile,
            method.SupportsWalletTopUp,
            method.MinAmountMinor,
            method.MaxAmountMinor,
            method.ExpiresInSeconds,
            method.SettingsJson,
            HandlerRegistered: handler is not null,
            HandlerAvailable: handler?.IsAvailable == true,
            UpdatedAtUtc: method.UpdatedAtUtc);
    }

    private static string NormalizeCode(string code) => code.Trim().ToLowerInvariant();
    private static string? TrimOrNull(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
