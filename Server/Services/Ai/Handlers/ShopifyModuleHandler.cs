using Server.Models;
using Server.Services.Shopify;
using Server.Services.ShopifyStore;

namespace Server.Services.Ai.Handlers;

/// <summary>
/// Modulo "Shopify": un unico modulo para todo lo que se hace en la tienda. No
/// decide nada por si mismo: recibe por "input_data" una lista de acciones en
/// JSON (<c>{"acciones": [{"accion": "...", "parametros": {...}}]}</c>), que
/// normalmente escribe un modulo de Texto con las instrucciones de
/// <see cref="ShopifyInstructions"/>, y las ejecuta en orden.
///
/// La configuracion dice que acciones estan permitidas ("acciones"), si se
/// aplican de verdad los cambios ("applyChanges"; si no, todo va en modo prueba)
/// y si un paso con error para el resto ("onError" = "stop", por defecto) o se
/// sigue ("continue"). Antes de ejecutar nada se valida el plan entero.
///
/// La credencial es una conexion de Shopify: la elegida en el modulo
/// ("connectionId") o la asignada al proyecto.
/// </summary>
public class ShopifyModuleHandler : IModuleHandler
{
    public const string Type = "Shopify";
    public const string InputPort = "input_data";
    public const string OutputPort = "output_text";

    private readonly ShopifyService _shopify;
    private readonly ITenantDbContextFactory _tenantFactory;

    public string ModuleType => Type;

    public ShopifyModuleHandler(ShopifyService shopify, ITenantDbContextFactory tenantFactory)
    {
        _shopify = shopify;
        _tenantFactory = tenantFactory;
    }

    public async Task<ModuleResult> ExecuteAsync(ModuleExecutionContext ctx)
    {
        if (!ShopifyInstructions.HasActionsField(ctx.GetInputFormat(InputPort)))
            return ModuleResult.Failed(
                "La conexion de entrada del modulo Shopify necesita el Formato de la conexion de Shopify " +
                "(un JSON con \"acciones\"). Abre el formato de esa conexion: se rellena solo con las acciones permitidas.");

        var connection = await ResolveConnectionAsync(ctx);
        if (connection is null)
            return ModuleResult.Failed(
                "No hay conexion de Shopify: elige una en la configuracion del modulo o asigna una al proyecto.");

        var allowed = ShopifyActions.ParseAllowed(ctx.Config.ContainsKey("acciones") ? ctx.GetConfig("acciones") : null);
        var applyChanges = ShopifyPlan.IsTrue(ctx.GetConfig("applyChanges"));
        var stopOnError = !string.Equals(ctx.GetConfig("onError"), "continue", StringComparison.OrdinalIgnoreCase);
        var format = ctx.GetConfig("outputFormat") is "json" ? "json" : "table";

        var (steps, errors) = ShopifyPlan.Parse(ctx.GetInputText(InputPort), allowed, applyChanges, DateTimeOffset.UtcNow);
        if (steps is null)
        {
            foreach (var e in errors) await ctx.LogWarningAsync(e);
            return ModuleResult.Failed("No se ha ejecutado ninguna accion: el plan no es valido. " + string.Join(" ", errors));
        }

        await ctx.LogInfoAsync(
            $"Shopify {connection.ShopDomain}: {steps.Count} accion(es) [{string.Join(", ", steps.Select(s => s.Action.Id))}]" +
            (applyChanges ? "" : " · modo prueba: no se cambia nada en la tienda"));

        ShopifyPlanReport report;
        try
        {
            var session = await _shopify.OpenSessionAsync(connection.ShopDomain, connection.ClientId, connection.ClientSecret, ctx.CancellationToken);
            var executor = new ShopifyPlanExecutor(session, new ShopifyBlogGateway(_shopify, connection),
                session.ShopDomain, applyChanges, stopOnError, ctx.LogInfoAsync);
            report = await executor.RunAsync(steps, ctx.CancellationToken);
        }
        catch (Exception ex) when (ex is ShopifyStoreException or HttpRequestException or TimeoutException)
        {
            // Errores al pedir el token o al leer la tienda, antes del primer paso.
            return ModuleResult.Failed(ex.Message);
        }

        foreach (var step in report.Steps)
            foreach (var w in step.Warnings)
                await ctx.LogWarningAsync($"{step.Step.Describe()}: {w}");

        var content = report.Format(format);
        if (stopOnError && report.FirstError is { } failed)
        {
            // Lo hecho antes del error queda hecho: el informe va al log para revisarlo.
            await ctx.LogInfoAsync(content);
            var done = report.Count(ShopifyStepStatus.Done) + report.Count(ShopifyStepStatus.DryRun);
            return ModuleResult.Failed(
                $"{failed.Step.Describe()} fallo: {failed.Error} · Pasos completados antes: {done}; " +
                $"sin ejecutar: {report.Count(ShopifyStepStatus.Skipped)}. El informe completo esta en el log.");
        }

        await ctx.LogInfoAsync($"Shopify: {report.Summary}");
        return ModuleResult.Completed(new StepOutput
        {
            Type = "text",
            Title = report.Title,
            Content = content,
            Summary = report.Summary,
            Metadata = new Dictionary<string, object>
            {
                ["shop"] = connection.ShopDomain,
                ["actions"] = steps.Select(s => s.Action.Id).ToList(),
                ["applied"] = applyChanges,
                ["errors"] = report.Count(ShopifyStepStatus.Error),
                ["format"] = format,
            },
        });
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
