using Grpc.Core;
using Promotions.Wire;

namespace Promotions;

public sealed class DiscountRpc(DiscountStore store) : Wire.Discounts.DiscountsBase
{
    private static Guid Id(string value) => Guid.TryParse(value, out var guid) && guid != Guid.Empty
        ? guid : throw new RpcException(new Status(StatusCode.InvalidArgument, "invalid_id"));

    public override async Task<CampaignList> ListCampaigns(CampaignFilter request, ServerCallContext context)
    {
        try
        {
            var rows = await store.CampaignsAsync(request.CategoryIds.Select(Id).ToArray(), context.CancellationToken);
            var result = new CampaignList();
            result.Campaigns.AddRange(rows.Select(r => new Wire.Campaign { CategoryId = r.CategoryId.ToString(), Percent = r.Percent }));
            return result;
        }
        catch (DomainError e) { throw new RpcException(new Status(StatusCode.InvalidArgument, e.Message)); }
    }

    public override async Task<QuoteReply> Preview(PreviewRequest request, ServerCallContext context)
    {
        try
        {
            var basket = new Basket(Id(request.BuyerId), request.Code,
                request.Categories.Select(c => new CategoryAmount(Id(c.CategoryId), c.AmountRub)).ToArray());
            var q = await store.PreviewAsync(basket, context.CancellationToken);
            return new() { Allowed = q.Allowed, Reason = q.Reason, SubtotalRub = q.SubtotalRub, DiscountRub = q.DiscountRub, TotalRub = q.TotalRub };
        }
        catch (DomainError e) { throw new RpcException(new Status(StatusCode.InvalidArgument, e.Message)); }
    }
}
