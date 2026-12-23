using Npgsql;
using Xunit;

namespace Promotions.Tests;

// Запуск: PROMOTIONS_TEST_DB указывает на отдельную БД для тестов.
public sealed class DatabaseFactAttribute : FactAttribute
{
    public DatabaseFactAttribute()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("PROMOTIONS_TEST_DB")))
            Skip = "Set PROMOTIONS_TEST_DB to a dedicated PostgreSQL database";
    }
}

public class PostgresTests
{
    private static async Task<(NpgsqlDataSource Db, DiscountStore Store, Basket Basket)> Setup(int limit)
    {
        var db = NpgsqlDataSource.Create(Environment.GetEnvironmentVariable("PROMOTIONS_TEST_DB")!);
        await Migrator.ApplyAsync(db);
        var store = new DiscountStore(db, TimeProvider.System);
        var category = Guid.NewGuid();
        var code = await store.CreateAsync(new(Guid.NewGuid().ToString("N"), [category], 10, limit, null), default);
        return (db, store, new(Guid.NewGuid(), code.Code, [new(category, 1000)]));
    }

    private static ConfirmPurchase Command(Basket basket) =>
        new(Guid.NewGuid(), basket.BuyerId, basket.Code, basket.Categories, 900);

    [DatabaseFact]
    public async Task One_of_thirty_two_buyers_gets_the_last_use()
    {
        var (db, store, basket) = await Setup(1);
        await using var cleanup = db;
        var attempts = Enumerable.Range(0, 32).Select(_ => Command(basket with { BuyerId = Guid.NewGuid() }));
        var outcomes = await Task.WhenAll(attempts.Select(c => store.ConfirmAsync(c, default)));
        Assert.Single(outcomes, r => r.Approved);
        Assert.Equal(31, outcomes.Count(r => r.Reason == "limit_reached"));
        Assert.Equal(0, (await store.GetAsync(basket.Code, default))!.Remaining);
    }

    [DatabaseFact]
    public async Task Replays_preserve_result_and_another_purchase_cannot_reuse_code()
    {
        var (db, store, basket) = await Setup(2);
        await using var cleanup = db;
        var command = Command(basket);
        var results = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => store.ConfirmAsync(command, default)));
        Assert.All(results, r => Assert.Equal(results[0], r));
        Assert.True(results[0].Approved);
        Assert.Equal("already_used", (await store.ConfirmAsync(Command(basket), default)).Reason);
        Assert.Equal("purchase_id_conflict", (await Assert.ThrowsAsync<DomainError>(() =>
            store.ConfirmAsync(command with { AgreedTotalRub = 999 }, default))).Message);
        Assert.Equal(1, (await store.GetAsync(basket.Code, default))!.Remaining);
    }

    [DatabaseFact]
    public async Task Preview_and_changed_total_do_not_consume_limit()
    {
        var (db, store, basket) = await Setup(1);
        await using var cleanup = db;
        Assert.True((await store.PreviewAsync(basket, default)).Allowed);
        var cmd = Command(basket) with { AgreedTotalRub = 888 };
        var refusal = await store.ConfirmAsync(cmd, default);
        Assert.Equal("total_changed", refusal.Reason);
        Assert.Equal(900, refusal.TotalRub);
        Assert.Equal(refusal, await store.DecisionAsync(cmd.PurchaseId, default));
        Assert.Equal(1, (await store.GetAsync(basket.Code, default))!.Remaining);
        Assert.True((await store.ConfirmAsync(Command(basket), default)).Approved);
    }

    [DatabaseFact]
    public async Task Catalog_gets_best_active_campaign_per_category()
    {
        var (db, store, basket) = await Setup(1);
        await using var cleanup = db;
        var id = basket.Categories[0].CategoryId;
        await using var cmd = db.CreateCommand("""
            INSERT INTO promotions.campaigns(category_id,percent,starts_at,ends_at) VALUES
              ($1,7,now()-interval '1 hour',now()+interval '1 hour'),
              ($1,15,now()-interval '1 hour',now()+interval '1 hour'),
              ($1,90,now()-interval '2 hours',now()-interval '1 hour')
            """);
        cmd.Parameters.AddWithValue(id);
        await cmd.ExecuteNonQueryAsync();
        Assert.Equal(new Campaign(id, 15), Assert.Single(await store.CampaignsAsync([id], default)));
    }
}
