using Server.Services;
using Server.Services.AmazonSeller;
using Xunit;

namespace Server.Tests.AmazonSeller;

public class AmazonSellerParsersTests
{
    [Fact]
    public void Pedidos_v2026_TotalEstadoCanalYProductos()
    {
        const string json = """
        {
          "orders": [
            {
              "orderId": "405-1111111-2222222",
              "createdTime": "2026-12-08T10:15:00Z",
              "salesChannel": { "marketplaceId": "A1RKKUPIHCS9HS" },
              "fulfillment": { "fulfillmentStatus": "SHIPPED", "fulfilledBy": "AMAZON" },
              "proceeds": { "grandTotal": { "amount": "39.98", "currencyCode": "EUR" } },
              "orderItems": [
                { "orderItemId": "1", "quantityOrdered": 2,
                  "product": { "asin": "B0AAAAAAAA", "sellerSku": "SKU-1", "price": { "unitPrice": { "amount": 19.99, "currencyCode": "EUR" } } } }
              ]
            },
            {
              "orderId": "405-3333333-4444444",
              "createdTime": "2026-12-09T08:00:00Z",
              "fulfillment": { "fulfillmentStatus": "UNSHIPPED", "fulfilledBy": "MERCHANT" },
              "proceeds": { "grandTotal": { "amount": 10, "currencyCode": "EUR" } },
              "orderItems": [ { "orderItemId": "2", "quantityOrdered": 1, "product": { "asin": "B0BBBBBBBB", "sellerSku": "SKU-2" } } ]
            }
          ],
          "pagination": { "nextToken": "next-page" }
        }
        """;

        var table = AmazonSellerParsers.OrdersTable();
        var token = AmazonSellerParsers.AddOrders(json, table, 100);
        AmazonSellerParsers.SummarizeOrders(table);

        Assert.Equal("next-page", token);
        Assert.Equal(2, table.Rows.Count);
        Assert.Equal("2026-12-08 10:15", table.Rows[0]["Fecha"]);
        Assert.Equal("FBA", table.Rows[0]["Canal"]);
        Assert.Equal("FBM", table.Rows[1]["Canal"]);
        Assert.Equal("SKU-1 (B0AAAAAAAA) x2 @ 19.99 EUR", table.Rows[0]["Productos"]);
        Assert.Contains("Unidades: 3", table.Summary[0]);
        Assert.Contains("Ventas: 49.98 EUR", table.Summary);
    }

    [Fact]
    public void Pedidos_RespetaElMaximo()
    {
        const string json = """{"orders":[{"orderId":"1","orderItems":[]},{"orderId":"2","orderItems":[]}]}""";
        var table = AmazonSellerParsers.OrdersTable();
        Assert.Null(AmazonSellerParsers.AddOrders(json, table, 1));
        Assert.Single(table.Rows);
    }

    [Fact]
    public void Inventario_SumaEntranteYAvisaDeSinStock()
    {
        const string json = """
        {"payload":{"inventorySummaries":[
          {"asin":"B0AAAAAAAA","sellerSku":"SKU-1","fnSku":"X001","productName":"Botella","totalQuantity":15,
           "inventoryDetails":{"fulfillableQuantity":10,"inboundWorkingQuantity":1,"inboundShippedQuantity":2,"inboundReceivingQuantity":0,
             "reservedQuantity":{"totalReservedQuantity":2},"unfulfillableQuantity":{"totalUnfulfillableQuantity":0}}},
          {"asin":"B0BBBBBBBB","sellerSku":"SKU-2","inventoryDetails":{"fulfillableQuantity":0}}
        ]},"pagination":{}}
        """;
        var table = AmazonSellerParsers.InventoryTable();
        Assert.Null(AmazonSellerParsers.AddInventory(json, table, 100));
        AmazonSellerParsers.SummarizeInventory(table);

        Assert.Equal("3", table.Rows[0]["Entrante"]);
        Assert.Equal("2", table.Rows[0]["Reservado"]);
        Assert.Contains("Sin stock disponible: 1 SKU(s)", table.Summary);
    }

