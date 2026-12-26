# Estadisticas de Buffer

`BufferMetricsService` lee el rendimiento de lo publicado en un canal de Buffer:
los totales del periodo y el detalle por post. Es la base del futuro modulo de
estadisticas para pipelines; hoy no lo usa ninguna pantalla ni modulo.

## Como funciona

- Recibe la API key personal y el canal de Buffer, los mismos datos que guardan las
  conexiones de **Redes sociales** (`SocialConnection`).
- `GetChannelStatsAsync` acepta de 1 a 365 dias y hace las consultas
  GraphQL a `https://api.buffer.com`:
  1. `account { organizations { id } }`: usa la primera organizacion.
  2. `aggregatedPostMetrics`: totales de la ventana para el canal.
  3. `posts(status: [sent])` con `metrics`, del mas reciente al mas antiguo.
     Pagina de 50 en 50 hasta salir de la ventana, con un tope de 200 posts.
- No se guarda nada en base de datos: cada consulta va a Buffer en ese momento.

## Limitaciones de la API de Buffer

- **Solo con la API key personal** de la cuenta. Un token OAuth de una app no
  puede leer metricas.
- **No hay estadisticas de seguidores** por canal, solo metricas por post. La
  unica parecida es `follows`, que solo existe en los posts del feed de Instagram.
- **Ventana:** como mucho 365 dias, y el inicio no puede ser de hace mas de 2
  anos. En el plan Free solo se pueden consultar los ultimos 31 dias; una ventana
  mas larga devuelve error.
- **Actualizacion:** las metricas se refrescan una vez al dia. Un post nuevo
  tarda unas 24 h en tener datos y se deja de actualizar a los 30 dias de
  publicarse (20 en X, 90 en YouTube).
- **Ceros:** un 0 puede ser un cero real o un dato que la red no envia.
- **Metricas comunes:** en los totales, las metricas que no son comunes a todos
  los canales del filtro no aparecen. Como se consulta un solo canal, salen todas
  las de esa red.
- **Cuota:** cada carga cuesta de 3 a 6 peticiones, que cuentan para el limite de
  la cuenta (150 cada 15 min en el plan Free).
- La fecha de cada post es su `dueAt` (fecha programada): la API no documenta una
  fecha real de envio.

Referencia: <https://developers.buffer.com/guides/post-metrics.html>.

## Siguientes pasos posibles

- Crear el modulo que use el servicio dentro de un pipeline.
- Guardar una foto diaria de las metricas para tener historico mas alla de los
  30 dias en que Buffer las actualiza.
- Comparar periodos (por ejemplo, trimestre contra trimestre) y filtrar por
  etiquetas de Buffer.
