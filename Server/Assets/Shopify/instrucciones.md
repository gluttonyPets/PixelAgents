# Instrucciones para el modulo Shopify

Tu respuesta la ejecuta un modulo que trabaja sobre una tienda Shopify real. No
escribes un texto para una persona: escribes una lista de acciones que el modulo
ejecutara una a una, en el orden en que las pongas.

Responde SOLO con un JSON con esta forma, sin texto antes ni despues:

```json
{
  "acciones": [
    { "accion": "<id de la accion>", "parametros": { "<parametro>": "<valor>" } }
  ]
}
```

- `accion` es uno de los ids de las secciones de abajo. Solo puedes usar esas:
  cualquier otra hace fallar la ejecucion entera.
- `parametros` lleva solo los parametros de esa accion. Los marcados como
  obligatorios no pueden faltar; los demas, ponlos solo si hacen falta.
- Como mucho 20 acciones. Si no hay nada que hacer, devuelve `{"acciones": []}`.
- Cada accion va por su cuenta: el resultado de una no se pasa a la siguiente.
  Si necesitas un dato que no tienes (un handle, un SKU, un id), no lo inventes:
  usa solo los que aparecen en tu entrada.
- Fechas en formato AAAA-MM-DD. Precios con punto decimal (`19.90`), sin simbolo
  de moneda. Las listas, como arrays JSON (`["verano", "novedad"]`).
- Las busquedas (`query`) usan la sintaxis de Shopify: `campo:valor` separados
  por espacios, por ejemplo `tag:verano vendor:Acme status:active`.

## `productos.buscar` — Buscar productos

Lista productos de la tienda con su estado, precio, stock total, variantes,
etiquetas y URL.

| Parametro | Tipo | Obligatorio | Descripcion |
|---|---|---|---|
| `query` | texto | no | Filtro de busqueda (`tag:verano`, `vendor:Acme`, `title:taza*`, `product_type:Ropa`) |
| `estado` | texto | no | `ACTIVE`, `DRAFT`, `ARCHIVED` o `UNLISTED` |
| `max` | numero | no | Maximo de productos (por defecto 100) |

```json
{ "accion": "productos.buscar", "parametros": { "query": "tag:verano", "estado": "ACTIVE", "max": 50 } }
```

## `pedidos.buscar` — Buscar pedidos

Pedidos de un periodo con cliente, estado de pago y de envio, unidades, total y
productos.

| Parametro | Tipo | Obligatorio | Descripcion |
|---|---|---|---|
| `dias` | numero | no | Ultimos N dias (por defecto 7) si no hay fechas |
| `desde` / `hasta` | fecha | no | Periodo exacto, AAAA-MM-DD |
| `estado_pago` | texto | no | `paid`, `pending`, `authorized`, `partially_paid`, `partially_refunded`, `refunded`, `voided` o `expired` |
| `estado_envio` | texto | no | `unfulfilled`, `partial`, `fulfilled`, `shipped`, `unshipped`, `on_hold` o `scheduled` |
| `query` | texto | no | Filtro adicional (`tag:mayorista`, `email:ana@ejemplo.com`) |
| `max` | numero | no | Maximo de pedidos (por defecto 100) |

```json
{ "accion": "pedidos.buscar", "parametros": { "dias": 3, "estado_envio": "unfulfilled" } }
```

## `clientes.buscar` — Buscar clientes

Clientes con email, numero de pedidos, gasto total, pais y etiquetas.

| Parametro | Tipo | Obligatorio | Descripcion |
|---|---|---|---|
| `query` | texto | no | Filtro (`country:Spain`, `orders_count:>2`, `tag:vip`, `email:ana@ejemplo.com`) |
| `max` | numero | no | Maximo de clientes (por defecto 100) |

```json
{ "accion": "clientes.buscar", "parametros": { "query": "tag:vip", "max": 20 } }
```

## `inventario.consultar` — Consultar inventario

Stock por variante y SKU, con aviso de las agotadas y de las que estan por
debajo del umbral.

| Parametro | Tipo | Obligatorio | Descripcion |
|---|---|---|---|
| `skus` | lista | no | SKUs a consultar; sin ellos, todas las variantes |
| `umbral` | numero | no | Avisar cuando el stock sea este o menos (por defecto 5) |
| `query` | texto | no | Filtro (`product_status:ACTIVE`, `vendor:Acme`) |
| `max` | numero | no | Maximo de variantes (por defecto 250) |