    [Fact]
    public void Ofertas_BuyBoxPropiaYErroresPorAsin()
    {
        const string json = """
        {"responses":[
          {"status":{"statusCode":200},"body":{"payload":{"ASIN":"B0AAAAAAAA","status":"Success",
            "Summary":{"TotalOfferCount":3,
              "LowestPrices":[{"LandedPrice":{"Amount":18.5,"CurrencyCode":"EUR"}},{"LandedPrice":{"Amount":17.9,"CurrencyCode":"EUR"}}],
              "BuyBoxPrices":[{"LandedPrice":{"Amount":18.5,"CurrencyCode":"EUR"}}]},
            "Offers":[{"SellerId":"ME","IsBuyBoxWinner":true,"IsFulfilledByAmazon":true,"MyOffer":true}]}}},
          {"status":{"statusCode":400},"request":{"Asin":"B0BBBBBBBB"},"body":{"errors":[{"code":"InvalidInput","message":"ASIN no valido"}]}}
        ]}
        """;
        var table = AmazonSellerParsers.OffersTable();
        AmazonSellerParsers.AddOffers(json, table);

        Assert.Equal("17.9 EUR", table.Rows[0]["Precio mas bajo"]);
        Assert.Equal("18.5 EUR", table.Rows[0]["Buy Box"]);
        Assert.Equal("ME (FBA)", table.Rows[0]["Ganador Buy Box"]);
        Assert.Equal("si", table.Rows[0]["Tienes la Buy Box"]);
        Assert.Equal("B0BBBBBBBB", table.Rows[1]["ASIN"]);
        Assert.Contains("InvalidInput", table.Rows[1]["Estado"]);
    }

    [Fact]
    public void Tarifas_CalculaLoQueQueda()
    {
        const string json = """
        [{"Status":"Success","FeesEstimateIdentifier":{"IdValue":"B0AAAAAAAA"},
          "FeesEstimate":{"TotalFeesEstimate":{"Amount":6.5,"CurrencyCode":"EUR"},
            "FeeDetailList":[{"FeeType":"ReferralFee","FinalFee":{"Amount":3.0}},{"FeeType":"FBAFees","FinalFee":{"Amount":3.5}}]}},
         {"Status":"ClientError","FeesEstimateIdentifier":{"IdValue":"B0BBBBBBBB"},"Error":{"Message":"Producto no encontrado"}}]
        """;
        var table = AmazonSellerParsers.FeesTable();
        AmazonSellerParsers.AddFees(json, table, 20m, "EUR");

        Assert.Equal("13.5 EUR", table.Rows[0]["Te queda"]);
        Assert.Equal("3", table.Rows[0]["Comision de venta"]);
        Assert.Equal("3.5", table.Rows[0]["Tarifa FBA"]);
        Assert.Contains("Producto no encontrado", table.Rows[1]["Estado"]);
    }

    [Fact]
    public void Finanzas_TotalesPorTipo()
    {
        const string json = """
        {"payload":{"nextToken":"n2","transactions":[
          {"transactionType":"Shipment","transactionStatus":"RELEASED","postedDate":"2026-12-01T10:00:00Z",
           "totalAmount":{"currencyAmount":30.5,"currencyCode":"EUR"},
           "relatedIdentifiers":[{"relatedIdentifierName":"ORDER_ID","relatedIdentifierValue":"405-1111111-2222222"}]},
          {"transactionType":"Refund","postedDate":"2026-12-02T10:00:00Z","totalAmount":{"currencyAmount":-10,"currencyCode":"EUR"}},
          {"transactionType":"Shipment","postedDate":"2026-12-03T10:00:00Z","totalAmount":{"currencyAmount":19.5,"currencyCode":"EUR"}}
        ]}}
        """;
        var table = AmazonSellerParsers.TransactionsTable();
        Assert.Equal("n2", AmazonSellerParsers.AddTransactions(json, table, 100));
        AmazonSellerParsers.SummarizeTransactions(table);

        Assert.Equal("405-1111111-2222222", table.Rows[0]["Pedido"]);
        Assert.Contains("Neto EUR: 40 (3 transacciones)", table.Summary);
        Assert.Contains("- Shipment: 50 EUR (2)", table.Summary);
    }

