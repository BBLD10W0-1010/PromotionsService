using System.Text.Json;
using Confluent.Kafka;
using Npgsql;
using Prometheus;

namespace Promotions;

public static class Topics
{
    public const string Commands = "cart.promo-confirm.v1";
    public const string Decisions = "promotions.purchase-decided.v1";
    public const string Invalid = "promotions.invalid-command.v1";
}

public sealed class ConfirmationConsumer(IConfiguration config, DiscountStore store, IProducer<string, string> producer,
    ILogger<ConfirmationConsumer> log) : BackgroundService
{
    private static readonly Counter Handled = Metrics.CreateCounter("promo_commands_total",
        "Committed command deliveries including replays.", new CounterConfiguration { LabelNames = ["outcome"] });

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            using var consumer = new ConsumerBuilder<string, string>(new ConsumerConfig
            {
                BootstrapServers = config["Kafka:BootstrapServers"], GroupId = "promotions-confirm-v1",
                AutoOffsetReset = AutoOffsetReset.Earliest, EnableAutoCommit = false, EnableAutoOffsetStore = false
            }).Build();
            try
            {
                consumer.Subscribe(Topics.Commands);
                while (!stoppingToken.IsCancellationRequested)
                {
                    var item = consumer.Consume(stoppingToken);
                    var outcome = await HandleAsync(item, stoppingToken);
                    consumer.Commit(item);
                    Handled.WithLabels(outcome).Inc();
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception e)
            {
                log.LogWarning(e, "Command processing interrupted. Resuming at the committed offset");
                await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);
            }
            finally { consumer.Close(); }
        }
    }

    private async Task<string> HandleAsync(ConsumeResult<string, string> item, CancellationToken ct)
    {
        try
        {
            var command = JsonSerializer.Deserialize<ConfirmPurchase>(item.Message.Value ?? "null", DiscountStore.Json)
                ?? throw new DomainError("missing_command");
            if (!Guid.TryParse(item.Message.Key, out var key) || key != command.PurchaseId)
                throw new DomainError("invalid_key");
            var result = await store.ConfirmAsync(command, ct);
            return result.Approved ? "approved" : "rejected";
        }
        catch (Exception e) when (e is DomainError or JsonException)
        {
            var reason = e is DomainError ? e.Message : "invalid_json";
            var origin = new { topic = item.Topic, partition = item.Partition.Value, offset = item.Offset.Value,
                key = item.Message.Key, reason, payload = item.Message.Value };
            await producer.ProduceAsync(Topics.Invalid, new() { Key = $"{item.Topic}:{item.Partition.Value}:{item.Offset.Value}",
                Value = JsonSerializer.Serialize(origin, DiscountStore.Json) }, ct);
            return "invalid";
        }
    }
}

public sealed class DecisionPublisher(NpgsqlDataSource database, IProducer<string, string> producer,
    ILogger<DecisionPublisher> log) : BackgroundService
{
    private static readonly Counter Published = Metrics.CreateCounter("promo_decisions_published_total", "Acknowledged outbox publications.");

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (!await PublishOneAsync(stoppingToken))
                    await Task.Delay(250, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception e)
            {
                log.LogWarning(e, "Outbox delivery failed. The pending decision will be retried");
                await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);
            }
        }
    }

    private async Task<bool> PublishOneAsync(CancellationToken ct)
    {
        await using var connection = await database.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        await using var select = new NpgsqlCommand("""
            SELECT o.purchase_id, d.result::text FROM promotions.outbox o
            JOIN promotions.decisions d USING (purchase_id)
            WHERE o.published_at IS NULL ORDER BY o.created_at
            LIMIT 1 FOR UPDATE OF o SKIP LOCKED
            """, connection);
        Guid id;
        string payload;
        await using (var r = await select.ExecuteReaderAsync(ct))
        {
            if (!await r.ReadAsync(ct)) return false;
            id = r.GetGuid(0);
            payload = r.GetString(1);
        }
        await producer.ProduceAsync(Topics.Decisions, new() { Key = id.ToString(), Value = payload }, ct);
        await using var mark = new NpgsqlCommand("UPDATE promotions.outbox SET published_at=now() WHERE purchase_id=$1", connection);
        mark.Parameters.AddWithValue(id);
        await mark.ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);
        Published.Inc();
        return true;
    }
}