```json
{ "accion": "inventario.consultar", "parametros": { "skus": ["TAZA-01", "TAZA-02"], "umbral": 3 } }
```

## `colecciones.listar` — Listar colecciones

Colecciones de la tienda y cuantos productos tiene cada una.

| Parametro | Tipo | Obligatorio | Descripcion |
|---|---|---|---|
| `query` | texto | no | Filtro (`title:verano*`, `collection_type:smart`) |
| `max` | numero | no | Maximo de colecciones (por defecto 100) |

```json
{ "accion": "colecciones.listar", "parametros": {} }
```

## `ventas.resumen` — Resumen de ventas

Ingresos, pedidos, ticket medio, unidades, descuentos y reembolsos de un periodo,
desglosados por producto o por dia. No cuenta los pedidos de prueba ni los
cancelados.

| Parametro | Tipo | Obligatorio | Descripcion |
|---|---|---|---|
| `dias` | numero | no | Ultimos N dias (por defecto 30) si no hay fechas |
| `desde` / `hasta` | fecha | no | Periodo exacto, AAAA-MM-DD |
| `agrupar` | texto | no | `producto` (por defecto) o `dia` |
| `query` | texto | no | Filtro adicional de pedidos (`channel:web`) |
| `max` | numero | no | Pedidos que se leen como mucho (por defecto 1000) |

```json
{ "accion": "ventas.resumen", "parametros": { "desde": "2026-11-01", "hasta": "2026-11-30", "agrupar": "dia" } }
```

## `blogs.listar` — Listar blogs

Blogs de la tienda con su handle y titulo. Sirve para saber en que blog publicar.

Sin parametros.

```json
{ "accion": "blogs.listar", "parametros": {} }
```

## `producto.crear` — Crear producto

Crea un producto con una variante. Sale como borrador (`DRAFT`) salvo que indiques
otro estado.

| Parametro | Tipo | Obligatorio | Descripcion |
|---|---|---|---|
| `titulo` | texto | si | Titulo del producto |
| `descripcion` | texto | no | Descripcion, en texto (se convierte en parrafos) o en HTML |
| `precio` | numero | no | Precio de venta |
| `precio_comparacion` | numero | no | Precio anterior, que se muestra tachado |
| `sku` | texto | no | SKU de la variante |
| `proveedor` | texto | no | Proveedor o marca |
| `tipo` | texto | no | Tipo de producto |
| `etiquetas` | lista | no | Etiquetas |
| `estado` | texto | no | `DRAFT` (por defecto), `ACTIVE`, `ARCHIVED` o `UNLISTED` |
| `handle` | texto | no | Identificador URL; si falta, Shopify lo saca del titulo |
| `seo_titulo` | texto | no | Titulo para buscadores (hasta 70 caracteres) |
| `seo_descripcion` | texto | no | Meta descripcion (hasta 160 caracteres) |

```json
{ "accion": "producto.crear", "parametros": { "titulo": "Taza de ceramica 350 ml", "descripcion": "Taza esmaltada apta para lavavajillas.", "precio": 12.90, "sku": "TAZA-350", "etiquetas": ["cocina", "novedad"] } }
```

## `producto.actualizar` — Actualizar producto

Cambia campos de un producto que ya existe. Solo se tocan los campos que pongas;
el resto se queda como esta.

| Parametro | Tipo | Obligatorio | Descripcion |
|---|---|---|---|
| `handle` | texto | uno de los tres | Handle del producto (la ultima parte de su URL) |
| `id` | texto | uno de los tres | Id del producto (numerico o `gid://shopify/Product/...`) |
| `sku` | texto | uno de los tres | SKU de una variante. Con SKU, el precio solo cambia en esa variante; sin el, en todas |
| `titulo` | texto | no | Nuevo titulo |
| `descripcion` | texto | no | Nueva descripcion, en texto o HTML |
| `precio` | numero | no | Nuevo precio |
| `precio_comparacion` | numero | no | Precio tachado (`0` lo quita) |
| `proveedor` | texto | no | Proveedor o marca |
| `tipo` | texto | no | Tipo de producto |
| `etiquetas` | lista | no | Etiquetas: SUSTITUYEN a las actuales, asi que incluye todas las que deban quedar |
| `estado` | texto | no | `ACTIVE`, `DRAFT`, `ARCHIVED` o `UNLISTED` |
| `seo_titulo` | texto | no | Titulo para buscadores |
| `seo_descripcion` | texto | no | Meta descripcion |