    [Fact]
    public void Listings_EstadoPrecioYProblemas()
    {
        const string json = """
        {"items":[{"sku":"SKU-1",
          "summaries":[{"marketplaceId":"A1RKKUPIHCS9HS","asin":"B0AAAAAAAA","itemName":"Botella","productType":"BOTTLE","status":["BUYABLE","DISCOVERABLE"]}],
          "offers":[{"marketplaceId":"A1RKKUPIHCS9HS","price":{"amount":"19.99","currencyCode":"EUR"}}],
          "fulfillmentAvailability":[{"fulfillmentChannelCode":"DEFAULT","quantity":7}],
          "issues":[{"code":"90220","message":"Falta la marca","severity":"ERROR","attributeNames":["brand"]}]}],
         "pagination":{"nextToken":"p2"}}
        """;
        var table = AmazonSellerParsers.ListingsTable();
        Assert.Equal("p2", AmazonSellerParsers.AddListings(json, table, 100, "A1RKKUPIHCS9HS"));
        AmazonSellerParsers.SummarizeListings(table);

        Assert.Equal("BUYABLE+DISCOVERABLE", table.Rows[0]["Estado"]);
        Assert.Equal("19.99 EUR", table.Rows[0]["Precio"]);
        Assert.Equal("7", table.Rows[0]["Stock FBM"]);
        Assert.Equal("[ERROR] 90220: Falta la marca (brand)", table.Rows[0]["Problemas"]);
        Assert.Contains("Con problemas: 1", table.Summary[0]);
    }

    [Fact]
    public void InformeTsv_LimitaFilasYNumeraCabecerasRepetidas()
    {
        var tsv = "sku\tprice\tprice\r\nA\t1\t2\r\nB\t3\t4\r\nC\t5\t6\r\n";
        var table = AmazonSellerParsers.ParseTsvReport(tsv, 2);

        Assert.Equal(["sku", "price", "price_3"], table.Columns);
        Assert.Equal(2, table.Rows.Count);
        Assert.Contains("se muestran 2", table.Summary[0]);
    }

    [Fact]
    public void InformeVentasYTrafico_OrdenaPorVentas()
    {
        const string json = """
        {"salesAndTrafficByDate":[{"salesByDate":{"orderedProductSales":{"amount":100,"currencyCode":"EUR"},"unitsOrdered":5},"trafficByDate":{"sessions":50}}],
         "salesAndTrafficByAsin":[
           {"parentAsin":"P","childAsin":"B0AAAAAAAA","salesByAsin":{"orderedProductSales":{"amount":20,"currencyCode":"EUR"},"unitsOrdered":1},"trafficByAsin":{"sessions":10,"buyBoxPercentage":100}},
           {"parentAsin":"P","childAsin":"B0BBBBBBBB","salesByAsin":{"orderedProductSales":{"amount":80,"currencyCode":"EUR"},"unitsOrdered":4},"trafficByAsin":{"sessions":40,"unitSessionPercentage":10}}]}
        """;
        var table = AmazonSellerParsers.ParseSalesAndTraffic(json, 10);

        Assert.Equal("B0BBBBBBBB", table.Rows[0]["ASIN"]);
        Assert.Equal("80 EUR", table.Rows[0]["Ventas"]);
        Assert.Contains("Ventas: 100 EUR", table.Summary[0]);
    }

    [Fact]
    public void Informe_Latin1SeLeeBien()
    {
        var bytes = System.Text.Encoding.Latin1.GetBytes("título\tañadido");
        Assert.Equal("título\tañadido", AmazonSellerParsers.DecodeReport(bytes));
    }

    [Fact]
    public void Solicitudes_DetectaSiElPedidoAdmiteResena()
    {
        Assert.True(AmazonSellerParsers.CanRequestReview(
            """{"_links":{"actions":[{"href":"/x","name":"productReviewAndSellerFeedback"}]}}"""));
        Assert.False(AmazonSellerParsers.CanRequestReview("""{"_links":{"actions":[]}}"""));
    }

    [Fact]
    public void Tabla_FormatosTablaCsvYJson()
    {
        var table = new ResultTable("A", "B");
        table.Add(("A", "x|y"), ("B", "con, coma"));
        table.Summary.Add("Resumen");

        var md = table.Format("table", "Titulo");
        Assert.Contains("# Titulo", md);
        Assert.Contains("| x/y | con, coma |", md);

        Assert.Equal("A,B\nx|y,\"con, coma\"", table.Format("csv", "T").Replace("\r", ""));
        Assert.Contains("\"rowCount\": 1", table.Format("json", "T"));
    }

    [Fact]
    public void ErrorSpApi_EsLegible()
    {
        var text = AmazonSellerService.DescribeError(403,
            """{"errors":[{"code":"Unauthorized","message":"Access to requested resource is denied.","details":""}]}""",
            "/orders/2026-01-01/orders");
        Assert.Contains("Unauthorized: Access to requested resource is denied.", text);
        Assert.Contains("rol", text);
    }
}
