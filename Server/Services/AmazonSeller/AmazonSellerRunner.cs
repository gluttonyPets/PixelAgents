using System.Text;

namespace Server.Services.AmazonSeller;

/// <summary>Resultado de ejecutar una operacion: la tabla y, en los informes, el documento completo.</summary>
public sealed class AmazonSellerRunResult
{
    public required AmazonSellerTable Table { get; init; }
    public required string Title { get; init; }
    public List<string> Warnings { get; } = [];
    /// <summary>Informes: el documento tal cual lo genera Amazon (nombre, bytes, content type).</summary>
    public (string FileName, byte[] Data, string ContentType)? Document { get; set; }
    /// <summary>Contenido a emitir en lugar de la tabla (informes JSON sin parser propio).</summary>
    public string? RawContent { get; set; }
}

/// <summary>
/// Ejecuta una operacion de Amazon Seller: encadena las llamadas de
/// <see cref="AmazonSellerRequests"/>, pagina hasta <see cref="AmazonSellerOptions.MaxResults"/>
/// y vuelca las respuestas con <see cref="AmazonSellerParsers"/>.
/// </summary>
public class AmazonSellerRunner
{
    private readonly AmazonSellerService _api;
    private readonly AmazonSellerCredentials _creds;
    private readonly AmazonSellerOptions _o;
    private readonly Func<string, Task> _log;

    /// <summary>Espera entre sondeos del informe y entre llamadas con limite estricto; los tests la anulan.</summary>
    public Func<TimeSpan, CancellationToken, Task> DelayAsync { get; set; } = Task.Delay;

    public AmazonSellerRunner(AmazonSellerService api, AmazonSellerCredentials creds, AmazonSellerOptions options, Func<string, Task>? log = null)
    {
        _api = api;
        _creds = creds;
        _o = options;
        _log = log ?? (_ => Task.CompletedTask);
    }

    private string Region => _o.Marketplace.Region;

    private Task<string> Call(AmazonApiRequest r, CancellationToken ct) => _api.SendAsync(_creds, Region, _o.Sandbox, r, ct);

    public Task<AmazonSellerRunResult> RunAsync(CancellationToken ct) => _o.Operation.Id switch
    {
        AmazonSellerOperations.Orders => OrdersAsync(ct),
        AmazonSellerOperations.Inventory => InventoryAsync(ct),
        AmazonSellerOperations.Catalog => CatalogAsync(ct),
        AmazonSellerOperations.Offers => OffersAsync(ct),
        AmazonSellerOperations.Listings => ListingsAsync(ct),
        AmazonSellerOperations.Fees => FeesAsync(ct),
        AmazonSellerOperations.Finances => FinancesAsync(ct),
        AmazonSellerOperations.Reports => ReportAsync(ct),
        AmazonSellerOperations.ListingUpdate => ListingUpdateAsync(ct),
        AmazonSellerOperations.ReviewRequest => ReviewRequestAsync(ct),
        _ => throw new AmazonSellerException($"Operacion no soportada: {_o.Operation.Id}"),
    };

    private string Title(string what) => $"Amazon {_o.Marketplace.Name} · {what}";

    /// <summary>Pagina mientras haya token y no se llegue al maximo. Avisa si se corta antes de acabar.</summary>
    private async Task PageAsync(AmazonSellerRunResult result, Func<string?, AmazonApiRequest> build,
        Func<string, string?> add, CancellationToken ct, int maxPages = 50)
    {
        string? token = null;
        for (var page = 0; page < maxPages; page++)
        {
            token = add(await Call(build(token), ct));
            if (token is null) return;
            if (result.Table.Rows.Count >= _o.MaxResults) break;
        }
        if (token is not null)
            result.Warnings.Add($"Hay mas resultados: se ha parado en {result.Table.Rows.Count}. Sube 'maxResults' o acota la busqueda.");
    }

    private async Task<AmazonSellerRunResult> OrdersAsync(CancellationToken ct)
    {
        var result = new AmazonSellerRunResult { Table = AmazonSellerParsers.OrdersTable(), Title = Title("Pedidos") };
        // searchOrders admite muy pocas llamadas por segundo (rafaga de 20): se piden paginas de 100.
        await PageAsync(result,
            token => AmazonSellerRequests.SearchOrders(_o, Math.Min(100, _o.MaxResults), token),
            json => AmazonSellerParsers.AddOrders(json, result.Table, _o.MaxResults), ct, maxPages: 10);
        AmazonSellerParsers.SummarizeOrders(result.Table);
        return result;
    }

