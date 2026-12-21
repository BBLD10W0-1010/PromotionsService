using Npgsql;

namespace Promotions;

public sealed partial class DiscountStore(NpgsqlDataSource database, TimeProvider clock)
{
    public async Task<Campaign[]> CampaignsAsync(Guid[] ids, CancellationToken ct)
    {
        if (ids.Length > 200 || ids.Contains(Guid.Empty)) throw new DomainError("invalid_categories");
        var filter = ids.Length == 0 ? "" : " AND category_id = ANY ($1)";
        await using var cmd = database.CreateCommand("""
            SELECT category_id, max(percent) FROM promotions.campaigns
            WHERE starts_at <= now() AND ends_at > now()
            """ + filter + " GROUP BY category_id ORDER BY category_id");
        if (ids.Length > 0) cmd.Parameters.AddWithValue(ids);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        var result = new List<Campaign>();
        while (await r.ReadAsync(ct)) result.Add(new(r.GetGuid(0), r.GetInt32(1)));
        return result.ToArray();
    }

    public async Task<PromoCode> CreateAsync(CreateCode input, CancellationToken ct)
    {
        var code = Discounts.NormalizeCode(input.Code);
        if (input.CategoryIds is not { Length: > 0 and <= 200 } || input.CategoryIds.Contains(Guid.Empty)
            || input.Percent is < 1 or > 100 || input.UseLimit <= 0 || input.ExpiresAt <= clock.GetUtcNow())
            throw new DomainError("invalid_conditions");
        var ids = input.CategoryIds.Distinct().Order().ToArray();
        var expiry = input.ExpiresAt?.ToUniversalTime();
        await using var cmd = database.CreateCommand("""
            INSERT INTO promotions.codes(code, category_ids, percent, use_limit, remaining, expires_at)
            VALUES ($1,$2,$3,$4,$4,$5) ON CONFLICT DO NOTHING
            """);
        cmd.Parameters.AddWithValue(code);
        cmd.Parameters.AddWithValue(ids);
        cmd.Parameters.AddWithValue(input.Percent);
        cmd.Parameters.AddWithValue(input.UseLimit);
        cmd.Parameters.AddWithValue(NpgsqlTypes.NpgsqlDbType.TimestampTz, (object?)expiry ?? DBNull.Value);
        if (await cmd.ExecuteNonQueryAsync(ct) == 0) throw new DomainError("code_exists", 409);
        return new(code, ids, input.Percent, input.UseLimit, input.UseLimit, expiry);
    }

    private static async Task<PromoCode?> ReadCodeAsync(NpgsqlConnection connection, string code, bool forUpdate, CancellationToken ct)
    {
        const string sql = "SELECT code,category_ids,percent,use_limit,remaining,expires_at FROM promotions.codes WHERE code=$1";
        await using var cmd = new NpgsqlCommand(forUpdate ? sql + " FOR UPDATE" : sql, connection);
        cmd.Parameters.AddWithValue(code);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct)) return null;
        return new(r.GetString(0), r.GetFieldValue<Guid[]>(1), r.GetInt32(2), r.GetInt32(3), r.GetInt32(4),
            r.IsDBNull(5) ? null : r.GetFieldValue<DateTime>(5));
    }

    public async Task<PromoCode?> GetAsync(string code, CancellationToken ct)
    {
        await using var connection = await database.OpenConnectionAsync(ct);
        return await ReadCodeAsync(connection, Discounts.NormalizeCode(code), false, ct);
    }

    private static async Task<bool> UsedAsync(NpgsqlConnection connection, Basket basket, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand("SELECT 1 FROM promotions.redemptions WHERE code=$1 AND buyer_id=$2", connection);
        cmd.Parameters.AddWithValue(basket.Code);
        cmd.Parameters.AddWithValue(basket.BuyerId);
        return await cmd.ExecuteScalarAsync(ct) is not null;
    }

    public async Task<Quote> PreviewAsync(Basket input, CancellationToken ct)
    {
        var basket = Discounts.Normalize(input);
        await using var connection = await database.OpenConnectionAsync(ct);
        var code = await ReadCodeAsync(connection, basket.Code, false, ct);
        return Discounts.Calculate(basket, code, await UsedAsync(connection, basket, ct), clock.GetUtcNow());
    }
}
