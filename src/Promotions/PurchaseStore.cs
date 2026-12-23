using System.Text.Json;
using System.Text.Json.Serialization;
using Npgsql;

namespace Promotions;

public sealed record ConfirmPurchase(Guid PurchaseId, Guid BuyerId, string Code, CategoryAmount[] Categories,
    [property: JsonRequired] long AgreedTotalRub);
public sealed record PurchaseDecision(Guid PurchaseId, Guid BuyerId, string Code, bool Approved, string Reason,
    long SubtotalRub, long DiscountRub, long TotalRub);

public sealed partial class DiscountStore
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task<PurchaseDecision?> DecisionAsync(Guid purchaseId, CancellationToken ct)
    {
        await using var cmd = database.CreateCommand("SELECT result::text FROM promotions.decisions WHERE purchase_id=$1");
        cmd.Parameters.AddWithValue(purchaseId);
        return await cmd.ExecuteScalarAsync(ct) is string result ? JsonSerializer.Deserialize<PurchaseDecision>(result, Json) : null;
    }

    public async Task<PurchaseDecision> ConfirmAsync(ConfirmPurchase input, CancellationToken ct)
    {
        if (input.PurchaseId == Guid.Empty || input.AgreedTotalRub is < 0 or > Discounts.MaxSubtotal)
            throw new DomainError("invalid_confirmation");
        var basket = Discounts.Normalize(new(input.BuyerId, input.Code, input.Categories));
        var canonical = JsonSerializer.Serialize(input with { Code = basket.Code, Categories = basket.Categories }, Json);
        await using var connection = await database.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);

        // Один purchaseId обрабатывается последовательно, даже если изменён код в повторном сообщении.
        await using var serialize = new NpgsqlCommand("SELECT pg_advisory_xact_lock(hashtextextended($1, 2003))", connection);
        serialize.Parameters.AddWithValue(input.PurchaseId.ToString());
        await serialize.ExecuteNonQueryAsync(ct);
        await using var replay = new NpgsqlCommand("""
            SELECT command=$2::jsonb, result::text FROM promotions.decisions WHERE purchase_id=$1
            """, connection);
        replay.Parameters.AddWithValue(input.PurchaseId);
        replay.Parameters.AddWithValue(canonical);
        await using (var reader = await replay.ExecuteReaderAsync(ct))
        {
            if (await reader.ReadAsync(ct))
            {
                if (!reader.GetBoolean(0)) throw new DomainError("purchase_id_conflict", 409);
                return JsonSerializer.Deserialize<PurchaseDecision>(reader.GetString(1), Json)!;
            }
        }

        // Блокировка кода действует до commit. Следующий покупатель увидит обновлённый остаток.
        var code = await ReadCodeAsync(connection, basket.Code, true, ct);
        var quote = Discounts.Calculate(basket, code, await UsedAsync(connection, basket, ct), clock.GetUtcNow());
        var reason = quote.Allowed && quote.TotalRub != input.AgreedTotalRub ? "total_changed" : quote.Reason;
        var result = new PurchaseDecision(input.PurchaseId, basket.BuyerId, basket.Code, reason == "ok",
            reason, quote.SubtotalRub, quote.DiscountRub, quote.TotalRub);
        if (result.Approved)
        {
            await using var decrease = new NpgsqlCommand("UPDATE promotions.codes SET remaining=remaining-1 WHERE code=$1", connection);
            decrease.Parameters.AddWithValue(basket.Code);
            await decrease.ExecuteNonQueryAsync(ct);
            await using var use = new NpgsqlCommand("""
                INSERT INTO promotions.redemptions(purchase_id,buyer_id,code,discount_rub) VALUES ($1,$2,$3,$4)
                """, connection);
            use.Parameters.AddWithValue(input.PurchaseId);
            use.Parameters.AddWithValue(basket.BuyerId);
            use.Parameters.AddWithValue(basket.Code);
            use.Parameters.AddWithValue(quote.DiscountRub);
            await use.ExecuteNonQueryAsync(ct);
        }
        await using var save = new NpgsqlCommand("""
            INSERT INTO promotions.decisions(purchase_id,command,result) VALUES ($1,$2::jsonb,$3::jsonb)
            """, connection);
        save.Parameters.AddWithValue(input.PurchaseId);
        save.Parameters.AddWithValue(canonical);
        save.Parameters.AddWithValue(JsonSerializer.Serialize(result, Json));
        await save.ExecuteNonQueryAsync(ct);
        await using var enqueue = new NpgsqlCommand("INSERT INTO promotions.outbox(purchase_id) VALUES ($1)", connection);
        enqueue.Parameters.AddWithValue(input.PurchaseId);
        await enqueue.ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);
        return result;
    }
}