    private async Task<AmazonSellerRunResult> InventoryAsync(CancellationToken ct)
    {
        var result = new AmazonSellerRunResult { Table = AmazonSellerParsers.InventoryTable(), Title = Title("Inventario FBA") };
        List<List<string>> chunks = _o.Identifiers.Count == 0 ? [[]] : _o.Identifiers.Chunk(50).Select(c => c.ToList()).ToList();
        foreach (var skus in chunks)
        {
            await PageAsync(result,
                token => AmazonSellerRequests.InventorySummaries(_o, skus, token),
                json => AmazonSellerParsers.AddInventory(json, result.Table, _o.MaxResults), ct);
            if (result.Table.Rows.Count >= _o.MaxResults) break;
        }
        AmazonSellerParsers.SummarizeInventory(result.Table);
        return result;
    }

    private async Task<AmazonSellerRunResult> CatalogAsync(CancellationToken ct)
    {
        var what = _o.IdentifierType == "KEYWORDS" ? $"Catalogo: \"{_o.Keywords}\"" : $"Catalogo ({_o.IdentifierType})";
        var result = new AmazonSellerRunResult { Table = AmazonSellerParsers.CatalogTable(), Title = Title(what) };
        var sellerId = _o.IdentifierType == "SKU" ? _creds.RequireSellerId() : null;

        if (_o.IdentifierType == "KEYWORDS")
        {
            await PageAsync(result,
                token => AmazonSellerRequests.SearchCatalog(_o, [], null, token),
                json => AmazonSellerParsers.AddCatalog(json, result.Table, _o.MaxResults, _o.Marketplace.Id), ct, maxPages: 10);
        }
        else
        {
            foreach (var ids in _o.Identifiers.Take(_o.MaxResults).Chunk(20))
                AmazonSellerParsers.AddCatalog(
                    await Call(AmazonSellerRequests.SearchCatalog(_o, ids, sellerId, null), ct),
                    result.Table, _o.MaxResults, _o.Marketplace.Id);
        }
        result.Table.Summary.Add($"Productos: {result.Table.Rows.Count}");
        return result;
    }

    private async Task<AmazonSellerRunResult> OffersAsync(CancellationToken ct)
    {
        var result = new AmazonSellerRunResult
        {
            Table = AmazonSellerParsers.OffersTable(),
            Title = Title($"Ofertas y Buy Box ({_o.ItemCondition})"),
        };
        foreach (var asins in _o.Identifiers.Chunk(20))
            AmazonSellerParsers.AddOffers(await Call(AmazonSellerRequests.ItemOffersBatch(_o, asins), ct), result.Table);

        var mine = result.Table.Rows.Count(r => r.GetValueOrDefault("Tienes la Buy Box") == "si");
        result.Table.Summary.Add($"ASINs: {result.Table.Rows.Count} · Con tu Buy Box: {mine}");
        return result;
    }

    private async Task<AmazonSellerRunResult> ListingsAsync(CancellationToken ct)
    {
        var sellerId = _creds.RequireSellerId();
        var result = new AmazonSellerRunResult { Table = AmazonSellerParsers.ListingsTable(), Title = Title("Mis listings") };

        if (_o.Identifiers.Count == 0)
        {
            await PageAsync(result,
                token => AmazonSellerRequests.SearchListings(_o, sellerId, [], token),
                json => AmazonSellerParsers.AddListings(json, result.Table, _o.MaxResults, _o.Marketplace.Id), ct);
        }
        else
        {
            foreach (var skus in _o.Identifiers.Take(_o.MaxResults).Chunk(20))
                AmazonSellerParsers.AddListings(
                    await Call(AmazonSellerRequests.SearchListings(_o, sellerId, skus, null), ct),
                    result.Table, _o.MaxResults, _o.Marketplace.Id);
        }
        AmazonSellerParsers.SummarizeListings(result.Table);
        return result;
    }

    private async Task<AmazonSellerRunResult> FeesAsync(CancellationToken ct)
    {
        var result = new AmazonSellerRunResult
        {
            Table = AmazonSellerParsers.FeesTable(),
            Title = Title($"Tarifas a {AmazonSellerParsers.Fmt(_o.Price ?? 0)} {_o.Marketplace.Currency} ({(_o.FulfilledByAmazon ? "FBA" : "FBM")})"),
        };
        foreach (var asins in _o.Identifiers.Chunk(20))
            AmazonSellerParsers.AddFees(await Call(AmazonSellerRequests.FeesEstimates(_o, asins), ct),
                result.Table, _o.Price ?? 0, _o.Marketplace.Currency);
        return result;
    }

