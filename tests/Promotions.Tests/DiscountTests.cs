using Xunit;

namespace Promotions.Tests;

public class DiscountTests
{
    private static readonly Guid Books = Guid.NewGuid(), Games = Guid.NewGuid();
    private static readonly Basket Mixed = new(Guid.NewGuid(), "BOOK", [new(Books, 1009), new(Games, 500)]);
    private static readonly PromoCode Code = new("BOOK", [Books], 10, 2, 2, null);

    [Fact]
    public void Mixed_basket_rounds_only_the_eligible_discount_down()
    {
        Assert.Equal(new Quote(true, "ok", 1509, 100, 1409), Discounts.Calculate(Mixed, Code, false, DateTimeOffset.UtcNow));
    }

    [Fact]
    public void Expiration_is_exclusive()
    {
        var now = DateTimeOffset.UtcNow;
        Assert.Equal("expired", Discounts.Calculate(Mixed, Code with { ExpiresAt = now }, false, now).Reason);
    }

    [Fact]
    public void Duplicate_category_totals_are_invalid()
    {
        Assert.Throws<DomainError>(() => Discounts.Normalize(Mixed with { Categories = [new(Books, 10), new(Books, 20)] }));
    }

    [Fact]
    public void Ineligible_basket_has_no_discount()
    {
        Assert.Equal("no_eligible_amount", Discounts.Calculate(Mixed, Code with { CategoryIds = [Guid.NewGuid()] }, false, DateTimeOffset.UtcNow).Reason);
    }
}
