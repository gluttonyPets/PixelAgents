using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Server.Services.AmazonSeller;

/// <summary>
/// Lectura de las respuestas de la SP-API a filas de <see cref="AmazonSellerTable"/>.
/// Funciones puras: reciben el JSON y devuelven filas y el token de la pagina siguiente.
/// </summary>
public static class AmazonSellerParsers
{
    // ─── Utilidades JSON ───

    internal static JsonElement? Get(JsonElement e, params string[] path)
    {
        var current = e;
        foreach (var name in path)
        {
            if (current.ValueKind != JsonValueKind.Object || !current.TryGetProperty(name, out var next))
                return null;
            current = next;
        }
        return current.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined ? null : current;
    }

    internal static string Str(JsonElement e, params string[] path) => Get(e, path) switch
    {
        { ValueKind: JsonValueKind.String } v => v.GetString() ?? "",
        { ValueKind: JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False } v => v.GetRawText(),
        _ => "",
    };

    /// <summary>
    /// Numero de la respuesta. Varias APIs (Orders v2026, Listings) mandan los
    /// importes como cadena ("19.99"), asi que se aceptan ambas formas.
    /// </summary>
    internal static decimal Num(JsonElement e, params string[] path) => Get(e, path) switch
    {
        { ValueKind: JsonValueKind.Number } v when v.TryGetDecimal(out var d) => d,
        { ValueKind: JsonValueKind.String } v when decimal.TryParse(
            v.GetString(), NumberStyles.Number, CultureInfo.InvariantCulture, out var s) => s,
        _ => 0m,
    };

    internal static IEnumerable<JsonElement> Arr(JsonElement e, params string[] path) =>
        Get(e, path) is { ValueKind: JsonValueKind.Array } a ? a.EnumerateArray() : [];

    /// <summary>Importe en cualquiera de las formas de la SP-API: amount / Amount / currencyAmount.</summary>
    internal static (decimal Amount, string Currency) Money(JsonElement? money)
    {
        if (money is not { ValueKind: JsonValueKind.Object } m) return (0m, "");
        var amount = Num(m, "amount");
        if (amount == 0) amount = Num(m, "Amount");
        if (amount == 0) amount = Num(m, "currencyAmount");
        var currency = Str(m, "currencyCode");
        if (currency == "") currency = Str(m, "CurrencyCode");
        return (amount, currency);
    }

    internal static string Fmt(decimal d) => d.ToString("0.##", CultureInfo.InvariantCulture);

    private static string FmtMoney(JsonElement? money)
    {
        var (amount, currency) = Money(money);
        return money is null ? "" : $"{Fmt(amount)} {currency}".Trim();
    }