    private async Task<AmazonSellerRunResult> FinancesAsync(CancellationToken ct)
    {
        var result = new AmazonSellerRunResult { Table = AmazonSellerParsers.TransactionsTable(), Title = Title("Finanzas") };
        await PageAsync(result,
            token => AmazonSellerRequests.ListTransactions(_o, token),
            json => AmazonSellerParsers.AddTransactions(json, result.Table, _o.MaxResults), ct);
        AmazonSellerParsers.SummarizeTransactions(result.Table);
        return result;
    }

    private async Task<AmazonSellerRunResult> ReportAsync(CancellationToken ct)
    {
        var reportId = AmazonSellerParsers.ParseReportId(await Call(AmazonSellerRequests.CreateReport(_o), ct));
        if (reportId == "") throw new AmazonSellerException("Amazon no devolvio el id del informe.");
        await _log($"Amazon: informe {_o.ReportType} solicitado (id {reportId}); esperando a que se genere...");

        var deadline = DateTime.UtcNow.AddMinutes(_o.ReportTimeoutMinutes);
        string? documentId = null;
        var wait = TimeSpan.FromSeconds(15);
        while (true)
        {
            var (status, docId) = AmazonSellerParsers.ParseReportStatus(await Call(AmazonSellerRequests.GetReport(reportId), ct));
            if (status == "DONE") { documentId = docId; break; }
            if (status is "CANCELLED")
                throw new AmazonSellerException(
                    "Amazon cancelo el informe: normalmente porque no hay datos para ese periodo o ya existe uno identico reciente.");
            if (status is "FATAL")
                throw new AmazonSellerException(
                    $"Amazon no pudo generar el informe {_o.ReportType} (FATAL). Revisa el tipo, el periodo y las opciones.");
            if (DateTime.UtcNow >= deadline)
                throw new AmazonSellerException(
                    $"El informe {reportId} sigue en {status} tras {_o.ReportTimeoutMinutes} min. Sube el tiempo de espera o vuelve a ejecutar mas tarde.");

            await DelayAsync(wait, ct);
            // getReport admite 2 llamadas/s: se espacian los sondeos poco a poco hasta 60 s.
            wait = TimeSpan.FromSeconds(Math.Min(60, wait.TotalSeconds * 1.5));
        }

        if (documentId is null) throw new AmazonSellerException("El informe termino sin documento.");
        var (url, compression) = AmazonSellerParsers.ParseReportDocument(
            await Call(AmazonSellerRequests.GetReportDocument(documentId), ct));
        var bytes = await _api.DownloadDocumentAsync(url, compression, ct);
        var text = AmazonSellerParsers.DecodeReport(bytes);

        var isJson = text.TrimStart().StartsWith('{') || text.TrimStart().StartsWith('[');
        var stamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmm");
        var label = AmazonSellerOperations.ReportTypes.FirstOrDefault(r => r.Type == _o.ReportType).Label ?? _o.ReportType;

        AmazonSellerRunResult result;
        if (_o.ReportType == "GET_SALES_AND_TRAFFIC_REPORT" && isJson)
            result = new() { Table = AmazonSellerParsers.ParseSalesAndTraffic(text, _o.MaxResults), Title = Title(label) };
        else if (isJson)
            result = new() { Table = new AmazonSellerTable("Informe"), Title = Title(label), RawContent = text };
        else
            result = new() { Table = AmazonSellerParsers.ParseTsvReport(text, _o.MaxResults), Title = Title(label) };

        result.Document = (
            $"amazon-{_o.ReportType.ToLowerInvariant()}-{stamp}.{(isJson ? "json" : "tsv")}",
            Encoding.UTF8.GetBytes(text),
            isJson ? "application/json" : "text/tab-separated-values");
        return result;
    }

