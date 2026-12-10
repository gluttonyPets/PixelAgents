using Server.Models;
using Server.Services.AmazonSeller;

namespace Server.Services.Ai.Handlers;

/// <summary>
/// Modulo "Amazon Seller": ejecuta una operacion de la Selling Partner API
/// (pedidos, inventario, catalogo, ofertas, listings, tarifas, finanzas,
/// informes, actualizar un listing o solicitar resenas). La operacion es el
/// "modelo" del modulo; la credencial, la API key del proveedor "AmazonSeller"
/// (JSON con clientId, clientSecret, refreshToken y opcionalmente sellerId).
///
/// Es una fuente de datos: sin entrada conectada arranca solo. Si se conecta un
/// modulo a "input_data", aprovecha su texto (ASINs, SKUs, IDs de pedido, palabras
/// clave o el JSON de cambios de un listing, segun la operacion). Emite el
/// resultado por "output_text" y, en los informes, el documento completo como archivo.
/// </summary>
public class AmazonSellerModuleHandler : IModuleHandler
{
    public const string Type = "AmazonSeller";
    public const string InputPort = "input_data";
    public const string OutputPort = "output_text";

    private readonly AmazonSellerService _amazon;

    public string ModuleType => Type;

    public AmazonSellerModuleHandler(AmazonSellerService amazon) => _amazon = amazon;

    public async Task<ModuleResult> ExecuteAsync(ModuleExecutionContext ctx)
    {
        AmazonSellerCredentials creds;
        try
        {
            creds = AmazonSellerCredentials.Parse(ctx.Node.AiModule.ApiKey?.EncryptedKey);
        }
        catch (AmazonSellerException ex)
        {
            return ModuleResult.Failed(ex.Message);
        }

        var input = ctx.GetInputText(InputPort);
        var (options, error) = AmazonSellerConfig.FromConfig(
            ctx.Node.AiModule.ModelName, key => ctx.GetConfig(key), input, DateTimeOffset.UtcNow);
        if (options is null)
            return ModuleResult.Failed(error ?? "Configuracion de Amazon Seller no valida");

        await ctx.LogInfoAsync(Describe(options));
        if (options.Operation.IsWrite && !options.ApplyChanges)
            await ctx.LogInfoAsync("Amazon: modo prueba. Se valida contra Amazon pero no se cambia nada en la cuenta.");

        AmazonSellerRunResult result;
        try
        {
            var runner = new AmazonSellerRunner(_amazon, creds, options, ctx.LogInfoAsync);
            result = await runner.RunAsync(ctx.CancellationToken);
        }
        catch (AmazonSellerException ex)
        {
            return ModuleResult.Failed(ex.Message);
        }

        foreach (var warning in result.Warnings)
            await ctx.LogWarningAsync(warning);
        await ctx.LogInfoAsync($"Amazon: {result.Table.Rows.Count} fila(s).");

        var files = new List<ProducedFile>();
        if (result.Document is { } doc)
            files.Add(new ProducedFile { FileName = doc.FileName, Data = doc.Data, ContentType = doc.ContentType });

        var output = new StepOutput
        {
            Type = "text",
            Title = result.Title,
            Content = result.RawContent ?? result.Table.Format(options.OutputFormat, result.Title),
            Summary = result.Table.Summary.FirstOrDefault() ?? $"{result.Table.Rows.Count} filas",
            Metadata = new Dictionary<string, object>
            {
                ["operation"] = options.Operation.Id,
                ["marketplace"] = options.Marketplace.Code,
                ["rowCount"] = result.Table.Rows.Count,
                ["format"] = options.OutputFormat,
                ["applied"] = options.Operation.IsWrite && options.ApplyChanges,
            },
        };

        return ModuleResult.Completed(output, files: files);
    }

    private static string Describe(AmazonSellerOptions o)
    {
        var parts = new List<string>
        {
            $"Amazon {o.Operation.Label}",
            o.Marketplace.Name + (o.Sandbox ? " (sandbox)" : ""),
        };
        if (o.Operation.Id is AmazonSellerOperations.Orders or AmazonSellerOperations.Finances or AmazonSellerOperations.Reports)
            parts.Add($"desde {o.From:yyyy-MM-dd}" + (o.To is { } to ? $" hasta {to:yyyy-MM-dd}" : ""));
        if (o.Operation.Id == AmazonSellerOperations.Reports) parts.Add(o.ReportType);
        if (o.Identifiers.Count > 0) parts.Add($"{o.Identifiers.Count} identificador(es)");
        if (!string.IsNullOrWhiteSpace(o.Keywords) && o.IdentifierType == "KEYWORDS") parts.Add($"\"{o.Keywords}\"");
        if (o.ListingChanges.Count > 0) parts.Add($"{o.ListingChanges.Count} SKU(s)");
        parts.Add($"hasta {o.MaxResults} resultados");
        return string.Join(" · ", parts);
    }
}
