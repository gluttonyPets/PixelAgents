using System.Text.Json;

namespace Server.Services.ShopifyStore;

/// <summary>Parametro de una accion: nombre en el JSON, tipo y si es obligatorio.</summary>
public sealed record ShopifyActionParam(string Name, string Type, bool Required, string Description);

/// <summary>
/// Accion que el modulo Shopify sabe ejecutar. El modulo anterior (normalmente
/// uno de Texto) escribe una lista de acciones en JSON; el modulo las valida
/// contra las permitidas en su configuracion y las ejecuta en orden.
/// </summary>
/// <param name="Group">"lectura", "escritura" o "blog" (para agrupar los permisos).</param>
/// <param name="Operation">Operacion interna de <see cref="ShopifyStoreOperations"/>; null en las del blog.</param>
public sealed record ShopifyAction(
    string Id, string Label, string Group, bool IsWrite, string Scopes, string Description,
    string? Operation, IReadOnlyList<ShopifyActionParam> Params);

public static class ShopifyActions
{
    public const string ProductsSearch = "productos.buscar";
    public const string OrdersSearch = "pedidos.buscar";
    public const string CustomersSearch = "clientes.buscar";
    public const string Inventory = "inventario.consultar";
    public const string Collections = "colecciones.listar";
    public const string Sales = "ventas.resumen";
    public const string BlogsList = "blogs.listar";
    public const string ProductCreate = "producto.crear";
    public const string ProductUpdate = "producto.actualizar";
    public const string DiscountCreate = "descuento.crear";
    public const string ArticleCreate = "articulo.crear";
    public const string ArticleUpdate = "articulo.modificar";
    public const string GraphQl = "graphql.consulta";

    /// <summary>Acciones como mucho por ejecucion.</summary>
    public const int MaxActions = 20;

    private static ShopifyActionParam P(string name, string type, string description, bool required = false) =>
        new(name, type, required, description);

    private static readonly ShopifyActionParam Query = P("query", "texto", "Filtro en la sintaxis de busqueda de Shopify (p. ej. tag:verano vendor:Acme)");
    private static readonly ShopifyActionParam Max = P("max", "numero", "Maximo de resultados");
    private static readonly ShopifyActionParam Days = P("dias", "numero", "Ultimos N dias (si no hay fechas)");
    private static readonly ShopifyActionParam From = P("desde", "fecha", "Fecha de inicio AAAA-MM-DD");
    private static readonly ShopifyActionParam To = P("hasta", "fecha", "Fecha de fin AAAA-MM-DD");

    private static readonly ShopifyActionParam[] ProductFields =
    [
        P("titulo", "texto", "Titulo del producto"),
        P("descripcion", "texto", "Descripcion (texto o HTML)"),
        P("precio", "numero", "Precio de venta"),
        P("precio_comparacion", "numero", "Precio anterior tachado (0 = quitarlo)"),
        P("proveedor", "texto", "Proveedor o marca"),
        P("tipo", "texto", "Tipo de producto"),
        P("etiquetas", "lista", "Etiquetas (sustituyen a las actuales al actualizar)"),
        P("estado", "texto", "ACTIVE, DRAFT, ARCHIVED o UNLISTED"),
        P("seo_titulo", "texto", "Titulo SEO"),
        P("seo_descripcion", "texto", "Meta descripcion"),
    ];

    private static readonly ShopifyActionParam[] ArticleFields =
    [
        P("extracto", "texto", "Resumen del articulo"),
        P("autor", "texto", "Nombre del autor"),
        P("etiquetas", "lista", "Etiquetas del articulo"),
        P("seo_titulo", "texto", "Titulo SEO"),
        P("seo_descripcion", "texto", "Meta descripcion"),
        P("imagen_url", "texto", "URL publica de la imagen destacada"),
    ];

