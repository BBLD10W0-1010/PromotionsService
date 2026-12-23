using Npgsql;
using Promotions;

var builder = WebApplication.CreateBuilder(args);
var connectionString = builder.Configuration.GetConnectionString("Promotions")
    ?? throw new InvalidOperationException("Set ConnectionStrings__Promotions.");
builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(connectionString));
builder.Services.AddGrpc();
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<DiscountStore>();
var app = builder.Build();
var database = app.Services.GetRequiredService<NpgsqlDataSource>();
await Migrator.ApplyAsync(database);
app.MapGrpcService<DiscountRpc>();
app.MapDiscounts();
app.MapGet("/health/ready", async (CancellationToken ct) =>
{
    await using var check = database.CreateCommand("SELECT 1");
    return await check.ExecuteScalarAsync(ct) is 1 ? Results.Ok() : Results.StatusCode(503);
});
await app.RunAsync();
