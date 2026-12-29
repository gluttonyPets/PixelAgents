# Estadísticas de Buffer

El módulo de sistema **Estadísticas** (`SocialStats`) lee de Buffer cómo ha rendido lo publicado
en los últimos 30 días y lo emite por `output_text` como tabla markdown, para que lo use un
módulo de Texto. No necesita entradas.

## Uso

- Se añade desde "+ Módulo > Búsqueda y Análisis". No tiene ajustes propios: lee las **cuentas
  asignadas en Ajustes del pipeline > Redes sociales**.
- Caso típico: en el pipeline que hace de [motor de temáticas](MOTOR_TEMATICAS.md), asignar en
  sus ajustes la misma cuenta que usa el pipeline al que alimenta y conectar el módulo al de
  Texto que propone los temas.
- Si falla una de las cuentas, el informe sale con las demás y queda un aviso en el log. Solo
  falla el módulo si no se pudo leer ninguna.

## Qué emite

Por cuenta, los totales y una fila por publicación, de la más vista a la menos vista:

- Fecha, texto y las métricas que dé esa red (visualizaciones, alcance, interacción...).
- **Tema**: el de la ejecución que la publicó. Se casa por el `bufferPostId` que guarda el módulo
  Publicar; lo publicado fuera de PixelAgents sale sin tema.
- **% medio visto** (TikTok y Reels): tiempo medio visto entre duración del vídeo. Pasa de 100 si
  se ve en bucle. No dice en qué segundo se va la gente: Buffer no lo da.

## Cómo funciona

- `SocialStatsModuleHandler` resuelve cuentas y temas, `BufferMetricsService` consulta y
  `SocialStatsReport` da formato. No se guarda nada: solo se llama a Buffer al ejecutar.
- Cada cuenta cuesta de 3 a 6 peticiones: organización, `aggregatedPostMetrics` y
  `posts(status: [sent])` paginado de 50 en 50 (tope de 200 posts).

## Limitaciones de la API de Buffer

- **Solo con la API key personal** de la cuenta, y con el permiso `insights:read`. Una clave que
  publica bien puede no tenerlo: Buffer no añade permisos a las claves ya creadas, hay que crear
  otra. Un token OAuth de una app no puede leer métricas.
- **No hay estadísticas de seguidores** por canal, solo `follows` en posts del feed de Instagram.
- **Ventana:** en el plan Free, los últimos 31 días; en los de pago, 365 días por consulta.
- **Actualización:** una vez al día. Un post nuevo tarda unas 24 h en tener datos y se deja de
  actualizar a los 30 días de publicarse (20 en X, 90 en YouTube).
- **Ceros:** un 0 puede ser un cero real o un dato que la red no envía.
- **Cuota:** 150 peticiones cada 15 min en el plan Free, compartidas por todas las API keys.

Referencia: <https://developers.buffer.com/guides/post-metrics.html>.
