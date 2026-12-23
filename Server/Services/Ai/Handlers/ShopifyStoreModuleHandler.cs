using Server.Models;
using Server.Services.Shopify;
using Server.Services.ShopifyStore;

namespace Server.Services.Ai.Handlers;

/// <summary>
/// Modulo "Shopify": ejecuta una operacion de la Admin GraphQL API de la tienda
/// (productos, pedidos, clientes, inventario, colecciones, resumen de ventas,
/// crear o actualizar productos, crear descuentos o una consulta GraphQL libre).
/// La operacion es el "modelo" del modulo.
///
/// La credencial es una conexion de Shopify (la misma que usa el blog): la elegida
/// en la configuracion del modulo ("connectionId") o, si no hay, la asignada al
/// proyecto. No usa API key.
///
/// Es una fuente de datos: sin entrada conectada arranca solo. Si se conecta un
/// modulo a "input_data", aprovecha su texto (busqueda, SKUs, el JSON de un
/// producto, un codigo de descuento o la consulta, segun la operacion).
/// </summary>
public class ShopifyStoreModuleHandler : IModuleHandler
{
    public const string Type = "Shopify";
    public const string InputPort = "input_data";
    public const string OutputPort = "output_text";

    private readonly ShopifyService _shopify;
    private readonly ITenantDbContextFactory _tenantFactory;

    public string ModuleType => Type;

    public ShopifyStoreModuleHandler(ShopifyService shopify, ITenantDbContextFactory tenantFactory)
    {
        _shopify = shopify;
        _tenantFactory = tenantFactory;
    }

    public async Task<ModuleResult> ExecuteAsync(ModuleExecutionContext ctx)
    {
        var connection = await ResolveConnectionAsync(ctx);
        if (connection is null)
            return ModuleResult.Failed(
                "No hay conexion de Shopify: elige una en la configuracion del modulo o asigna una al proyecto.");

        var input = ctx.GetInputText(InputPort);
        var (options, error) = ShopifyStoreConfig.FromConfig(
            ctx.Node.AiModule.ModelName, key => ctx.GetConfig(key), input, DateTimeOffset.UtcNow);
        if (options is null)
            return ModuleResult.Failed(error ?? "Configuracion de Shopify no valida");

        await ctx.LogInfoAsync($"Shopify {options.Operation.Label} · {connection.ShopDomain} · permisos: {options.Operation.Scopes}");
        if (options.Operation.IsWrite && !options.ApplyChanges)
            await ctx.LogInfoAsync("Shopify: modo prueba. Se muestra lo que se haria, pero no se cambia nada en la tienda.");

        ShopifyStoreRunResult result;
        try
        {
            var session = await _shopify.OpenSessionAsync(connection.ShopDomain, connection.ClientId, connection.ClientSecret, ctx.CancellationToken);
            var runner = new ShopifyStoreRunner(session, options, session.ShopDomain, ctx.LogInfoAsync);
            result = await runner.RunAsync(ctx.CancellationToken);
        }
        catch (ShopifyStoreException ex)
        {
            return ModuleResult.Failed(ex.Message);
        }
        catch (HttpRequestException ex)
        {
            // Errores al pedir el token (dominio, Client ID o Client Secret).
            return ModuleResult.Failed(ex.Message);
        }
        catch (TimeoutException ex)
        {
            return ModuleResult.Failed(ex.Message);
        }

        foreach (var warning in result.Warnings)
            await ctx.LogWarningAsync(warning);
        await ctx.LogInfoAsync($"Shopify: {result.Table.Rows.Count} fila(s).");

        var output = new StepOutput
        {
            Type = "text",
            Title = result.Title,
            Content = result.RawContent ?? result.Table.Format(options.OutputFormat, result.Title),
            Summary = result.Table.Summary.FirstOrDefault() ?? $"{result.Table.Rows.Count} filas",
            Metadata = new Dictionary<string, object>
            {
                ["operation"] = options.Operation.Id,
                ["shop"] = connection.ShopDomain,
                ["rowCount"] = result.Table.Rows.Count,
                ["format"] = options.OutputFormat,
                ["applied"] = options.Operation.IsWrite && options.ApplyChanges,
            },
        };
        return ModuleResult.Completed(output);
    }

    private async Task<ShopifyConnection?> ResolveConnectionAsync(ModuleExecutionContext ctx)
    {
        if (Guid.TryParse(ctx.GetConfig("connectionId"), out var id))
        {
            await using var db = _tenantFactory.Create(ctx.TenantDbName);
            var chosen = await db.ShopifyConnections.FindAsync([id], ctx.CancellationToken);
            if (chosen is not null) return chosen;
            await ctx.LogWarningAsync("La conexion de Shopify elegida en el modulo ya no existe; se usa la del proyecto.");
        }
        return ctx.Project.ShopifyConnection;
    }
}