    public static readonly ShopifyAction[] All =
    [
        new(ProductsSearch, "Buscar productos", "lectura", false, "read_products",
            "Lista productos con estado, precio, stock, variantes, etiquetas y URL.",
            ShopifyStoreOperations.Products, [Query, P("estado", "texto", "ACTIVE, DRAFT, ARCHIVED o UNLISTED"), Max]),
        new(OrdersSearch, "Buscar pedidos", "lectura", false, "read_orders",
            "Pedidos de un periodo con cliente, estado de pago y de envio, total y productos.",
            ShopifyStoreOperations.Orders,
            [Days, From, To, P("estado_pago", "texto", "paid, pending, refunded..."), P("estado_envio", "texto", "unfulfilled, fulfilled, partial..."), Query, Max]),
        new(CustomersSearch, "Buscar clientes", "lectura", false, "read_customers",
            "Clientes con email, numero de pedidos, gasto total, pais y etiquetas.",
            ShopifyStoreOperations.Customers, [Query, Max]),
        new(Inventory, "Consultar inventario", "lectura", false, "read_products, read_inventory",
            "Stock por variante y SKU, con aviso de agotados y de stock bajo.",
            ShopifyStoreOperations.Inventory, [P("skus", "lista", "SKUs a consultar (vacio = todos)"), P("umbral", "numero", "Avisar con este stock o menos"), Query, Max]),
        new(Collections, "Listar colecciones", "lectura", false, "read_products",
            "Colecciones de la tienda con su numero de productos.",
            ShopifyStoreOperations.Collections, [Query, Max]),
        new(Sales, "Resumen de ventas", "lectura", false, "read_orders",
            "Ingresos, pedidos, ticket medio, descuentos y reembolsos de un periodo, por producto o por dia.",
            ShopifyStoreOperations.Sales, [Days, From, To, P("agrupar", "texto", "producto o dia"), Query, Max]),
        new(BlogsList, "Listar blogs", "blog", false, "read_content",
            "Blogs de la tienda (handle y titulo), para saber donde publicar.",
            null, []),
        new(ProductCreate, "Crear producto", "escritura", true, "write_products",
            "Crea un producto, como borrador si no se indica otro estado.",
            ShopifyStoreOperations.ProductCreate, [.. ProductFields.Select(p => p.Name == "titulo" ? p with { Required = true } : p), P("sku", "texto", "SKU de la variante"), P("handle", "texto", "Identificador URL")]),
        new(ProductUpdate, "Actualizar producto", "escritura", true, "write_products",
            "Cambia campos de un producto existente; solo se tocan los que se indiquen.",
            ShopifyStoreOperations.ProductUpdate,
            [P("handle", "texto", "Handle del producto (o id, o sku)"), P("id", "texto", "Id del producto"), P("sku", "texto", "SKU de una variante: el precio solo cambia en ella"), .. ProductFields]),
        new(DiscountCreate, "Crear descuento", "escritura", true, "write_discounts",
            "Crea un codigo de descuento para todos los productos y clientes.",
            ShopifyStoreOperations.DiscountCreate,
            [P("codigo", "texto", "Codigo sin espacios", required: true), P("porcentaje", "numero", "Porcentaje de descuento (o importe)"),
             P("importe", "numero", "Importe fijo de descuento (o porcentaje)"), P("nombre", "texto", "Nombre interno"), From, To,
             P("usos_maximos", "numero", "Usos totales como mucho"), P("una_vez_por_cliente", "si/no", "Un uso por cliente"),
             P("pedido_minimo", "numero", "Importe minimo del pedido")]),
        new(ArticleCreate, "Crear articulo de blog", "blog", true, "write_content",
            "Publica un articulo en un blog de la tienda; como borrador salvo que se indique publicado.",
            null,
            [P("blog", "texto", "Handle o titulo del blog (opcional si la tienda solo tiene uno)"),
             P("titulo", "texto", "Titulo del articulo", required: true), P("cuerpo", "texto", "Cuerpo (texto o HTML)", required: true),
             P("slug", "texto", "Identificador URL"), P("publicado", "si/no", "Publicarlo ya (por defecto, borrador)"), .. ArticleFields]),
        new(ArticleUpdate, "Modificar articulo de blog", "blog", true, "write_content",
            "Cambia campos de un articulo existente; el resto, el handle y el estado se conservan.",
            null,
            [P("url", "texto", "URL, handle o id del articulo", required: true), P("blog", "texto", "Handle del blog (si se da solo el handle del articulo)"),
             P("titulo", "texto", "Nuevo titulo"), P("cuerpo", "texto", "Nuevo cuerpo (texto o HTML)"), .. ArticleFields]),
        new(GraphQl, "Consulta GraphQL", "avanzado", false, "los que pida la consulta",
            "Consulta libre de la Admin API para lo que no cubren las demas. Las mutaciones solo con 'Aplicar cambios'.",
            ShopifyStoreOperations.GraphQl,
            [P("consulta", "texto", "Consulta GraphQL", required: true), P("variables", "objeto", "Variables de la consulta")]),
    ];

