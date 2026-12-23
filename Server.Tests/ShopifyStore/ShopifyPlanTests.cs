using Server.Services.ShopifyStore;
using Xunit;

namespace Server.Tests.ShopifyStore;

/// <summary>
/// Catalogo de acciones, instrucciones del .md, formato de la conexion y lectura
/// y validacion del plan que llega por la entrada.
/// </summary>
public class ShopifyPlanTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 23, 12, 0, 0, TimeSpan.Zero);
    private static readonly string[] AllIds = ShopifyActions.All.Select(a => a.Id).ToArray();

    private static List<ShopifyPlanStep> Ok(string input, IReadOnlyCollection<string>? allowed = null, bool apply = false)
    {
        var (steps, errors) = ShopifyPlan.Parse(input, allowed ?? AllIds, apply, Now);
        Assert.Empty(errors);
        return steps!;
    }

    private static List<string> Fails(string input, IReadOnlyCollection<string>? allowed = null)
    {
        var (steps, errors) = ShopifyPlan.Parse(input, allowed ?? AllIds, false, Now);
        Assert.Null(steps);
        Assert.NotEmpty(errors);
        return errors;
    }

    // ─── Catalogo e instrucciones ───

    [Fact]
    public void ElMdTieneUnaSeccionPorAccionYNingunaDeMas()
    {
        Assert.Equal(AllIds.OrderBy(x => x), ShopifyInstructions.SectionIds.OrderBy(x => x));
    }

    [Fact]
    public void ElMdDocumentaTodosLosParametrosDeCadaAccion()
    {
        var md = ShopifyInstructions.Load();
        foreach (var action in ShopifyActions.All)
        {
            var section = ShopifyInstructions.For([action.Id]);
            foreach (var p in action.Params)
                Assert.True(section.Contains($"`{p.Name}`"), $"Falta `{p.Name}` en la seccion de {action.Id}");
        }
        Assert.Contains("\"acciones\"", md);
    }

    [Fact]
    public void Instrucciones_SoloLlevanLasAccionesPermitidas()
    {
        var text = ShopifyInstructions.For([ShopifyActions.ProductsSearch, ShopifyActions.DiscountCreate]);

        Assert.Contains("# Instrucciones para el modulo Shopify", text);
        Assert.Contains("Solo puedes usar estas: `productos.buscar`, `descuento.crear`.", text);
        Assert.Contains("## `productos.buscar`", text);
        Assert.Contains("## `descuento.crear`", text);
        Assert.DoesNotContain("## `producto.actualizar`", text);
        Assert.DoesNotContain("## `articulo.crear`", text);
    }

    [Fact]
    public void Formato_TieneAccionesYLasPermitidas()
    {
        var format = ShopifyInstructions.Format([ShopifyActions.OrdersSearch, ShopifyActions.ArticleCreate]);
        Assert.True(ShopifyInstructions.HasActionsField(format));
        Assert.Contains("una de: pedidos.buscar, articulo.crear", format);
        Assert.False(ShopifyInstructions.HasActionsField("{\"url\": \"\"}"));
        Assert.False(ShopifyInstructions.HasActionsField("no es json"));
    }

    [Fact]
    public void Permisos_SinConfigSoloLectura_ConClaveVaciaNinguna()
    {
        var defaults = ShopifyActions.ParseAllowed(null);
        Assert.Contains(ShopifyActions.ProductsSearch, defaults);
        Assert.Contains(ShopifyActions.BlogsList, defaults);
        Assert.DoesNotContain(ShopifyActions.ProductUpdate, defaults);
        Assert.DoesNotContain(ShopifyActions.GraphQl, defaults);

        Assert.Empty(ShopifyActions.ParseAllowed(""));
        Assert.Equal([ShopifyActions.ProductUpdate], ShopifyActions.ParseAllowed("producto.actualizar, inventada"));
        Assert.Equal([ShopifyActions.Sales], ShopifyActions.ParseAllowed("[\"VENTAS.RESUMEN\"]"));
    }

    [Fact]
    public void Permisos_ElNodoMandaSobreElModulo()
    {
        var allowed = ShopifyActions.AllowedFromJson(
            """{"acciones":"productos.buscar,producto.crear"}""", """{"acciones":"pedidos.buscar"}""");
        Assert.Equal([ShopifyActions.OrdersSearch], allowed);
        Assert.Equal(ShopifyActions.DefaultAllowed, ShopifyActions.AllowedFromJson(null, "{}"));
    }

    // ─── Plan ───

    [Fact]
    public void Plan_EnBloqueJson_TraduceLosParametrosAOpciones()
    {
        var steps = Ok("""
            Estas son las acciones:
            ```json
            {"acciones": [
              {"accion": "pedidos.buscar", "parametros": {"dias": 3, "estado_envio": "unfulfilled", "max": 10}},
              {"accion": "ventas.resumen", "parametros": {"desde": "2026-11-01", "hasta": "2026-11-30", "agrupar": "dia"}},
              {"accion": "inventario.consultar", "parametros": {"skus": ["A-1", "B-2"], "umbral": 2}}
            ]}
            ```
            """);

        Assert.Equal([1, 2, 3], steps.Select(s => s.Number));
        var orders = steps[0].StoreOptions!;
        Assert.Equal(Now.AddDays(-3), orders.From);
        Assert.Equal("unfulfilled", orders.FulfillmentStatus);
        Assert.Equal(10, orders.MaxResults);
        var sales = steps[1].StoreOptions!;
        Assert.Equal("day", sales.GroupBy);
        Assert.NotNull(sales.To);
        var inventory = steps[2].StoreOptions!;
        Assert.Equal(["A-1", "B-2"], inventory.Skus);
        Assert.Equal(2, inventory.LowStockThreshold);
    }

    [Fact]
    public void Plan_ProductosConParametrosEnEspanol()
    {
        var steps = Ok("""
            {"acciones": [{"accion": "producto.crear", "parametros": {
              "titulo": "Taza", "descripcion": "Linea 1", "precio": 12.9, "precio_comparacion": 15,
              "proveedor": "Acme", "etiquetas": ["cocina"], "seo_titulo": "Taza SEO", "seo_descripcion": "Meta"}}]}
            """, apply: true);

        var options = steps[0].StoreOptions!;
        Assert.True(options.ApplyChanges);
        var c = Assert.Single(options.ProductChanges);
        Assert.Equal("Taza", c.Title);
        Assert.Equal("<p>Linea 1</p>", c.DescriptionHtml);
        Assert.Equal(12.9m, c.Price);
        Assert.Equal(15m, c.CompareAtPrice);
        Assert.Equal("Acme", c.Vendor);
        Assert.Equal(["cocina"], c.Tags);
        Assert.Equal("Taza SEO", c.SeoTitle);
        Assert.Equal("Meta", c.SeoDescription);
        Assert.Equal("DRAFT", c.Status);
    }

    [Fact]
    public void Plan_Descuento_PorcentajeOImporte()
    {
        var percent = Ok("""[{"accion":"descuento.crear","parametros":{"codigo":"VERANO20","porcentaje":20,"una_vez_por_cliente":true}}]""");
        var d = percent[0].StoreOptions!.Discount!;
        Assert.Equal("percentage", d.ValueType);
        Assert.Equal(20m, d.Value);
        Assert.True(d.OncePerCustomer);

        var amount = Ok("""[{"accion":"descuento.crear","parametros":{"codigo":"MENOS5","importe":"5,00"}}]""");
        Assert.Equal("amount", amount[0].StoreOptions!.Discount!.ValueType);

        Assert.Contains(Fails("""[{"accion":"descuento.crear","parametros":{"codigo":"X","porcentaje":5,"importe":5}}]"""),
            e => e.Contains("no los dos"));
        Assert.Contains(Fails("""[{"accion":"descuento.crear","parametros":{"codigo":"X"}}]"""),
            e => e.Contains("'porcentaje' o 'importe'"));
    }

    [Fact]
    public void Plan_AccionNoPermitida_NoSeEjecutaNada()
    {
        var errors = Fails("""
            {"acciones": [
              {"accion": "productos.buscar", "parametros": {}},
              {"accion": "producto.actualizar", "parametros": {"handle": "taza", "precio": 1}}
            ]}
            """, allowed: [ShopifyActions.ProductsSearch]);
        Assert.Equal("Paso 2: la accion 'producto.actualizar' no esta permitida en este modulo.", Assert.Single(errors));
    }

    [Fact]
    public void Plan_RecogeTodosLosErroresConSuPaso()
    {
        var errors = Fails("""
            {"acciones": [
              {"accion": "borrar.todo"},
              {"accion": "articulo.crear", "parametros": {"titulo": "Sin cuerpo"}},
              {"accion": "pedidos.buscar", "parametros": {"max": 99999}},
              "texto suelto",
              {"accion": "articulo.modificar", "parametros": {"url": "mi-articulo"}}
            ]}
            """);
        Assert.Equal(5, errors.Count);
        Assert.Contains("Paso 1: accion desconocida 'borrar.todo'.", errors);
        Assert.Contains(errors, e => e.StartsWith("Paso 2 (articulo.crear): falta el parametro obligatorio 'cuerpo'"));
        // El error de la operacion habla del parametro de la accion, no de la clave interna.
        Assert.Contains(errors, e => e.StartsWith("Paso 3 (pedidos.buscar)") && e.Contains("'max'"));
        Assert.Contains("Paso 4: no es un objeto.", errors);
        Assert.Contains(errors, e => e.StartsWith("Paso 5 (articulo.modificar): no hay ningun cambio"));
    }

    [Theory]
    [InlineData("no es json", "no es el JSON de acciones")]
    [InlineData("{\"acciones\": [", "no es valido")]
    [InlineData("{\"otra\": []}", "Falta la lista \"acciones\"")]
    public void Plan_EntradaNoValida(string input, string expected)
    {
        Assert.Contains(expected, Assert.Single(Fails(input)));
    }

    [Fact]
    public void Plan_Vacio_Vale_YMasDeVeinte_No()
    {
        Assert.Empty(Ok("""{"acciones": []}"""));
        var many = "[" + string.Join(",", Enumerable.Range(0, 21).Select(_ => """{"accion":"colecciones.listar"}""")) + "]";
        Assert.Contains("maximo por ejecucion es 20", Assert.Single(Fails(many)));
    }

    [Fact]
    public void Plan_AccionesDelBlog_NoTienenOpcionesDeTienda()
    {
        var steps = Ok("""
            {"acciones": [
              {"accion": "blogs.listar"},
              {"accion": "articulo.crear", "parametros": {"titulo": "Hola", "cuerpo": "Texto", "etiquetas": ["a", "b"], "publicado": "si"}}
            ]}
            """);
        Assert.All(steps, s => Assert.Null(s.StoreOptions));
        Assert.Equal(["a", "b"], steps[1].List("etiquetas"));
        Assert.True(steps[1].Flag("publicado"));
    }
}
