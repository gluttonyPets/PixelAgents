using System.Text.Json;
using Server.Services.AmazonSeller;
using Xunit;

namespace Server.Tests.AmazonSeller;

public class AmazonSellerRequestsTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);

    private static AmazonSellerOptions Options(string op, string? input = null, params (string Key, string Value)[] values)
    {
        var map = values.ToDictionary(v => v.Key, v => v.Value);
        var (o, error) = AmazonSellerConfig.FromConfig(op, k => map.GetValueOrDefault(k, ""), input, Now);
        Assert.Null(error);
        return o!;
    }

    private static string Query(AmazonApiRequest r, string key) =>
        r.Query!.First(q => q.Key == key).Value;

    [Fact]
    public void SearchOrders_UsaLaVersion2026YPideEstadoYTotal()
    {
        var o = Options(AmazonSellerOperations.Orders, null, ("orderStatuses", "SHIPPED,UNSHIPPED"));
        var r = AmazonSellerRequests.SearchOrders(o, 500, "tok");

        Assert.Equal(HttpMethod.Get, r.Method);
        Assert.Equal("/orders/2026-01-01/orders", r.Path);
        Assert.Equal("2026-12-03T12:00:00Z", Query(r, "createdAfter"));
        Assert.Equal("A1RKKUPIHCS9HS", Query(r, "marketplaceIds"));
        Assert.Equal("SHIPPED,UNSHIPPED", Query(r, "fulfillmentStatuses"));
        Assert.Equal("100", Query(r, "maxResultsPerPage"));
        Assert.Equal("FULFILLMENT,PROCEEDS", Query(r, "includedData"));
        Assert.Equal("tok", Query(r, "paginationToken"));
        Assert.DoesNotContain(r.Query!, q => q.Key == "fulfilledBy");
        Assert.Contains("includedData=FULFILLMENT%2CPROCEEDS", r.PathAndQuery);
    }

    [Fact]
    public void ItemOffersBatch_UnaPeticionPorAsin()
    {
        var o = Options(AmazonSellerOperations.Offers, "B0AAAAAAAA B0BBBBBBBB");
        var r = AmazonSellerRequests.ItemOffersBatch(o, o.Identifiers);

        var json = JsonSerializer.Serialize(r.Body);
        using var doc = JsonDocument.Parse(json);
        var requests = doc.RootElement.GetProperty("requests");
        Assert.Equal(2, requests.GetArrayLength());
        Assert.Equal("/products/pricing/v0/items/B0AAAAAAAA/offers", requests[0].GetProperty("uri").GetString());
        Assert.Equal("New", requests[0].GetProperty("ItemCondition").GetString());
    }

    [Fact]
    public void PatchListing_SinAplicarVaEnModoValidacion()
    {
        var o = Options(AmazonSellerOperations.ListingUpdate, null, ("sku", "MI SKU/1"), ("price", "19.99"));
        var preview = AmazonSellerRequests.PatchListing(o, "SELLER", o.ListingChanges[0], "BOTTLE");

        Assert.Equal("PATCH", preview.Method.Method);
        Assert.Equal("/listings/2021-08-01/items/SELLER/MI%20SKU%2F1", preview.Path);
        Assert.Equal("VALIDATION_PREVIEW", Query(preview, "mode"));

        var apply = Options(AmazonSellerOperations.ListingUpdate, null, ("sku", "S"), ("price", "1"), ("applyChanges", "true"));
        var real = AmazonSellerRequests.PatchListing(apply, "SELLER", apply.ListingChanges[0], "BOTTLE");
        Assert.DoesNotContain(real.Query!, q => q.Key == "mode");
    }

    [Fact]
    public void BuildPatches_AtributosConMonedaIdiomaYMarketplace()
    {
        var es = AmazonMarketplaces.Find("ES")!;
        var patches = AmazonSellerRequests.BuildPatches(es, new AmazonListingChange
        {
            Sku = "S",
            Price = 19.99m,
            Quantity = 5,
            Title = "Titulo",
            Bullets = ["Uno", "Dos"],
        });

        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(patches));
        var byPath = doc.RootElement.EnumerateArray().ToDictionary(p => p.GetProperty("path").GetString()!, p => p.GetProperty("value"));

        Assert.Equal(4, byPath.Count);
        var offer = byPath["/attributes/purchasable_offer"][0];
        Assert.Equal("EUR", offer.GetProperty("currency").GetString());
        Assert.Equal(19.99m, offer.GetProperty("our_price")[0].GetProperty("schedule")[0].GetProperty("value_with_tax").GetDecimal());
        Assert.Equal(5, byPath["/attributes/fulfillment_availability"][0].GetProperty("quantity").GetInt32());
        Assert.Equal("es_ES", byPath["/attributes/item_name"][0].GetProperty("language_tag").GetString());
        Assert.Equal(2, byPath["/attributes/bullet_point"].GetArrayLength());
    }

    [Fact]
    public void CreateReport_IncluyeOpcionesYFechas()
    {
        var o = Options(AmazonSellerOperations.Reports, null,
            ("reportType", "GET_SALES_AND_TRAFFIC_REPORT"), ("days", "30"), ("reportOptions", "dateGranularity=DAY"));
        var r = AmazonSellerRequests.CreateReport(o);

        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(r.Body));
        Assert.Equal("GET_SALES_AND_TRAFFIC_REPORT", doc.RootElement.GetProperty("reportType").GetString());
        Assert.Equal("2026-11-10T12:00:00Z", doc.RootElement.GetProperty("dataStartTime").GetString());
        Assert.Equal("DAY", doc.RootElement.GetProperty("reportOptions").GetProperty("dateGranularity").GetString());
    }

    [Fact]
    public void Endpoint_PorRegionYSandbox()
    {
        Assert.Equal("https://sellingpartnerapi-eu.amazon.com", AmazonMarketplaces.Endpoint("eu", false));
        Assert.Equal("https://sandbox.sellingpartnerapi-na.amazon.com", AmazonMarketplaces.Endpoint("na", true));
    }
}
