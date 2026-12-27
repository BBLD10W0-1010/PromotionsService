using Npgsql;
using Xunit;

namespace Promotions.Tests;

public class ConfirmationRulesTests
{
    [Fact]
    public void Eligible_categories_are_summed_before_rounding_the_discount()
    {
        Guid first = Guid.NewGuid(), second = Guid.NewGuid();
        var basket = Discounts.Normalize(new(Guid.NewGuid(), " mixed ", [new(first, 9), new(second, 9)]));
        var code = new PromoCode("MIXED", [first, second], 10, 1, 1, null);
        Assert.Equal("MIXED", basket.Code);
        Assert.Equal(new Quote(true, "ok", 18, 1, 17), Discounts.Calculate(basket, code, false, DateTimeOffset.UtcNow));
    }

    [Fact]
    public void Empty_basket_cannot_be_confirmed()
    {
        Assert.Equal("invalid_basket", Assert.Throws<DomainError>(() =>
            Discounts.Normalize(new(Guid.NewGuid(), "BOOK", []))).Message);
    }

    private sealed class ManualTime(DateTimeOffset start) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = start;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [DatabaseFact]
    public async Task Code_expiring_between_preview_and_confirmation_preserves_limit()
    {
        await using var db = NpgsqlDataSource.Create(Environment.GetEnvironmentVariable("PROMOTIONS_TEST_DB")!);
        await Migrator.ApplyAsync(db);
        var clock = new ManualTime(DateTimeOffset.Parse("2026-12-20T12:00:00Z"));
        var store = new DiscountStore(db, clock);
        var category = Guid.NewGuid();
        var expiry = clock.Now.AddMinutes(1);
        var code = await store.CreateAsync(new(Guid.NewGuid().ToString("N"), [category], 20, 1, expiry), default);
        var basket = new Basket(Guid.NewGuid(), code.Code, [new(category, 100)]);
        Assert.True((await store.PreviewAsync(basket, default)).Allowed);
        clock.Now = expiry;
        var cmd = new ConfirmPurchase(Guid.NewGuid(), basket.BuyerId, basket.Code, basket.Categories, 80);
        Assert.Equal("expired", (await store.ConfirmAsync(cmd, default)).Reason);
        Assert.Equal(1, (await store.GetAsync(code.Code, default))!.Remaining);
    }
}