    public static ShopifyAction? Find(string? id) =>
        All.FirstOrDefault(a => a.Id.Equals(id?.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>Permitidas por defecto cuando el modulo no dice nada: solo las de lectura.</summary>
    public static IReadOnlyList<string> DefaultAllowed => All.Where(a => !a.IsWrite && a.Group != "avanzado").Select(a => a.Id).ToList();

    /// <summary>
    /// Acciones permitidas segun la config "acciones" (lista separada por comas o
    /// array JSON). Sin la clave, las de lectura; con la clave vacia, ninguna.
    /// </summary>
    public static IReadOnlyList<string> ParseAllowed(string? raw)
    {
        if (raw is null) return DefaultAllowed;
        var t = raw.Trim();
        IEnumerable<string> ids;
        if (t.StartsWith('['))
        {
            try { ids = JsonSerializer.Deserialize<List<string>>(t) ?? []; }
            catch (JsonException) { ids = []; }
        }
        else ids = t.Split([',', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        return ids.Select(Find).Where(a => a is not null).Select(a => a!.Id).Distinct().ToList();
    }

    /// <summary>
    /// Lee "acciones" de la config del modulo de catalogo y de la del nodo (la del
    /// nodo manda). La usa el modulo de Texto de delante para saber que instrucciones
    /// mandar a la IA.
    /// </summary>
    public static IReadOnlyList<string> AllowedFromJson(string? moduleConfig, string? nodeConfig)
    {
        string? raw = null;
        foreach (var json in new[] { moduleConfig, nodeConfig })
        {
            if (string.IsNullOrWhiteSpace(json)) continue;
            try
            {
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("acciones", out var v))
                    raw = v.ValueKind == JsonValueKind.String ? v.GetString() : v.GetRawText();
            }
            catch (JsonException) { }
        }
        return ParseAllowed(raw);
    }
}

/// <summary>Una accion pedida en el JSON de entrada, con su posicion (base 1).</summary>
public sealed class ShopifyPlanStep
{
    public int Number { get; init; }
    public ShopifyAction Action { get; init; } = default!;
    /// <summary>Parametros tal cual llegan (clave en minusculas).</summary>
    public Dictionary<string, JsonElement> Params { get; init; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Opciones ya validadas de las acciones de tienda; null en las del blog.</summary>
    public ShopifyStoreOptions? StoreOptions { get; set; }

    public string? Text(string name)
    {
        if (!Params.TryGetValue(name, out var v)) return null;
        var s = v.ValueKind switch
        {
            JsonValueKind.String => v.GetString(),
            JsonValueKind.Number => v.GetRawText(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            JsonValueKind.Array => string.Join(",", v.EnumerateArray().Select(e => e.ValueKind == JsonValueKind.String ? e.GetString() : e.GetRawText())),
            JsonValueKind.Object => v.GetRawText(),
            _ => null,
        };
        return string.IsNullOrWhiteSpace(s) ? null : s.Trim();
    }

    public bool Flag(string name) => Text(name)?.ToLowerInvariant() is "true" or "1" or "si" or "sí" or "yes";

    public List<string>? List(string name) =>
        Text(name)?.Split([',', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct().ToList();

    public string Describe() => $"Paso {Number} ({Action.Id})";
}

/// <summary>
/// Lee y valida la lista de acciones que llega por la entrada del modulo Shopify.
/// Se valida todo antes de ejecutar nada: si una accion no existe, no esta
/// permitida o sus parametros no son validos, no se ejecuta ninguna.
/// </summary>
public static class ShopifyPlan
{
    /// <summary>Parametros de cada accion de tienda → clave de config de la operacion interna.</summary>
    private static readonly Dictionary<string, string> ConfigKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        ["query"] = "query",
        ["max"] = "maxResults",
        ["estado"] = "status",
        ["dias"] = "days",
        ["desde"] = "startDate",
        ["hasta"] = "endDate",
        ["estado_pago"] = "financialStatus",
        ["estado_envio"] = "fulfillmentStatus",
        ["skus"] = "skus",
        ["umbral"] = "lowStockThreshold",
        ["codigo"] = "code",
        ["nombre"] = "discountTitle",
        ["usos_maximos"] = "usageLimit",
        ["una_vez_por_cliente"] = "oncePerCustomer",
        ["pedido_minimo"] = "minimumSubtotal",
        ["consulta"] = "graphql",
        ["variables"] = "variables",
    };

    public static (List<ShopifyPlanStep>? Steps, List<string> Errors) Parse(
        string? input, IReadOnlyCollection<string> allowed, bool applyChanges, DateTimeOffset now)
    {
        var errors = new List<string>();
        var json = ShopifyStoreConfig.ExtractJson(input);
        if (json is null)
            return (null, ["La entrada no es el JSON de acciones: el modulo anterior tiene que devolver {\"acciones\": [...]}."]);

        JsonDocument doc;
        try { doc = JsonDocument.Parse(json); }
        catch (JsonException ex) { return (null, [$"El JSON de acciones no es valido: {ex.Message}"]); }

        using (doc)
        {
            var root = doc.RootElement;
            JsonElement list;
            if (root.ValueKind == JsonValueKind.Array) list = root;
            else if (root.ValueKind == JsonValueKind.Object
                     && TryGet(root, out var a, "acciones", "actions") && a.ValueKind == JsonValueKind.Array) list = a;
            else return (null, ["Falta la lista \"acciones\" en el JSON de entrada."]);

            var items = list.EnumerateArray().ToList();
            if (items.Count == 0) return ([], []);
            if (items.Count > ShopifyActions.MaxActions)
                return (null, [$"El JSON trae {items.Count} acciones y el maximo por ejecucion es {ShopifyActions.MaxActions}."]);

            var steps = new List<ShopifyPlanStep>();
            for (var i = 0; i < items.Count; i++)
            {
                var n = i + 1;
                var item = items[i];
                if (item.ValueKind != JsonValueKind.Object) { errors.Add($"Paso {n}: no es un objeto."); continue; }

                var id = TryGet(item, out var idEl, "accion", "action") && idEl.ValueKind == JsonValueKind.String ? idEl.GetString() : null;
                var action = ShopifyActions.Find(id);
                if (action is null) { errors.Add($"Paso {n}: accion desconocida '{id}'."); continue; }
                if (!allowed.Contains(action.Id, StringComparer.OrdinalIgnoreCase))
                {
                    errors.Add($"Paso {n}: la accion '{action.Id}' no esta permitida en este modulo.");
                    continue;
                }

                var parameters = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
                if (TryGet(item, out var p, "parametros", "params", "parameters"))
                {
                    if (p.ValueKind != JsonValueKind.Object) { errors.Add($"Paso {n}: \"parametros\" tiene que ser un objeto."); continue; }
                    foreach (var prop in p.EnumerateObject()) parameters[prop.Name] = prop.Value.Clone();
                }

                var step = new ShopifyPlanStep { Number = n, Action = action, Params = parameters };
                if (Validate(step, applyChanges, now) is { } error) errors.Add($"{step.Describe()}: {error}");
                else steps.Add(step);
            }

            return errors.Count > 0 ? (null, errors) : (steps, errors);
        }
    }

    /// <summary>Valida los parametros y, en las acciones de tienda, prepara sus opciones.</summary>
    private static string? Validate(ShopifyPlanStep step, bool applyChanges, DateTimeOffset now)
    {
        var a = step.Action;
        foreach (var required in a.Params.Where(p => p.Required))
            if (step.Text(required.Name) is null)
                return $"falta el parametro obligatorio '{required.Name}'.";

        if (a.Id == ShopifyActions.ArticleUpdate)
        {
            if (Shopify.ShopifyArticleTarget.Parse(step.Text("url")) is null)
                return "'url' no es una URL, handle o id de articulo.";
            string[] fields = ["titulo", "cuerpo", "extracto", "autor", "etiquetas", "seo_titulo", "seo_descripcion", "imagen_url"];
            if (fields.All(f => step.Text(f) is null))
                return "no hay ningun cambio: indica titulo, cuerpo, extracto, autor, etiquetas, SEO o imagen.";
        }
        if (a.Operation is null) return null;

        // Productos: los parametros van como JSON de entrada, que la operacion ya sabe leer.
        string? input = null;
        if (a.Operation is ShopifyStoreOperations.ProductCreate or ShopifyStoreOperations.ProductUpdate)
            input = JsonSerializer.Serialize(step.Params);

        var config = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in step.Params.Keys)
            if (ConfigKeys.TryGetValue(name, out var key) && step.Text(name) is { } value)
                config[key] = value;

        if (a.Id == ShopifyActions.Sales && step.Text("agrupar") is { } group)
            config["groupBy"] = group.ToLowerInvariant() switch { "producto" or "product" => "product", "dia" or "día" or "day" => "day", _ => group };
        if (a.Id == ShopifyActions.DiscountCreate)
        {
            var percent = step.Text("porcentaje");
            var amount = step.Text("importe");
            if (percent is not null && amount is not null) return "indica 'porcentaje' o 'importe', no los dos.";
            if (percent is null && amount is null) return "falta 'porcentaje' o 'importe'.";
            config["valueType"] = percent is not null ? "percentage" : "amount";
            config["value"] = (percent ?? amount)!;
        }
        if (applyChanges) config["applyChanges"] = "true";

        var (options, error) = ShopifyStoreConfig.FromConfig(a.Operation, k => config.GetValueOrDefault(k, ""), input, now);
        if (options is null) return ToParamNames(error ?? "parametros no validos.");
        step.StoreOptions = options;
        return null;
    }

    /// <summary>Los errores de la operacion nombran sus claves de config: se cambian por los parametros de la accion.</summary>
    private static string ToParamNames(string error)
    {
        foreach (var (param, key) in ConfigKeys)
            error = error.Replace($"'{key}'", $"'{param}'");
        return error;
    }

    private static bool TryGet(JsonElement obj, out JsonElement value, params string[] names)
    {
        foreach (var n in names)
            foreach (var p in obj.EnumerateObject())
                if (p.Name.Equals(n, StringComparison.OrdinalIgnoreCase))
                {
                    value = p.Value;
                    return true;
                }
        value = default;
        return false;
    }

    /// <summary>"true"/"si"/"1" como booleano (para la config del modulo).</summary>
    public static bool IsTrue(string? s) => s?.Trim().ToLowerInvariant() is "true" or "1" or "si" or "yes" or "on";
}