    private async Task<AmazonSellerRunResult> ListingUpdateAsync(CancellationToken ct)
    {
        var sellerId = _creds.RequireSellerId();
        var result = new AmazonSellerRunResult
        {
            Table = AmazonSellerParsers.ListingUpdateTable(),
            Title = Title(_o.ApplyChanges ? "Actualizar listing" : "Actualizar listing (solo validacion)"),
        };

        foreach (var change in _o.ListingChanges)
        {
            var productType = change.ProductType;
            if (string.IsNullOrWhiteSpace(productType))
            {
                var listing = await _api.SendRawAsync(_creds, Region, _o.Sandbox,
                    AmazonSellerRequests.GetListing(_o, sellerId, change.Sku), ct);
                productType = listing.IsSuccess ? AmazonSellerParsers.ParseProductType(listing.Body, _o.Marketplace.Id) : null;
                if (productType is null)
                {
                    result.Table.Add(("SKU", change.Sku), ("Resultado", "ERROR"),
                        ("Problemas", listing.IsSuccess
                            ? "No se pudo saber el tipo de producto: indica 'productType' en la configuracion."
                            : $"El SKU no existe en {_o.Marketplace.Name} ({listing.StatusCode})."));
                    continue;
                }
            }

            var response = await _api.SendRawAsync(_creds, Region, _o.Sandbox,
                AmazonSellerRequests.PatchListing(_o, sellerId, change, productType), ct);
            if (response.IsSuccess)
                AmazonSellerParsers.AddListingUpdate(response.Body, result.Table, change);
            else
                result.Table.Add(("SKU", change.Sku), ("Resultado", "ERROR"), ("Cambios", AmazonSellerParsers.DescribeChange(change)),
                    ("Problemas", AmazonSellerService.DescribeError(response.StatusCode, response.Body, "patchListingsItem")));
        }

        var ok = result.Table.Rows.Count(r => r["Resultado"] is "ACCEPTED" or "VALID");
        result.Table.Summary.Add(_o.ApplyChanges
            ? $"Enviados: {ok}/{result.Table.Rows.Count}. Amazon tarda unos minutos en procesarlos."
            : $"Validados sin errores: {ok}/{result.Table.Rows.Count}. Nada se ha publicado: activa 'Aplicar cambios' para enviarlos.");
        if (ok < result.Table.Rows.Count)
            result.Warnings.Add($"{result.Table.Rows.Count - ok} SKU(s) con errores: revisa la columna Problemas.");
        return result;
    }

    private async Task<AmazonSellerRunResult> ReviewRequestAsync(CancellationToken ct)
    {
        var result = new AmazonSellerRunResult
        {
            Table = AmazonSellerParsers.ReviewRequestTable(),
            Title = Title(_o.ApplyChanges ? "Solicitar resenas" : "Solicitar resenas (solo comprobacion)"),
        };

        var first = true;
        foreach (var orderId in _o.Identifiers)
        {
            // Solicitations admite 1 llamada por segundo.
            if (!first) await DelayAsync(TimeSpan.FromSeconds(1.1), ct);
            first = false;

            var check = await _api.SendRawAsync(_creds, Region, _o.Sandbox, AmazonSellerRequests.SolicitationActions(_o, orderId), ct);
            if (!check.IsSuccess)
            {
                result.Table.Add(("Pedido", orderId), ("Resultado", "error"),
                    ("Detalle", AmazonSellerService.ReadSpApiError(check.Body)));
                continue;
            }
            if (!AmazonSellerParsers.CanRequestReview(check.Body))
            {
                result.Table.Add(("Pedido", orderId), ("Resultado", "no disponible"),
                    ("Detalle", "Fuera de plazo (5-30 dias tras la entrega) o ya solicitada."));
                continue;
            }
            if (!_o.ApplyChanges)
            {
                result.Table.Add(("Pedido", orderId), ("Resultado", "se puede solicitar"), ("Detalle", "Modo prueba: no se ha enviado."));
                continue;
            }

            await DelayAsync(TimeSpan.FromSeconds(1.1), ct);
            var send = await _api.SendRawAsync(_creds, Region, _o.Sandbox, AmazonSellerRequests.CreateReviewSolicitation(_o, orderId), ct);
            result.Table.Add(("Pedido", orderId),
                ("Resultado", send.IsSuccess ? "enviada" : "error"),
                ("Detalle", send.IsSuccess ? "" : AmazonSellerService.ReadSpApiError(send.Body)));
        }

        var byResult = result.Table.Rows.GroupBy(r => r["Resultado"]).Select(g => $"{g.Key}: {g.Count()}");
        result.Table.Summary.Add($"Pedidos: {result.Table.Rows.Count} · " + string.Join(", ", byResult));
        return result;
    }
}
