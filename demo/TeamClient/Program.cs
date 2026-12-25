using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Confluent.Kafka;
using Grpc.Net.Client;
using Promotions.Wire;

var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
var book = "00000000-0000-0000-0000-000000000001";
var game = "00000000-0000-0000-0000-000000000002";
var broker = Environment.GetEnvironmentVariable("KAFKA_BROKER") ?? "127.0.0.1:29092";
var httpUrl = Environment.GetEnvironmentVariable("PROMO_HTTP") ?? "http://127.0.0.1:5180";
var grpcUrl = Environment.GetEnvironmentVariable("PROMO_GRPC") ?? "http://127.0.0.1:5181";
using var http = new HttpClient { BaseAddress = new Uri(httpUrl) };
using var channel = GrpcChannel.ForAddress(grpcUrl);
var rpc = new Discounts.DiscountsClient(channel);
using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
var ct = timeout.Token;

var campaigns = await rpc.ListCampaignsAsync(new CampaignFilter { CategoryIds = { book } }, cancellationToken: ct);
Check(campaigns.Campaigns.Single().Percent == 15, "gRPC: каталог получил лучшую из акций 7% и 15%");
var code = "BOOK-" + Guid.NewGuid().ToString("N");
var created = await http.PostAsJsonAsync("/v1/codes", new { code, categoryIds = new[] { book }, percent = 10, useLimit = 1,
    expiresAt = DateTimeOffset.UtcNow.AddDays(1) }, ct);
Check(created.StatusCode == HttpStatusCode.Created, "HTTP: создан код с лимитом 1");
var buyer = Guid.NewGuid();
var quote = await rpc.PreviewAsync(new PreviewRequest { Code = code, BuyerId = buyer.ToString(),
    Categories = { new CategoryAmount { CategoryId = book, AmountRub = 1000 }, new CategoryAmount { CategoryId = game, AmountRub = 500 } } },
    cancellationToken: ct);
Check(quote.Allowed && quote.DiscountRub == 100 && quote.TotalRub == 1400, "gRPC: из 1 500 ₽ скидка на книги составила 100 ₽");
async Task<int> Remaining() => (await http.GetFromJsonAsync<JsonElement>("/v1/codes/" + code, ct)).GetProperty("remaining").GetInt32();
Check(await Remaining() == 1, "HTTP: предварительный расчёт сохранил последнее применение");

const string commands = "cart.promo-confirm.v1", decisions = "promotions.purchase-decided.v1", invalid = "promotions.invalid-command.v1";
using var producer = new ProducerBuilder<string, string>(new ProducerConfig { BootstrapServers = broker, EnableIdempotence = true }).Build();
using var consumer = new ConsumerBuilder<string, string>(new ConsumerConfig { BootstrapServers = broker,
    GroupId = "demo-" + Guid.NewGuid().ToString("N"), EnableAutoCommit = false }).Build();
using var admin = new AdminClientBuilder(new AdminClientConfig { BootstrapServers = broker }).Build();
// Фиксируем границу до отправки, чтобы демонстрацию можно было повторять на заполненном брокере.
var offsets = new List<TopicPartitionOffset>();
foreach (var topic in new[] { decisions, invalid })
{
    foreach (var p in admin.GetMetadata(topic, TimeSpan.FromSeconds(8)).Topics.Single(t => t.Topic == topic).Partitions)
    {
        var tp = new TopicPartition(topic, p.PartitionId);
        offsets.Add(new(tp, consumer.QueryWatermarkOffsets(tp, TimeSpan.FromSeconds(8)).High));
    }
}
consumer.Assign(offsets);
var categories = new[] { new { categoryId = book, amountRub = 1000 }, new { categoryId = game, amountRub = 500 } };
async Task Send(Guid id, Guid customer, int agreed)
{
    var value = JsonSerializer.Serialize(new { purchaseId = id, buyerId = customer, code, categories, agreedTotalRub = agreed }, json);
    await producer.ProduceAsync(commands, new() { Key = id.ToString(), Value = value }, ct);
}
JsonElement Receive(string topic, Func<JsonElement, bool> match)
{
    while (true)
    {
        var item = consumer.Consume(ct);
        if (item.Topic != topic) continue;
        var body = JsonSerializer.Deserialize<JsonElement>(item.Message.Value);
        if (match(body)) return body;
    }
}
string Reason(Guid id) => Receive(decisions, e => e.GetProperty("purchaseId").GetGuid() == id).GetProperty("reason").GetString()!;
var stale = Guid.NewGuid();
await Send(stale, buyer, 1300);
Check(Reason(stale) == "total_changed" && await Remaining() == 1, "Kafka: изменённый итог отклонён, лимит сохранён");

var purchase = Guid.NewGuid();
await Send(purchase, buyer, 1400);
Check(Reason(purchase) == "ok", "Kafka: получено решение об успешной покупке " + purchase);
await Send(purchase, buyer, 1400);
await Send(purchase, buyer, 1);
var diagnostic = Receive(invalid, e => e.GetProperty("key").GetString() == purchase.ToString());
Check(diagnostic.GetProperty("reason").GetString() == "purchase_id_conflict", "Kafka: выявлена подмена суммы при повторе purchaseId");
var decision = await http.GetFromJsonAsync<JsonElement>("/v1/purchases/" + purchase, ct);
Check(decision.GetProperty("approved").GetBoolean() && await Remaining() == 0, "HTTP: исходное решение доступно после повтора, остаток 0");
var other = Guid.NewGuid();
await Send(other, Guid.NewGuid(), 1400);
Check(Reason(other) == "limit_reached", "Kafka: для следующего покупателя лимит исчерпан");

static void Check(bool success, string message)
{
    if (!success) throw new InvalidOperationException(message);
    Console.WriteLine(message);
}
