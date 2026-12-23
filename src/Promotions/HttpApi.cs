namespace Promotions;

public static class HttpApi
{
    public static void MapDiscounts(this WebApplication app)
    {
        app.Use(async (context, next) =>
        {
            try { await next(); }
            catch (DomainError e) when (!context.Response.HasStarted)
            {
                context.Response.StatusCode = e.Status;
                await context.Response.WriteAsJsonAsync(new { reason = e.Message });
            }
        });
        var api = app.MapGroup("/v1");
        api.MapGet("/campaigns", (Guid[] categoryId, DiscountStore store, CancellationToken ct) =>
            store.CampaignsAsync(categoryId, ct));
        api.MapPost("/codes", async (CreateCode input, DiscountStore store, CancellationToken ct) =>
        {
            var code = await store.CreateAsync(input, ct);
            return Results.Created("/v1/codes/" + code.Code, code);
        });
        api.MapGet("/codes/{code}", async (string code, DiscountStore store, CancellationToken ct) =>
            await store.GetAsync(code, ct) ?? throw new DomainError("code_not_found", 404));
        api.MapGet("/purchases/{id:guid}", async (Guid id, DiscountStore store, CancellationToken ct) =>
            await store.DecisionAsync(id, ct) ?? throw new DomainError("decision_not_found", 404));
        api.MapPost("/quotes", async (Basket basket, DiscountStore store, CancellationToken ct) =>
        {
            var quote = await store.PreviewAsync(basket, ct);
            return Results.Json(quote, statusCode: quote.Allowed ? 200 : quote.Reason == "code_not_found" ? 404 : 409);
        });
    }
}
