namespace ApexFutures.Models;

public sealed record OrderBookSnapshot(
    decimal BestBid,
    decimal BestAsk,
    decimal BidVolumeTop15,
    decimal AskVolumeTop15,
    decimal MaxBidWallPrice,
    decimal MaxBidWallQty,
    decimal MaxAskWallPrice,
    decimal MaxAskWallQty)
{
    public decimal ImbalanceRatio => AskVolumeTop15 > 0 ? BidVolumeTop15 / AskVolumeTop15 : 1m;
}