    private static string Date(string iso) =>
        DateTimeOffset.TryParse(iso, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var d)
            ? d.UtcDateTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)
            : iso;

    private static string? NextToken(JsonElement root, params string[][] candidates)
    {
        foreach (var path in candidates)
        {
            var token = Str(root, path);
            if (!string.IsNullOrWhiteSpace(token)) return token;
        }
        return null;
    }

    // ─── Sellers ───

    public static List<AmazonMarketplaceParticipationDto> ParseMarketplaceParticipations(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return Arr(doc.RootElement, "payload")
            .Select(p => new AmazonMarketplaceParticipationDto(
                Str(p, "marketplace", "id"),
                Str(p, "marketplace", "name"),
                Str(p, "marketplace", "countryCode"),
                Str(p, "marketplace", "defaultCurrencyCode"),
                Get(p, "participation", "isParticipating") is { ValueKind: JsonValueKind.True }))
            .Where(m => m.MarketplaceId != "")
            .OrderByDescending(m => m.IsParticipating).ThenBy(m => m.Name)
            .ToList();
    }

    // ─── Pedidos (v2026-01-01) ───

    public static AmazonSellerTable OrdersTable() =>
        new("Pedido", "Fecha", "Estado", "Canal", "Total", "Unidades", "Productos");

    public static string? AddOrders(string json, AmazonSellerTable table, int max)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        foreach (var order in Arr(root, "orders"))
        {
            if (table.Rows.Count >= max) break;
            var items = Arr(order, "orderItems").ToList();
            var units = items.Sum(i => (int)Num(i, "quantityOrdered"));
            var products = string.Join("; ", items.Select(i =>
            {
                var sku = Str(i, "product", "sellerSku");
                var asin = Str(i, "product", "asin");
                var qty = (int)Num(i, "quantityOrdered");
                var price = FmtMoney(Get(i, "product", "price", "unitPrice"));
                return $"{sku} ({asin}) x{qty}" + (price == "" ? "" : $" @ {price}");
            }));

            table.Add(
                ("Pedido", Str(order, "orderId")),
                ("Fecha", Date(Str(order, "createdTime"))),
                ("Estado", Str(order, "fulfillment", "fulfillmentStatus")),
                ("Canal", Str(order, "fulfillment", "fulfilledBy") switch { "AMAZON" => "FBA", "MERCHANT" => "FBM", var c => c }),
                ("Total", FmtMoney(Get(order, "proceeds", "grandTotal"))),
                ("Unidades", units.ToString(CultureInfo.InvariantCulture)),
                ("Productos", products));
        }
        return NextToken(root, ["pagination", "nextToken"]);
    }

    /// <summary>Totales por moneda y pedidos por estado.</summary>
    public static void SummarizeOrders(AmazonSellerTable table)
    {
        var units = table.Rows.Sum(r => int.TryParse(r["Unidades"], out var u) ? u : 0);
        table.Summary.Add($"Pedidos: {table.Rows.Count} · Unidades: {units}");

        var totals = table.Rows
            .Select(r => r["Total"].Split(' ', 2))
            .Where(p => p.Length == 2 && decimal.TryParse(p[0], NumberStyles.Number, CultureInfo.InvariantCulture, out _))
            .GroupBy(p => p[1])
            .Select(g => $"{Fmt(g.Sum(p => decimal.Parse(p[0], CultureInfo.InvariantCulture)))} {g.Key}");
        var totalText = string.Join(" + ", totals);
        if (totalText != "") table.Summary.Add($"Ventas: {totalText}");

        var byStatus = table.Rows.GroupBy(r => r["Estado"]).Select(g => $"{g.Key}: {g.Count()}");
        table.Summary.Add("Por estado: " + string.Join(", ", byStatus));
    }

    // ─── Inventario FBA ───

    public static AmazonSellerTable InventoryTable() =>
        new("SKU", "ASIN", "FNSKU", "Producto", "Disponible", "Entrante", "Reservado", "No vendible", "Total");

    public static string? AddInventory(string json, AmazonSellerTable table, int max)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        foreach (var s in Arr(root, "payload", "inventorySummaries"))
        {
            if (table.Rows.Count >= max) break;
            var inbound = Num(s, "inventoryDetails", "inboundWorkingQuantity")
                          + Num(s, "inventoryDetails", "inboundShippedQuantity")
                          + Num(s, "inventoryDetails", "inboundReceivingQuantity");
            table.Add(
                ("SKU", Str(s, "sellerSku")),
                ("ASIN", Str(s, "asin")),
                ("FNSKU", Str(s, "fnSku")),
                ("Producto", Str(s, "productName")),
                ("Disponible", Fmt(Num(s, "inventoryDetails", "fulfillableQuantity"))),
                ("Entrante", Fmt(inbound)),
                ("Reservado", Fmt(Num(s, "inventoryDetails", "reservedQuantity", "totalReservedQuantity"))),
                ("No vendible", Fmt(Num(s, "inventoryDetails", "unfulfillableQuantity", "totalUnfulfillableQuantity"))),
                ("Total", Fmt(Num(s, "totalQuantity"))));
        }
        return NextToken(root, ["pagination", "nextToken"], ["nextToken"]);
    }

    public static void SummarizeInventory(AmazonSellerTable table)
    {
        decimal Sum(string col) => table.Rows.Sum(r => decimal.TryParse(r[col], NumberStyles.Number, CultureInfo.InvariantCulture, out var v) ? v : 0);
        var outOfStock = table.Rows.Count(r => r["Disponible"] == "0");
        table.Summary.Add($"SKUs: {table.Rows.Count} · Disponible: {Fmt(Sum("Disponible"))} · Entrante: {Fmt(Sum("Entrante"))} · " +
                          $"Reservado: {Fmt(Sum("Reservado"))} · No vendible: {Fmt(Sum("No vendible"))}");
        if (outOfStock > 0) table.Summary.Add($"Sin stock disponible: {outOfStock} SKU(s)");
    }

    // ─── Catalogo (v2022-04-01) ───

    public static AmazonSellerTable CatalogTable() =>
        new("ASIN", "Titulo", "Marca", "Categoria", "Ranking", "Imagen");

    public static string? AddCatalog(string json, AmazonSellerTable table, int max, string marketplaceId)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        foreach (var item in Arr(root, "items"))
        {
            if (table.Rows.Count >= max) break;

            var summary = Arr(item, "summaries").FirstOrDefault(s => Str(s, "marketplaceId") == marketplaceId);
            if (summary.ValueKind == JsonValueKind.Undefined) summary = Arr(item, "summaries").FirstOrDefault();

            var ranks = Arr(item, "salesRanks").FirstOrDefault(r => Str(r, "marketplaceId") == marketplaceId);
            var rankText = ranks.ValueKind == JsonValueKind.Undefined ? "" : string.Join("; ",
                Arr(ranks, "displayGroupRanks").Concat(Arr(ranks, "classificationRanks"))
                    .Take(2).Select(r => $"#{Str(r, "rank")} {Str(r, "title")}"));

            var images = Arr(item, "images").FirstOrDefault(i => Str(i, "marketplaceId") == marketplaceId);
            var image = images.ValueKind == JsonValueKind.Undefined ? "" :
                Arr(images, "images").Where(i => Str(i, "variant") == "MAIN").Select(i => Str(i, "link")).FirstOrDefault() ?? "";

            var valid = summary.ValueKind == JsonValueKind.Object;
            table.Add(
                ("ASIN", Str(item, "asin")),
                ("Titulo", valid ? Str(summary, "itemName") : ""),
                ("Marca", valid ? Str(summary, "brand") : ""),
                ("Categoria", valid ? Str(summary, "browseClassification", "displayName") : ""),
                ("Ranking", rankText),
                ("Imagen", image));
        }
        return NextToken(root, ["pagination", "nextToken"]);
    }

    // ─── Ofertas / Buy Box (Product Pricing v0, batch) ───

    public static AmazonSellerTable OffersTable() =>
        new("ASIN", "Ofertas", "Precio mas bajo", "Buy Box", "Ganador Buy Box", "Tienes la Buy Box", "Estado");

    public static void AddOffers(string json, AmazonSellerTable table)
    {
        using var doc = JsonDocument.Parse(json);
        foreach (var r in Arr(doc.RootElement, "responses"))
        {
            var payload = Get(r, "body", "payload");
            var asin = payload is { } p ? Str(p, "ASIN") : "";
            if (asin == "") asin = Str(r, "request", "Asin");

            var statusCode = (int)Num(r, "status", "statusCode");
            if (payload is null || statusCode is >= 400)
            {
                var errors = Get(r, "body") is { } body ? AmazonSellerService.ReadSpApiError(body.GetRawText()) : "sin detalle";
                table.Add(("ASIN", asin), ("Estado", $"Error {statusCode}: {errors}"));
                continue;
            }

            var pl = payload.Value;
            var lowest = Arr(pl, "Summary", "LowestPrices")
                .Select(l => Money(Get(l, "LandedPrice")))
                .Where(m => m.Amount > 0)
                .OrderBy(m => m.Amount)
                .FirstOrDefault();
            var buyBox = Arr(pl, "Summary", "BuyBoxPrices").Select(b => Money(Get(b, "LandedPrice"))).FirstOrDefault();
            var winner = Arr(pl, "Offers").FirstOrDefault(o => Get(o, "IsBuyBoxWinner") is { ValueKind: JsonValueKind.True });
            var hasWinner = winner.ValueKind == JsonValueKind.Object;
            var mine = hasWinner && Get(winner, "MyOffer") is { ValueKind: JsonValueKind.True };

            table.Add(
                ("ASIN", asin),
                ("Ofertas", Str(pl, "Summary", "TotalOfferCount")),
                ("Precio mas bajo", lowest.Amount > 0 ? $"{Fmt(lowest.Amount)} {lowest.Currency}" : ""),
                ("Buy Box", buyBox.Amount > 0 ? $"{Fmt(buyBox.Amount)} {buyBox.Currency}" : ""),
                ("Ganador Buy Box", !hasWinner ? "" :
                    Str(winner, "SellerId") + (Get(winner, "IsFulfilledByAmazon") is { ValueKind: JsonValueKind.True } ? " (FBA)" : " (FBM)")),
                ("Tienes la Buy Box", !hasWinner ? "" : mine ? "si" : "no"),
                ("Estado", Str(pl, "status")));
        }
    }

    // ─── Listings (v2021-08-01) ───

    public static AmazonSellerTable ListingsTable() =>
        new("SKU", "ASIN", "Titulo", "Estado", "Precio", "Stock FBM", "Tipo de producto", "Problemas");

    public static string? AddListings(string json, AmazonSellerTable table, int max, string marketplaceId)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        foreach (var item in Arr(root, "items"))
        {
            if (table.Rows.Count >= max) break;

            var summary = Arr(item, "summaries").FirstOrDefault(s => Str(s, "marketplaceId") == marketplaceId);
            var hasSummary = summary.ValueKind == JsonValueKind.Object;
            var offer = Arr(item, "offers").FirstOrDefault(o => Str(o, "marketplaceId") == marketplaceId);
            var stock = Arr(item, "fulfillmentAvailability").FirstOrDefault(f => Str(f, "fulfillmentChannelCode") == "DEFAULT");
            var issues = Arr(item, "issues").ToList();

            table.Add(
                ("SKU", Str(item, "sku")),
                ("ASIN", hasSummary ? Str(summary, "asin") : ""),
                ("Titulo", hasSummary ? Str(summary, "itemName") : ""),
                ("Estado", hasSummary ? string.Join("+", Arr(summary, "status").Select(s => s.GetString())) : ""),
                ("Precio", offer.ValueKind == JsonValueKind.Object ? FmtMoney(Get(offer, "price")) : ""),
                ("Stock FBM", stock.ValueKind == JsonValueKind.Object ? Str(stock, "quantity") : ""),
                ("Tipo de producto", hasSummary ? Str(summary, "productType") : ""),
                ("Problemas", DescribeIssues(issues)));
        }
        return NextToken(root, ["pagination", "nextToken"]);
    }

    public static void SummarizeListings(AmazonSellerTable table)
    {
        var buyable = table.Rows.Count(r => r["Estado"].Contains("BUYABLE"));
        var withIssues = table.Rows.Count(r => r["Problemas"] != "");
        table.Summary.Add($"Listings: {table.Rows.Count} · Comprables: {buyable} · Con problemas: {withIssues}");
    }

    internal static string DescribeIssues(IEnumerable<JsonElement> issues) =>
        string.Join("; ", issues.Select(i =>
        {
            var severity = Str(i, "severity");
            var attrs = string.Join(",", Arr(i, "attributeNames").Select(a => a.GetString()));
            return $"[{severity}] {Str(i, "code")}: {Str(i, "message")}" + (attrs == "" ? "" : $" ({attrs})");
        }));

    /// <summary>productType del SKU (getListingsItem con includedData=summaries).</summary>
    public static string? ParseProductType(string json, string marketplaceId)
    {
        using var doc = JsonDocument.Parse(json);
        var summaries = Arr(doc.RootElement, "summaries").ToList();
        var s = summaries.FirstOrDefault(x => Str(x, "marketplaceId") == marketplaceId);
        if (s.ValueKind != JsonValueKind.Object) s = summaries.FirstOrDefault();
        var type = s.ValueKind == JsonValueKind.Object ? Str(s, "productType") : "";
        return type == "" ? null : type;
    }

    // ─── Actualizar listing ───

    public static AmazonSellerTable ListingUpdateTable() =>
        new("SKU", "Resultado", "Cambios", "Envio", "Problemas");

    public static void AddListingUpdate(string json, AmazonSellerTable table, AmazonListingChange change)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        table.Add(
            ("SKU", change.Sku),
            ("Resultado", Str(root, "status")),
            ("Cambios", DescribeChange(change)),
            ("Envio", Str(root, "submissionId")),
            ("Problemas", DescribeIssues(Arr(root, "issues"))));
    }

    internal static string DescribeChange(AmazonListingChange c)
    {
        var parts = new List<string>();
        if (c.Price is { } p) parts.Add($"precio {Fmt(p)}");
        if (c.Quantity is { } q) parts.Add($"stock {q}");
        if (!string.IsNullOrWhiteSpace(c.Title)) parts.Add("titulo");
        if (c.Bullets.Count > 0) parts.Add($"{c.Bullets.Count} bullets");
        if (!string.IsNullOrWhiteSpace(c.Description)) parts.Add("descripcion");
        if (!string.IsNullOrWhiteSpace(c.SearchTerms)) parts.Add("terminos de busqueda");
        return string.Join(", ", parts);
    }

    // ─── Tarifas (Product Fees v0) ───

    public static AmazonSellerTable FeesTable() =>
        new("ASIN", "Precio", "Tarifas totales", "Comision de venta", "Tarifa FBA", "Te queda", "Estado");

    public static void AddFees(string json, AmazonSellerTable table, decimal price, string currency)
    {
        using var doc = JsonDocument.Parse(json);
        var results = doc.RootElement.ValueKind == JsonValueKind.Array
            ? doc.RootElement.EnumerateArray()
            : Arr(doc.RootElement, "payload");

        foreach (var r in results)
        {
            var asin = Str(r, "FeesEstimateIdentifier", "IdValue");
            var status = Str(r, "Status");
            if (status != "Success")
            {
                var error = Str(r, "Error", "Message");
                table.Add(("ASIN", asin), ("Precio", $"{Fmt(price)} {currency}"), ("Estado", $"{status}: {error}".Trim(':', ' ')));
                continue;
            }

            var total = Money(Get(r, "FeesEstimate", "TotalFeesEstimate"));
            decimal Fee(string type) => Arr(r, "FeesEstimate", "FeeDetailList")
                .Where(f => Str(f, "FeeType") == type)
                .Sum(f => Money(Get(f, "FinalFee")).Amount);

            table.Add(
                ("ASIN", asin),
                ("Precio", $"{Fmt(price)} {currency}"),
                ("Tarifas totales", $"{Fmt(total.Amount)} {total.Currency}"),
                ("Comision de venta", Fmt(Fee("ReferralFee"))),
                ("Tarifa FBA", Fmt(Fee("FBAFees"))),
                ("Te queda", $"{Fmt(price - total.Amount)} {currency}"),
                ("Estado", status));
        }
    }

    // ─── Finanzas (v2024-06-19) ───

    public static AmazonSellerTable TransactionsTable() =>
        new("Fecha", "Tipo", "Estado", "Pedido", "Descripcion", "Importe", "Moneda");

    public static string? AddTransactions(string json, AmazonSellerTable table, int max)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        foreach (var t in Arr(root, "payload", "transactions"))
        {
            if (table.Rows.Count >= max) break;
            var (amount, currency) = Money(Get(t, "totalAmount"));
            var orderId = Arr(t, "relatedIdentifiers")
                .Where(r => Str(r, "relatedIdentifierName") == "ORDER_ID")
                .Select(r => Str(r, "relatedIdentifierValue"))
                .FirstOrDefault() ?? "";

            table.Add(
                ("Fecha", Date(Str(t, "postedDate"))),
                ("Tipo", Str(t, "transactionType")),
                ("Estado", Str(t, "transactionStatus")),
                ("Pedido", orderId),
                ("Descripcion", Str(t, "description")),
                ("Importe", Fmt(amount)),
                ("Moneda", currency));
        }
        return NextToken(root, ["payload", "nextToken"], ["nextToken"]);
    }

    public static void SummarizeTransactions(AmazonSellerTable table)
    {
        var groups = table.Rows
            .GroupBy(r => (Type: r["Tipo"], Currency: r["Moneda"]))
            .Select(g => (g.Key, Count: g.Count(), Sum: g.Sum(r => decimal.Parse(r["Importe"], CultureInfo.InvariantCulture))))
            .OrderByDescending(g => Math.Abs(g.Sum))
            .ToList();

        foreach (var currency in groups.GroupBy(g => g.Key.Currency))
            table.Summary.Add($"Neto {currency.Key}: {Fmt(currency.Sum(g => g.Sum))} ({currency.Sum(g => g.Count)} transacciones)");
        foreach (var g in groups)
            table.Summary.Add($"- {g.Key.Type}: {Fmt(g.Sum)} {g.Key.Currency} ({g.Count})");
    }

    // ─── Informes ───

    public static string ParseReportId(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return Str(doc.RootElement, "reportId");
    }

    public static (string Status, string? DocumentId) ParseReportStatus(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var docId = Str(doc.RootElement, "reportDocumentId");
        return (Str(doc.RootElement, "processingStatus"), docId == "" ? null : docId);
    }

    public static (string Url, string? Compression) ParseReportDocument(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var compression = Str(doc.RootElement, "compressionAlgorithm");
        return (Str(doc.RootElement, "url"), compression == "" ? null : compression);
    }

    /// <summary>
    /// Texto del documento. Los informes planos de Europa suelen venir en
    /// Windows-1252/Latin-1: si no es UTF-8 valido se lee como Latin-1.
    /// </summary>
    public static string DecodeReport(byte[] bytes)
    {
        try
        {
            return new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes).TrimStart('﻿');
        }
        catch (DecoderFallbackException)
        {
            return Encoding.Latin1.GetString(bytes);
        }
    }

    /// <summary>Informe plano (TSV) a tabla, hasta <paramref name="max"/> filas.</summary>
    public static AmazonSellerTable ParseTsvReport(string text, int max)
    {
        var lines = text.Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Length > 0).ToList();
        if (lines.Count == 0) return new AmazonSellerTable("Informe");

        var headers = lines[0].Split('\t').Select((h, i) => string.IsNullOrWhiteSpace(h) ? $"col{i + 1}" : h.Trim()).ToArray();
        // Cabeceras repetidas: se numeran para no perder columnas.
        for (var i = 0; i < headers.Length; i++)
            if (Array.IndexOf(headers, headers[i]) < i) headers[i] = $"{headers[i]}_{i + 1}";

        var table = new AmazonSellerTable(headers);
        foreach (var line in lines.Skip(1).Take(max))
        {
            var cells = line.Split('\t');
            table.Add(headers.Select((h, i) => (h, (string?)(i < cells.Length ? cells[i] : ""))).ToArray());
        }

        var total = lines.Count - 1;
        table.Summary.Add(total > max
            ? $"Filas: {total} (se muestran {max}; el informe completo va en el archivo adjunto)"
            : $"Filas: {total}");
        return table;
    }

    /// <summary>
    /// GET_SALES_AND_TRAFFIC_REPORT (JSON): una fila por ASIN con ventas, unidades,
    /// sesiones, conversion y Buy Box, ordenadas por ventas.
    /// </summary>
    public static AmazonSellerTable ParseSalesAndTraffic(string json, int max)
    {
        var table = new AmazonSellerTable(
            "ASIN padre", "ASIN", "SKU", "Ventas", "Unidades", "Sesiones", "Paginas vistas", "Conversion %", "Buy Box %");

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        var rows = Arr(root, "salesAndTrafficByAsin")
            .Select(a => new
            {
                Parent = Str(a, "parentAsin"),
                Child = Str(a, "childAsin"),
                Sku = Str(a, "sku"),
                Sales = Money(Get(a, "salesByAsin", "orderedProductSales")),
                Units = Num(a, "salesByAsin", "unitsOrdered"),
                Sessions = Num(a, "trafficByAsin", "sessions"),
                Views = Num(a, "trafficByAsin", "pageViews"),
                Conversion = Num(a, "trafficByAsin", "unitSessionPercentage"),
                BuyBox = Num(a, "trafficByAsin", "buyBoxPercentage"),
            })
            .OrderByDescending(r => r.Sales.Amount)
            .ToList();

        foreach (var r in rows.Take(max))
            table.Add(
                ("ASIN padre", r.Parent), ("ASIN", r.Child), ("SKU", r.Sku),
                ("Ventas", $"{Fmt(r.Sales.Amount)} {r.Sales.Currency}".Trim()),
                ("Unidades", Fmt(r.Units)), ("Sesiones", Fmt(r.Sessions)), ("Paginas vistas", Fmt(r.Views)),
                ("Conversion %", Fmt(r.Conversion)), ("Buy Box %", Fmt(r.BuyBox)));

        var byDate = Arr(root, "salesAndTrafficByDate").ToList();
        if (byDate.Count > 0)
        {
            var sales = byDate.Select(d => Money(Get(d, "salesByDate", "orderedProductSales"))).ToList();
            var units = byDate.Sum(d => Num(d, "salesByDate", "unitsOrdered"));
            var sessions = byDate.Sum(d => Num(d, "trafficByDate", "sessions"));
            var currency = sales.Select(s => s.Currency).FirstOrDefault(c => c != "") ?? "";
            table.Summary.Add($"Periodo: {byDate.Count} dia(s) · Ventas: {Fmt(sales.Sum(s => s.Amount))} {currency} · " +
                              $"Unidades: {Fmt(units)} · Sesiones: {Fmt(sessions)}");
        }
        if (rows.Count > max)
            table.Summary.Add($"ASINs: {rows.Count} (se muestran los {max} con mas ventas)");
        return table;
    }

    // ─── Solicitudes de resena ───

    public static AmazonSellerTable ReviewRequestTable() => new("Pedido", "Resultado", "Detalle");

    /// <summary>True si el pedido admite ahora la solicitud de resena (getSolicitationActionsForOrder).</summary>
    public static bool CanRequestReview(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var actions = Get(doc.RootElement, "_links", "actions");
        if (actions is { ValueKind: JsonValueKind.Array } a)
            return a.EnumerateArray().Any(x => Str(x, "name") == "productReviewAndSellerFeedback");
        return false;
    }
}
