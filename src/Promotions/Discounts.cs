using System.Text.RegularExpressions;

namespace Promotions;

public sealed record CreateCode(string Code, Guid[] CategoryIds, int Percent, int UseLimit, DateTimeOffset? ExpiresAt);
public sealed record PromoCode(string Code, Guid[] CategoryIds, int Percent, int UseLimit, int Remaining, DateTimeOffset? ExpiresAt);
public sealed record Campaign(Guid CategoryId, int Percent);
public sealed record CategoryAmount(Guid CategoryId, long AmountRub);
public sealed record Basket(Guid BuyerId, string Code, CategoryAmount[] Categories);
public sealed record Quote(bool Allowed, string Reason, long SubtotalRub, long DiscountRub, long TotalRub);

public sealed class DomainError(string reason, int status = 400) : Exception(reason)
{
    public int Status { get; } = status;
}

public static partial class Discounts
{
    // Лимит обеспечивает точное представление сумм даже в JSON-клиентах с числами double.
    public const long MaxSubtotal = 1_000_000_000_000;

    [GeneratedRegex(@"\A[A-Z0-9_-]{1,40}\z", RegexOptions.CultureInvariant)]
    private static partial Regex CodeFormat();

    public static string NormalizeCode(string? value)
    {
        var code = value?.Trim().ToUpperInvariant() ?? "";
        if (!CodeFormat().IsMatch(code)) throw new DomainError("invalid_code");
        return code;
    }

    public static Basket Normalize(Basket input)
    {
        if (input.BuyerId == Guid.Empty || input.Categories is not { Length: > 0 and <= 200 }
            || input.Categories.Any(c => c is null || c.CategoryId == Guid.Empty || c.AmountRub < 0 || c.AmountRub > MaxSubtotal)
            || input.Categories.Sum(c => c.AmountRub) > MaxSubtotal
            || input.Categories.DistinctBy(c => c.CategoryId).Count() != input.Categories.Length)
            throw new DomainError("invalid_basket");
        return input with { Code = NormalizeCode(input.Code), Categories = input.Categories.OrderBy(c => c.CategoryId).ToArray() };
    }

    public static Quote Calculate(Basket basket, PromoCode? code, bool used, DateTimeOffset now)
    {
        var subtotal = basket.Categories.Sum(c => c.AmountRub);
        Quote Deny(string reason) => new(false, reason, subtotal, 0, subtotal);
        if (code is null) return Deny("code_not_found");
        if (code.ExpiresAt <= now) return Deny("expired");
        if (used) return Deny("already_used");
        if (code.Remaining == 0) return Deny("limit_reached");
        var eligible = basket.Categories.Where(c => code.CategoryIds.Contains(c.CategoryId)).Sum(c => c.AmountRub);
        if (eligible == 0) return Deny("no_eligible_amount");
        var discount = eligible * code.Percent / 100;
        if (discount == 0) return Deny("zero_discount");
        return new(true, "ok", subtotal, discount, subtotal - discount);
    }
}