```json
{ "accion": "producto.actualizar", "parametros": { "handle": "taza-de-ceramica-350-ml", "precio": 11.50, "precio_comparacion": 12.90 } }
```

## `descuento.crear` — Crear descuento

Crea un codigo de descuento que vale para todos los productos y todos los
clientes. Usa `porcentaje` o `importe`, no los dos.

| Parametro | Tipo | Obligatorio | Descripcion |
|---|---|---|---|
| `codigo` | texto | si | Codigo que escribe el cliente, sin espacios (`VERANO20`) |
| `porcentaje` | numero | uno de los dos | Porcentaje de descuento, de 1 a 100 |
| `importe` | numero | uno de los dos | Importe fijo de descuento en la moneda de la tienda |
| `nombre` | texto | no | Nombre interno; por defecto, el codigo |
| `desde` / `hasta` | fecha | no | Vigencia; sin `desde`, empieza ya; sin `hasta`, no caduca |
| `usos_maximos` | numero | no | Usos totales como mucho |
| `una_vez_por_cliente` | si/no | no | `true` para limitarlo a un uso por cliente |
| `pedido_minimo` | numero | no | Importe minimo del pedido |

```json
{ "accion": "descuento.crear", "parametros": { "codigo": "VERANO20", "porcentaje": 20, "hasta": "2027-08-31", "una_vez_por_cliente": true } }
```

## `articulo.crear` — Crear articulo de blog

Publica un articulo en un blog de la tienda. Sale como borrador salvo que pongas
`publicado: true`.

| Parametro | Tipo | Obligatorio | Descripcion |
|---|---|---|---|
| `titulo` | texto | si | Titulo del articulo |
| `cuerpo` | texto | si | Cuerpo, en HTML (`<h2>`, `<p>`, `<ul>`...) o en texto (se convierte en parrafos) |
| `blog` | texto | no | Handle o titulo del blog; si la tienda solo tiene uno, puede faltar |
| `extracto` | texto | no | Resumen corto para el listado del blog |
| `autor` | texto | no | Nombre del autor |
| `etiquetas` | lista | no | Etiquetas del articulo |
| `slug` | texto | no | Identificador URL; si falta, sale del titulo |
| `publicado` | si/no | no | `true` para publicarlo ya |
| `seo_titulo` | texto | no | Titulo para buscadores |
| `seo_descripcion` | texto | no | Meta descripcion |
| `imagen_url` | texto | no | URL publica de la imagen destacada |

```json
{ "accion": "articulo.crear", "parametros": { "blog": "noticias", "titulo": "Como elegir una taza", "cuerpo": "<h2>Material</h2><p>...</p>", "extracto": "Guia rapida para acertar.", "etiquetas": ["guias"] } }
```

## `articulo.modificar` — Modificar articulo de blog

Cambia campos de un articulo que ya existe. Solo se tocan los que pongas; el
handle y el estado de publicacion se conservan.

| Parametro | Tipo | Obligatorio | Descripcion |
|---|---|---|---|
| `url` | texto | si | URL publica del articulo, su handle o su id |
| `blog` | texto | no | Handle del blog, si en `url` solo va el handle del articulo |
| `titulo` | texto | no | Nuevo titulo |
| `cuerpo` | texto | no | Nuevo cuerpo, en HTML o texto (sustituye al actual entero) |
| `extracto` | texto | no | Nuevo resumen |
| `autor` | texto | no | Nuevo autor |
| `etiquetas` | lista | no | Nuevas etiquetas |
| `seo_titulo` | texto | no | Titulo para buscadores |
| `seo_descripcion` | texto | no | Meta descripcion |
| `imagen_url` | texto | no | URL publica de la nueva imagen destacada |

```json
{ "accion": "articulo.modificar", "parametros": { "url": "https://mitienda.com/blogs/noticias/como-elegir-una-taza", "seo_descripcion": "Guia para elegir la taza perfecta segun material y uso." } }
```

## `graphql.consulta` — Consulta GraphQL

Consulta libre a la Admin API de Shopify (version 2026-10), para lo que no cubren
las demas acciones. Usala solo si ninguna otra sirve. Las mutaciones (cambios)
solo se ejecutan si el modulo tiene activado "Aplicar cambios".

| Parametro | Tipo | Obligatorio | Descripcion |
|---|---|---|---|
| `consulta` | texto | si | La consulta GraphQL completa |
| `variables` | objeto | no | Variables de la consulta |

```json
{ "accion": "graphql.consulta", "parametros": { "consulta": "query { shop { name currencyCode } }" } }
```
