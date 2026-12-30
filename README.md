# PixelAgents

Guia tecnica de onboarding del proyecto en su estado actual.

PixelAgents es una aplicacion web para construir, ejecutar y revisar pipelines
visuales de agentes IA. El usuario configura proveedores, crea modulos
reutilizables, los conecta en un editor de grafo y ejecuta proyectos que pueden
generar texto, imagen, video, audio, disenos, publicaciones sociales e
interacciones humanas mediante Telegram o WhatsApp.

La solucion esta hecha con .NET 8:

- `Client`: cliente Blazor WebAssembly.
- `Server`: API ASP.NET Core Minimal API, SignalR, EF Core y servicios de
  ejecucion.
- `Data`: proyecto .NET vacio en el estado actual.
- `docs`: documentacion historica de migracion del executor de pipelines.

Las carpetas `bin`, `obj`, `.git`, `Server/GeneratedMedia` y `Server/storage`
no forman parte del codigo fuente funcional. `GeneratedMedia` y `storage` son
artefactos de ejecucion y datos subidos/generados.

## Producto

El flujo principal es:

1. El usuario se registra o inicia sesion.
2. La aplicacion crea una cuenta y una base de datos tenant para ese usuario.
3. El usuario guarda API keys para proveedores externos.
4. El usuario crea modulos IA o modulos de sistema.
5. El usuario crea pipelines y conecta modulos en un canvas visual; puede
   agruparlos en proyectos para organizarlos.
6. El servidor ejecuta el grafo con `GraphPipelineExecutor`.
7. Los logs, progreso y estados llegan al cliente en tiempo real por SignalR.
8. Los archivos producidos quedan asociados a ejecuciones y pueden descargarse.

Entidades funcionales principales:

- `Account` y `ApplicationUser`: identidad, cuenta y tenancy.
- `ApiKey`: credenciales por proveedor, guardadas por tenant.
- `AiModule`: definicion reutilizable de un modulo.
- `ProjectGroup`: proyecto de alto nivel; agrupa pipelines de forma puramente
  organizativa (titulo y descripcion, sin efecto en la ejecucion).
- `Project`: pipeline editable; pertenece como mucho a un `ProjectGroup`.
  Borrarlo es un borrado logico (`DeletedAt`): pasa a la papelera y se conserva
  entero hasta que el usuario lo restaure o lo elimine definitivamente.
- `ProjectModule`: instancia de un `AiModule` dentro de un proyecto.
- `ModuleConnection`: arista entre puertos del grafo.
- `ProjectExecution`: ejecucion de un proyecto.
- `StepExecution`: ejecucion de un modulo dentro de una ejecucion.
- `ExecutionFile`: archivo producido o asociado a un paso.
- `ExecutionLog`: logs persistidos y emitidos por SignalR.
- `ProjectSchedule`: ejecuciones programadas con Cronos.
- `Agent`, `AgentSkill`, `AgentSkillRun`, `AgentMessage` y `AgentChange`: agentes que
  usan pipelines como skills, se despiertan por cron, hablan por Telegram y proponen
  cambios de programacion, cola y ajustes (ver `docs/AGENTES.md`).
- `Rule`: reglas obligatorias inyectadas en ejecuciones.
- `TelegramCorrelation` y `WhatsAppCorrelation`: correlacion de respuestas
  externas para reanudar interacciones pausadas.

## Arquitectura

```text
Browser
  |
  | Blazor WebAssembly
  v
Client/
  |
  | HTTP + cookie auth + SignalR
  v
Server/ ASP.NET Core Minimal API
  |-- Identity + CoreDbContext
  |-- TenantDbContextFactory + UserDbContext
  |-- GraphPipelineExecutor
  |-- AI providers and module handlers
  |-- SignalR ExecutionHub
  |-- hosted services: Telegram polling, Scheduler, Triggers and Agents
  v
PostgreSQL

Docker runtime:
nginx sirve Blazor, proxy /api, /hubs y /swagger hacia el server .NET.
```

### Cliente

`Client` es un proyecto Blazor WebAssembly (`Microsoft.NET.Sdk.BlazorWebAssembly`).
Su `Program.cs` configura:

- componente raiz `App`.
- `HeadOutlet`.
- `HttpClient` con `ApiBaseUrl` desde `wwwroot/appsettings*.json`.
- `ApiClient` para acceso HTTP.
- `AuthStateService` para estado de sesion.

Layout de la app (`MainLayout` + `NavMenu`): barra lateral fija en escritorio.
Por debajo de 768px pasa a cajon que se abre desde una cabecera superior y se
cierra al navegar; los ajustes de pantallas pequenas (cabeceras apiladas,
tablas con desplazamiento horizontal, lienzo del pipeline con el inspector
debajo y modales como hoja inferior) estan agrupados al final de
`wwwroot/css/app.css`.

Rutas actuales:

- `/`: portada comercial publica (`Pages/Landing.razor`, layout
  `LandingLayout` sin barra lateral): hero, funcionalidades, casos de uso,
  precios y FAQ. El acceso y el registro abren `LoginPopup`. Con sesion iniciada
  redirige a `/configuracion/apikeys`; al cerrar sesion se vuelve aqui. Los
  precios mostrados son orientativos y se editan en el propio componente.
- `/modules`: catalogo y configuracion de modulos, agrupados por tipo, con
  resumen (incluidos los que no tienen API key), buscador y filtro por proveedor.
  El alta es un asistente en cuatro pasos: proveedor (tarjetas con logotipo),
  tipo (texto, imagen y video en grande; el resto debajo), modelo (tarjetas con
  estadisticas de economia, contexto y versatilidad sacadas de
  `/api/models/pricing` y del catalogo; en video, con un simulador de coste a la
  derecha segun resolucion, duracion, audio y clips) y resumen con nombre,
  descripcion, API key y configuracion.
  "Configurar" abre el editor del modulo, que permite cambiar lo mismo que el
  alta: General (nombre, descripcion, API key), Modelo (proveedor, tipo y modelo
  con las mismas tarjetas; el tipo solo si el modulo no se usa en ningun
  pipeline) y Configuracion (el mismo formulario que al crear); avisa de en
  cuantos pipelines se usa y lo guarda todo de una vez.
- `/biblioteca`: archivos subidos a modulos, en cuadricula (con miniatura de
  las imagenes) o en lista, con resumen, buscador y filtro por tipo.
- `/agentes` y `/agentes/{AgentId:guid}`: agentes. Cada uno tiene indicaciones (rol,
  tareas, responsabilidades) y skills, que son pipelines con un maximo de usos al dia y
  una descripcion generada por un modelo barato. Tambien tiene un bot de Telegram propio
  y un cron para despertarse a trabajar. Puede proponer cambios en la programacion, la
  cola de planificaciones y los ajustes de sus skills, que siempre se confirman; la
  estructura del pipeline no la toca. Ver `docs/AGENTES.md`.
- `/projects`: listado de proyectos y pipelines. Cada proyecto es una agrupacion
  plegable (titulo, descripcion y sus pipelines dentro) a la que se pueden anadir
  pipelines nuevos o ya existentes; los que no pertenecen a ninguno se listan al
  final en "Sin proyecto" y "Pipelines de prueba". Dentro de cada seccion, los
  pipelines fijados se muestran primero. La cabecera resume el total de
  proyectos, pipelines, triggers y actividad reciente, y hay buscador y filtros
  (todos, fijados, trigger, prueba) que se aplican en cliente.
- `/projects/{ProjectId:guid}`: detalle, editor visual, ejecuciones e
  integraciones del pipeline.
- `/papelera`: pipelines borrados. Se pueden restaurar o eliminar
  definitivamente; no caducan solos.
- `/configuracion/{seccion?}`: ajustes del tenant en una sola pagina, con una
  navegacion lateral por seccion: `apikeys` (claves de proveedor), `redes-sociales`,
  `mensajeria`, `shopify`, `reglas` (reglas obligatorias, con sub-pestanas
  "Mis reglas" y "Constantes") y `agentes` (modelo de las descripciones de skills y
  modelo por defecto de los agentes). Cada seccion es un componente de
  `Client/Components/Settings/` y solo se monta la activa.

Componentes clave:

- `Client/Components/Pipeline/PipelineCanvas.razor`: editor visual del grafo,
  inspector de nodos, configuraciones y logs.
- `Client/Components/Pipeline/PipelineNode.razor`: render de un nodo y sus
  puertos.
- `Client/Models/PipelineGraphModels.cs`: tipos de puertos, compatibilidad,
  registro de puertos por tipo de modulo, iconos y colores.
- `Client/Models/Dtos.cs`: contratos usados por el cliente para hablar con la
  API.
- `Client/Services/ApiClient.cs`: wrapper de endpoints.

### Servidor

`Server` es un proyecto ASP.NET Core Web (`Microsoft.NET.Sdk.Web`) con Minimal
API en `Server/Program.cs`. En el estado actual ese archivo concentra:

- configuracion de Kestrel y limite de uploads de 512 MB.
- EF Core con PostgreSQL.
- ASP.NET Core Identity.
- autenticacion por cookie.
- CORS para el cliente Blazor.
- registro de proveedores IA, handlers, executor y servicios externos.
- Swagger.
- migraciones ligeras con SQL manual para algunas tablas existentes.
- endpoints HTTP.
- hub SignalR `/hubs/execution`.

Servicios registrados relevantes:

- `IAccountService -> AccountService`.
- `ITenantDbContextFactory -> TenantDbContextFactory`.
- `IAiProvider` para OpenAI, Anthropic, Leonardo, Gemini, Grok y ElevenLabs.
- `IAiProviderRegistry -> AiProviderRegistry`.
- `IModuleHandler` para cada tipo de modulo soportado.
- `IPipelineExecutor -> GraphPipelineExecutor`.
- `ExecutionCancellationService`.
- `IExecutionLogger -> SignalRExecutionLogger`.
- hosted services `TelegramPollingService`, `SchedulerBackgroundService`,
  `TriggerBackgroundService` y `AgentSchedulerBackgroundService`.
- agentes: `AgentRuntime`, `SkillDescriptionService`, `AgentBotDirectory` y
  `AgentTelegramRouter` (`Server/Services/Agents/`); sus endpoints estan en
  `Server/Endpoints/AgentEndpoints.cs`.

### Base De Datos

El servidor usa dos contextos EF Core:

- `CoreDbContext`: base global. Hereda de `IdentityDbContext<ApplicationUser>`.
  Contiene usuarios, roles, `Accounts`, `WhatsAppCorrelations` y
  `TelegramCorrelations`.
- `UserDbContext`: base por tenant. Contiene claves, modulos, proyectos,
  variables de proyecto, conexiones, ejecuciones, logs, archivos, schedules,
  salidas de orquestador y reglas.

El tenancy se resuelve desde el usuario autenticado. Durante el registro,
`AccountService` crea una cuenta y una base tenant. Luego los endpoints usan
`ResolveTenantDb` para abrir el `UserDbContext` correcto a partir del claim
`db_name`.

No hay migraciones EF formales en el estado actual. La aplicacion usa
`EnsureCreated` y algunos `ExecuteSqlRaw` de compatibilidad en `Program.cs`.

## Ejecucion Local

Requisitos:

- .NET SDK 8.
- PostgreSQL accesible.
- PowerShell o shell equivalente.
- Opcional: Docker y Docker Compose.

La solucion principal esta en `Server/Server.sln` e incluye `Server` y
`Client`.

### Opcion 1: PostgreSQL local en el puerto 5432

El `Server/appsettings.json` de desarrollo espera:

```json
{
  "ConnectionStrings": {
    "Core": "Host=localhost;Port=5432;Database=pixelagents_core;Username=postgres;Password=postgres",
    "TenantTemplate": "Host=localhost;Port=5432;Database={db};Username=postgres;Password=postgres"
  }
}
```

Con esa configuracion:

```powershell
dotnet restore .\Server\Server.sln
dotnet build .\Server\Server.sln
dotnet run --project .\Server\Server.csproj
```

En otra terminal:

```powershell
dotnet run --project .\Client\Client.csproj
```

El servidor escucha en `http://localhost:5000`. El cliente de desarrollo lee
`Client/wwwroot/appsettings.json`, donde `ApiBaseUrl` apunta a ese puerto.

### Opcion 2: PostgreSQL desde Docker Compose

`docker-compose.yml` expone PostgreSQL en `127.0.0.1:${PG_PORT:-5433}`. Si solo
levantas Postgres con Compose y ejecutas el servidor fuera de Docker, debes
sobrescribir las cadenas de conexion porque el appsettings local usa 5432.

```powershell
docker compose up -d postgres

$env:ConnectionStrings__Core = "Host=localhost;Port=5433;Database=pixelagents_core;Username=postgres;Password=changeme_secure_password"
$env:ConnectionStrings__TenantTemplate = "Host=localhost;Port=5433;Database={db};Username=postgres;Password=changeme_secure_password"

dotnet run --project .\Server\Server.csproj
```

Despues ejecuta el cliente:

```powershell
dotnet run --project .\Client\Client.csproj
```

### Configuracion local frecuente

#### Archivo .env

Para producción con Docker Compose, se recomienda usar un archivo `.env` en la
raíz del proyecto. Copia `.env.example` a `.env` y configura las variables:

```bash
cp .env.example .env
```

Variables y claves relevantes:

- `PUBLIC_IP`: **CRÍTICO** - IP pública o dominio del servidor. Necesario para
  que Buffer y otros servicios externos puedan acceder a archivos generados.
  Obtén tu IP con `curl ifconfig.me`.
- `APP_PORT`: puerto de la aplicación en el host (por defecto 8080).
- `POSTGRES_PASSWORD`: contraseña de PostgreSQL.
- `ConnectionStrings__Core`: base global.
- `ConnectionStrings__TenantTemplate`: plantilla para bases tenant; debe incluir
  `{db}`.
- `AllowedOrigin`: origen permitido por CORS en produccion.
- `BaseUrl`: URL pública completa (ej: `http://123.45.67.89:8080`). Se construye
  automáticamente desde `PUBLIC_IP` y `APP_PORT`. **Esencial para publicación
  en redes sociales con Buffer**.
- `Telegram:WebhookBaseUrl`: URL publica para webhooks de Telegram.
- `WhatsApp:WebhookVerifyToken`: token de verificacion para webhook de WhatsApp.

Las API keys de proveedores no se configuran como variables globales en el flujo
normal. Se guardan en Configuracion (`/configuracion/apikeys`) y se asocian a
modulos.

## Despliegue Con Docker

El despliegue incluido usa tres servicios:

- `postgres`: PostgreSQL 16 Alpine.
- `pixelagents`: imagen construida desde este repo.
- `dozzle`: visor web de logs de contenedores.

Comando basico:

```powershell
docker compose up -d --build
```

Variables de entorno soportadas por `docker-compose.yml`:

- `POSTGRES_PASSWORD`: password de PostgreSQL.
- `PG_PORT`: puerto local de PostgreSQL, por defecto `5433`.
- `APP_PORT`: puerto local de la aplicacion, por defecto `8080`.
- `PUBLIC_IP`: usado para construir `AllowedOrigin`.
- `DOZZLE_PORT`: puerto local de Dozzle, por defecto `9999`.
- `DOZZLE_USERNAME`, `DOZZLE_PASSWORD`, `DOZZLE_KEY`: credenciales de Dozzle.
- `GIT_COMMIT`: commit inyectado en el build y tambien en el entorno del
  contenedor.
- `BUILD_DATE`: instante del build en UTC e ISO-8601
  (`2026-09-21T14:32:05Z`). Si no se indica, el `Dockerfile` lo genera.

`Dockerfile` tiene tres etapas:

1. `build-server`: restaura y publica `Server/Server.csproj`.
2. `build-client`: restaura y publica `Client/Client.csproj`.
3. `runtime`: usa `mcr.microsoft.com/dotnet/aspnet:8.0`, instala nginx, ffmpeg y
   tzdata, copia servidor y cliente, escribe `build-info.json` y arranca con
   `entrypoint.sh`.

Server y Client se compilan de uno en uno aunque BuildKit lance las etapas en
paralelo: sus `RUN` comparten un cache mount con `sharing=locked`, que hace de
cerrojo. Medido con 2 CPU, el pico de RAM del build baja de unos 1,8 GB a 0,8 GB.
Los comentarios del `Dockerfile` explican el resto de decisiones de cache.

`build-info.json` se escribe en la ultima capa de la imagen, no junto al
`dotnet publish`: esa capa se cachea y el pie de la aplicacion acababa mostrando
el commit y la hora de un build anterior.

En runtime:

- nginx escucha en el puerto 80.
- Blazor se sirve desde `/var/www/html`.
- la API .NET corre en `http://0.0.0.0:5000`.
- nginx proxya `/api/`, `/hubs/` y `/swagger` al server .NET.
- el volumen `media` persiste `/app/GeneratedMedia`.

`deploy.sh` hace:

```bash
git pull origin "${DEPLOY_BRANCH:-main}"
export GIT_COMMIT=$(git rev-parse --short=7 HEAD)
export BUILD_DATE=$(date -u '+%Y-%m-%dT%H:%M:%SZ')
docker image prune -f && docker builder prune -af --filter until=336h   # antes y despues
docker compose build --pull
docker compose up -d
```

El script mantiene un lock (`/run/lock/pixelagents-deploy-sh.lock`): solo hay un
despliegue a la vez en la maquina. Un segundo espera su turno y un tercero del
mismo checkout sale sin hacer nada, porque el que espera ya traera lo ultimo.

La cache de build se conserva entre despliegues. La limpieza solo borra imagenes
huerfanas y la cache que lleva 14 dias sin usarse (toda, si quedan menos de 5 GB
libres), nunca volumenes (`pgdata` y `media` guardan la base de datos y los
archivos generados). Se ajusta por entorno o en `.env`:

- `DEPLOY_NO_CACHE=1`: reconstruye todo desde cero.
- `DEPLOY_MIN_DISCO_GB`: disco libre por debajo del cual se borra toda la cache (`5`).
- `DEPLOY_LOCK_TIMEOUT`: segundos que espera a otro despliegue (`1800`).

El commit del sello lo resuelve el propio `Dockerfile` leyendo `.git/HEAD` y
`refs/` del contexto de build, asi que describe el arbol de fuentes que se acaba
de compilar aunque nadie exporte `GIT_COMMIT`. `GIT_COMMIT` queda de reserva.

Ojo: **el sello solo cambia al reconstruir la imagen**. El auto-deploy
(`tools/deploy_develop.sh`) actualiza el checkout y reinicia el worker y el
servidor de logs, pero no reconstruye el contenedor de la aplicacion: hasta que
no se ejecuta `deploy.sh`, sigue corriendo la imagen anterior. Si el pie muestra
un commit que no corresponde, empieza por ahi: `./tools/diagnostico_sello.sh`.

El `deploy.sh` marca el sello como `-local` si el checkout del servidor arrastra
commits que no estan en el remoto, y como `-sucio` si hay cambios sin commitear.
Tampoco conviene poner `GIT_COMMIT` ni `BUILD_DATE` en `.env`: `docker compose`
lo lee por su cuenta y esos valores acabarian en el contenedor.

El endpoint `/api/build-info` devuelve el commit acortado a 7 caracteres y la
fecha del build ya convertida a horario de Madrid. Los datos salen de las
variables de entorno `GIT_COMMIT` y `BUILD_DATE` y, si no vienen, de
`build-info.json`. Al llegar tambien por entorno, un `docker compose up -d`
refresca el sello sin reconstruir la imagen.

## Pipeline De IA

El pipeline actual se ejecuta como grafo de dependencias. El executor activo es
`GraphPipelineExecutor`, registrado como implementacion de `IPipelineExecutor`.
El executor legacy `PipelineExecutor` fue retirado del arbol de codigo; la ruta
activa es el grafo.

Conceptos:

- Un `Project` contiene `ProjectModules`.
- Cada `ProjectModule` instancia un `AiModule`.
- `ModuleConnection` conecta un puerto de salida con un puerto de entrada.
- `ModulePortRegistry` define los puertos visibles del cliente.
- `ExecutionGraph` construye el grafo runtime.
- `ModuleNode` representa estado, entradas, salidas y output de cada nodo.
- `PortDataResolver` transforma `StepOutput` en datos por puerto.
- `PausedGraphState` serializa estado para pausa/reanudacion.
- `ExecutionVariables` resuelve las variables del pipeline (`tematica`,
  `keyword`...): sustituye `{{clave}}` en el prompt inicial y en la config de
  cada modulo, e inyecta los valores como bloque en el system prompt de todas
  las llamadas a IA.
- Cada tipo de modulo se ejecuta mediante un `IModuleHandler`.

Estados de nodo:

- `Pending`.
- `Ready`.
- `Running`.
- `Completed`.
- `Failed`.
- `Paused`.
- `Skipped`.

El flujo general de ejecucion:

1. El executor carga proyecto, modulos activos y conexiones.
2. Valida que exista exactamente un modulo `Start`; ese modulo es el unico
   punto de entrada.
3. Crea un `ProjectExecution` y un workspace bajo `GeneratedMedia`, y fija en el
   las variables con las que corre (`VariablesJson`), para que reintentos y
   reanudaciones usen los mismos valores.
4. Construye `ExecutionGraph`.
5. Marca el modulo `Start` como `Ready` y lanza cualquier nodo en ese estado.
6. Cuando un handler termina, persiste `StepExecution`, archivos y logs.
7. `CompleteNodeAndPrepareDownstream` propaga outputs a puertos downstream y
   solo marca como `Ready` los modulos cuyos inputs estan satisfechos.
8. Continua el bucle de nodos `Ready` hasta completar, fallar, cancelar o
   pausar.

`GraphPipelineExecutor` tambien implementa:

- reintentos por modulo: `RetryFromModuleAsync`.
- reanudacion de interacciones: `ResumeFromInteractionAsync`.
- aprobacion/rechazo de orquestador: `ResumeFromOrchestratorAsync`.
- aprobacion/rechazo de checkpoint: `ResumeFromCheckpointAsync`.
- aborto de interaccion: `AbortFromInteractionAsync`.
- cola de interacciones: `SendNextQueuedInteractionAsync` y
  `CancelQueuedInteractionsAsync`.

### Modulos Soportados

Handlers actuales:

- `Start`: emite el prompt de entrada del usuario. En un pipeline de tipo Trigger
  se llama "Trigger" y emite ademas los archivos que trae el evento.
- `StaticText`: emite texto fijo configurado.
- `FileUpload`: expone archivos adjuntos como recurso de pipeline.
- `FileDirectory`: publica un directorio de ficheros en carpetas y subcarpetas y
  emite su indice (descripcion y URL de descarga de cada fichero), no los
  ficheros en si. Las carpetas y las subidas se gestionan desde el explorador
  del nodo, disponible tanto en el inspector como en "Editar nodo"
  (ver `docs/architecture.md`).
- `Text`: generacion de texto mediante proveedor IA.
- `Image`: generacion o edicion de imagenes.
- `Video`: anima imagenes (imagen -> video). Genera un clip por imagen de
  entrada, con las llamadas en paralelo (ver `docs/architecture.md`).
- `VideoAssembly`: une varios clips en un unico MP4 con ffmpeg; si llega la voz
  en off es la pista y el video se ajusta a su duracion.
- `Audio`: texto a voz (OpenAI). Con el texto repartido en tomas genera un
  audio por toma (ver `docs/architecture.md`).
- `Transcription`: audio a texto (OpenAI), con marcas de tiempo opcionales.
- `Subtitles`: subtitulos palabra a palabra sobre un video, estilo TikTok
  (ElevenLabs da los tiempos de cada palabra y ffmpeg los pinta; tambien sale
  un `.srt`). Ver `docs/architecture.md`.
- `Embeddings`: generacion de embeddings.
- `Orchestrator`: planificacion y salidas multiples. En modo loop el numero de
  partes sale de la duracion de un audio/video de entrada, y un rectangulo de
  fondo propio marca los modulos que se ejecutan una vez por parte (ver
  `docs/architecture.md`, "Orquestador loop").
- `Coordinator`: agregacion de multiples entradas y llamada IA.
- `Scene`: construccion de JSON de escena.
- `Checkpoint`: pausa para revision humana.
- `Conditional`: evalua una condicion escrita y decide por que rama sigue el
  pipeline (ver `docs/architecture.md`).
- `Interaction`: pausa y espera respuesta por canal externo.
- `Design`: creacion de disenos con Canva.
- `Publish`: publicacion social via Buffer. La red de destino se elige por nodo
  en el inspector (config `provider`) y el nodo del grafo muestra su logotipo.
- `SearchConsole`: descarga datos de Search Analytics de Google Search Console
  (clics, impresiones, CTR y posicion) con los parametros del modulo.
- `SocialStats`: rendimiento en Buffer de lo publicado en los ultimos 30 dias.
- `AmazonSeller`: consulta o actualiza una cuenta de vendedor de Amazon con la
  Selling Partner API. La operacion es el "modelo" del modulo: pedidos,
  inventario FBA, catalogo, ofertas y Buy Box, listings, tarifas, finanzas,
  informes, actualizar un listing y solicitar resenas.
- `Shopify`: un unico modulo para la tienda. Ejecuta en orden la lista de
  acciones en JSON que le llega por la entrada (productos, pedidos, clientes,
  inventario, ventas, descuentos, blog, GraphQL), solo las permitidas en su
  configuracion. Usa una conexion de Shopify, no una API key.

Modulos de sistema creados por defecto en `SystemModuleCatalog`:

- `FileUpload`.
- `StaticText`.
- `FileDirectory`.
- `Checkpoint`.
- `Conditional`.
- `Publish`.
- `SubProject`.

El cliente tambien conoce otros tipos mediante `ModulePortRegistry`, incluyendo
`Start`, `Scene`, `Interaction`, `Coordinator`, `Orchestrator`, `Publish` y los
tipos IA.

### Providers IA

Todos los proveedores implementan `IAiProvider`:

```csharp
string ProviderType { get; }
IEnumerable<string> SupportedModuleTypes { get; }
Task<AiResult> ExecuteAsync(AiExecutionContext context);
```

Providers registrados:

- `OpenAiProvider`.
- `AnthropicProvider`.
- `GeminiProvider`.
- `GrokProvider`.
- `LeonardoProvider`.
- `ElevenLabsProvider`.

`IAiProviderRegistry` resuelve proveedores por `ProviderType` y expone la lista
de proveedores disponibles.

**Busqueda en internet** (modulos de texto de Anthropic, OpenAI y Google): casilla
del formulario del modulo, guardada como `"webSearch": true|false` en su config.
Viene marcada al crear un modulo; los modulos sin la clave (anteriores a la
opcion) cuentan como desactivados. La logica compartida esta en
`Server/Services/Ai/WebSearchOption.cs`:

- Anthropic declara las herramientas de servidor `web_search` y, en modelos 4.6
  en adelante, `web_fetch` (leer URLs); reenvia la respuesta si la API corta el
  turno con `pause_turn` y solo devuelve el texto posterior al ultimo resultado
  de herramienta.
- OpenAI pasa de Chat Completions a la Responses API con la herramienta
  `web_search`. Si el nodo recibe imagenes se queda en Chat Completions sin
  busqueda (metadato `webSearchSkipped`).
- Google activa `GoogleSearch` y `UrlContext`.

El coste estimado suma 0,01 USD por busqueda en Anthropic y OpenAI; el numero de
busquedas queda en los metadatos del paso.

### Handlers De Modulo

Todos los handlers implementan `IModuleHandler`:

```csharp
string ModuleType { get; }
Task<ModuleResult> ExecuteAsync(ModuleExecutionContext ctx);
```

`ModuleExecutionContext` entrega al handler:

- nodo runtime.
- grafo.
- proyecto y ejecucion.
- tenant.
- workspace.
- reglas obligatorias.
- inputs ya resueltos por puerto.
- configuracion fusionada de modulo.
- archivos adjuntos.
- rutas de media.
- helpers para leer texto, archivos y config.

El handler devuelve `ModuleResult` con estado `Completed`, `Failed` o `Paused`,
output estructurado, coste y archivos producidos.

## API HTTP Y SignalR

La API esta definida en `Server/Program.cs`. Casi todos los endpoints de gestion
de tenant requieren autenticacion por cookie.

### Autenticacion

- `POST /api/auth/register`: crea usuario, cuenta y tenant.
- `POST /api/auth/login`: inicia sesion con cookie.
- `POST /api/auth/logout`: cierra sesion.
- `GET /api/auth/me`: devuelve usuario autenticado y tenant.

### API Keys

Gestion de claves por tenant:

- crear, listar, obtener, actualizar y eliminar en `/api/apikeys`.
- las respuestas no exponen el secreto completo; el flujo normal usa las claves
  desde modulos.
- `GET /api/provider-accounts` y `POST /api/provider-accounts/check`: saldo y estado
  de la cuenta de cada clave, con aviso en la app si esta sin saldo o caducada y la
  necesita un pipeline programado (ver `docs/SALDO_PROVEEDORES.md`).
- `GET /api/usage`: tokens, llamadas y gasto estimado por proveedor, modelo, dia y
  pipeline; es la pagina Uso (ver `docs/USO_Y_COSTES.md`).

### Reglas

Gestion de reglas obligatorias:

- listar, crear, actualizar y eliminar en `/api/rules`.
- las reglas activas se cargan como contexto obligatorio durante la ejecucion del
  grafo.
- son reglas **propias del tenant** y viven en su BD. Aparte estan las reglas
  **integradas** (comportamiento, formato ASCII y veto de marcas), que no estan
  en `/api/rules`: son constantes de `Server/Services/Ai/OutputSchema.cs`
  (`GetTextContentRules`) que el servidor antepone en los modulos de texto,
  coordinador y orquestador. La pestana `reglas` de `/configuracion` se divide en
  dos sub-pestanas, **Mis reglas** (las propias, editables) y **Constantes** (las
  integradas, solo lectura), con el mismo texto que ensena el inspector del
  pipeline (`ActiveRulesRegistry.BuiltInTextRules`, en
  `Client/Models/PipelineGraphModels.cs`).
- **Excepciones por modulo** (`/api/rule-exceptions`): sacan a un modulo del
  catalogo de una regla, propia o constante. Se enganchan al `AiModule`, no al
  nodo, asi que valen para todos los pipelines que lo usen. Se dan de alta en
  Configuracion -> Reglas (columna "Modulos exceptuados") o con la **x** de cada
  regla en el panel del modulo del editor de pipelines; se quitan solo desde
  Configuracion. En la ejecucion las resuelve `ModuleRules`: descuenta las reglas
  propias del bloque `MandatoryRules` y pasa las claves suprimidas a
  `SystemPromptComposer`, que deja fuera las constantes correspondientes
  (`BuiltInRules.Compose`).

### Modulos IA Y Archivos De Modulo

Gestion de catalogo reusable:

- `/api/modules`: crear, listar, obtener, actualizar y eliminar modulos.
- `/api/modules/{id}/duplicate`: copia del modulo. La copia hereda el historial de
  versiones del prompt (`/api/modules/{id}/prompt-history`, con sus fechas) y las
  excepciones de regla del original, asi que se puede restaurar a cualquier punto
  del original y se comporta igual desde el primer momento. Es lo que usa
  "Duplicar con cambios" del editor de nodo; el cuerpo puede cambiar nombre,
  descripcion, configuracion y modelo. Los modulos de sistema no se
  duplican: son unicos y los comparten todos los pipelines.
- `/api/modules/{moduleId}/files`: subir y listar archivos asociados a un
  modulo.
- `/api/module-files`: listar todos los archivos del tenant.
- `/api/module-files/{fileId}/download`: descargar archivo de modulo.
- `/api/module-files/{fileId}`: eliminar archivo.

Directorio de archivos (publico, sin autenticacion, para que el destinatario del
indice pueda descargar):

- `/api/public/directory/{tenant}/{moduleId}`: indice resuelto del directorio.
- `/api/public/directory/{tenant}/{moduleId}/{ruta}`: fichero declarado en el indice.

El nodo Directorio (la "biblioteca" del pipeline) puede limitar cada ejecucion a
una carpeta con su ajuste `folder`: vacio publica todo, una ruta publica esa
carpeta y sus subcarpetas, y el marcador de una variable (`{{carpeta}}`) deja
elegir los documentos al lanzar cada ejecucion. Si el ajuste esta vacio pero el
pipeline tiene variables de tipo `folder`, el nodo entrega la carpeta que esas
variables traigan en cada ejecucion, sin necesidad de escribir nada en el. Si la
variable se queda sin carpeta o la carpeta no existe, el modulo falla en vez de
publicar el directorio entero.

Si se solicita crear un modulo de sistema conocido, `SystemModuleCatalog`
garantiza o actualiza su definicion.

### Proyectos Y Grafo

Agrupacion de pipelines en proyectos (organizativa: borrar un proyecto no borra sus
pipelines):

- `GET /api/project-groups`: lista los proyectos con su numero de pipelines.
- `POST /api/project-groups`: crear proyecto (titulo y descripcion).
- `PUT /api/project-groups/{id}`: renombrar o cambiar la descripcion.
- `DELETE /api/project-groups/{id}`: eliminar el proyecto; sus pipelines pasan a
  quedar sin agrupar.
- `POST /api/project-groups/{id}/projects`: anadir pipelines existentes al proyecto
  (si estaban en otro, se mueven).

Gestion de pipelines:

- `/api/projects`: crear y listar pipelines.
- `/api/projects/{id}`: obtener detalle o actualizar. `DELETE` mueve el pipeline
  a la papelera (borrado logico); no lo elimina.
- `/api/projects/{id}/duplicate`: duplicar pipeline completo (la copia se queda en
  el mismo proyecto que el original).
- `PUT /api/projects/{id}/pin`: fijar o desfijar el pipeline en el listado.
- `PUT /api/projects/{id}/group`: mover el pipeline a otro proyecto; `null` lo deja
  sin agrupar.

Papelera de pipelines:

- `GET /api/projects/trash`: pipelines borrados, con la fecha de borrado y cuantos
  modulos y ejecuciones se perderian.
- `POST /api/projects/{id}/restore`: devolverlo al listado (recalcula la proxima
  ejecucion programada si tenia programacion activa).
- `DELETE /api/projects/{id}/permanent`: borrado definitivo; solo funciona sobre
  pipelines que ya estan en la papelera.

Un pipeline en la papelera no se lista, no se abre, no se ejecuta (ni a mano, ni
programado, ni como sub-proyecto de otro pipeline) y no cuenta en los usos de
modulos ni de conexiones. Sus archivos tampoco salen en la biblioteca.
- `/api/projects/{projectId}/graph/save`: guardar posiciones, conexiones,
  conteos de escenas y configs de modulos.
- `/api/projects/{projectId}/modules`: agregar modulos al proyecto.
- `/api/projects/{projectId}/modules/{id}`: actualizar o eliminar instancia.

El orden de ejecucion no se guarda en `ProjectModule`: lo determina el modulo
`Start` y las conexiones `OutgoingConnections`/`IncomingConnections`.

### Variables Del Pipeline

Datos que el pipeline declara una vez con nombre y descripcion (`tematica`,
`keyword`...) y cuyo valor se elige en cada ejecucion; nunca llevan valor fijo. Se sustituyen en los prompts (`{{clave}}`) y se
inyectan como bloque en el system prompt de todos los modulos; ver
`docs/architecture.md` > "Variables de ejecucion".

- `GET /api/projects/{projectId}/variables`: lista las variables del proyecto. Cada
  una lleva su tipo: `text` (valor escrito a mano) o `folder`, que en vez de
  descripcion declara de que biblioteca del pipeline se elige la carpeta. El valor,
  como el de cualquier variable, lo pone la ejecucion o la planificacion.
- `GET /api/projects/{projectId}/directory-folders`: carpetas de cada nodo Directorio,
  que son las opciones de las variables de tipo `folder`.
- `POST /api/projects/{projectId}/variables`: crea una variable.
- `PUT /api/projects/{projectId}/variables/{variableId}`: actualiza nombre o
  descripcion.
- `DELETE /api/projects/{projectId}/variables/{variableId}`: elimina una variable.

En una ejecucion manual el prompt y el valor de cada variable se rellenan por
separado en el panel de ejecucion. En una planificacion automatica es el
planificador el que, ademas del prompt, propone el valor de cada variable para
cada ejecucion futura (`PlannedPrompts.VariablesJson`), corregible a mano desde
la cola. Una ejecucion planificada tambien se puede escribir entera a mano en la
cola, con la IA redactando el prompt y las variables si se le pide.

### Ejecuciones

Ejecucion y revision:

- `/api/projects/{projectId}/execute`: inicia ejecucion; acepta el valor de las
  variables del pipeline para esa corrida.
- `/api/projects/{projectId}/executions`: lista ejecuciones del proyecto.
- `/api/executions/{id}`: detalle de ejecucion.
- `/api/executions/{executionId}/logs`: logs persistidos.
- `/api/executions/{executionId}/retry-from-module`: retry desde un modulo del
  grafo.
- `/api/executions/{executionId}/orchestrator-review`: aprobar/rechazar
  orquestador.
- `/api/executions/{executionId}/checkpoint-review`: aprobar/rechazar
  checkpoint.
- `/api/projects/{projectId}/cancel`: cancelar ejecucion activa.

### Salidas De Orquestador

Gestion de outputs configurables para un modulo `Orchestrator`:

- crear, actualizar y eliminar en `/api/projects/{projectId}/modules/{moduleId}/orchestrator-outputs`;
  el listado llega dentro de cada modulo en la respuesta del proyecto.

### Archivos De Ejecucion

Descarga privada y publica:

- `/api/executions/{executionId}/files/{fileId}`: descarga autenticada.
- `/api/public/files/{tenant}/{executionId}/{fileId}/{fileName}`: URL publica
  usada por servicios externos cuando necesitan acceder a un archivo producido.

La resolucion de rutas contempla workspaces relativos actuales, rutas absolutas
legacy y re-rooting bajo `GeneratedMedia`.

### Programaciones

Cada proyecto puede tener una programacion:

- `GET /api/projects/{projectId}/schedule`.
- `GET /api/projects/{projectId}/schedule/upcoming`: proyecta las proximas
  ejecuciones programadas (timeline del planificador).
- `POST /api/projects/{projectId}/schedule`.
- `PUT /api/projects/{projectId}/schedule`.
- `DELETE /api/projects/{projectId}/schedule`.

`SchedulerBackgroundService` calcula proximas ejecuciones con Cronos y ejecuta
proyectos habilitados. La programacion tambien guarda el valor de las variables
del pipeline que usara en cada corrida; cuando consume la cola del planificador,
los valores que trae el prompt planificado mandan sobre los de la programacion.

### Pipelines De Tipo Trigger

Un pipeline es `Normal` (se lanza a mano o por programacion) o `Trigger` (lo lanza
un evento externo): `Project.ProjectType`, con el evento en `Project.TriggerType` y
su configuracion JSON en `Project.TriggerConfig`. El modulo de entrada sigue siendo
`Start`, pero en un Trigger se renombra a "Trigger" y se pinta con un rayo; se
configura desde el inspector de ese nodo.

- `GET /api/trigger-types`: catalogo de eventos (`Services/Triggers/ProjectTypes.cs`).
- `GET|PUT /api/projects/{id}/trigger`: tipo, evento, configuracion y estado del
  vigilante (ultima comprobacion, ultimo disparo, ultimo error).
- `GET /api/google-drive/folders?apiKeyId=...&parentId=...`: explorador de carpetas
  del inspector. Sin `parentId`, las unidades compartidas y las carpetas
  compartidas con la cuenta de servicio; con el, sus subcarpetas.
- `POST /api/google-drive/check-folder`: comprueba que la cuenta de servicio ve la
  carpeta.

Eventos disponibles:

- `DriveNewFile` (nuevo archivo en Google Drive): `TriggerBackgroundService`
  consulta la carpeta cada N minutos (`pollMinutes`, 5 por defecto) con
  `GoogleDriveService` y lanza una ejecucion por archivo nuevo, como mucho 10 por
  consulta. El texto de entrada lleva nombre, tipo, enlace e ID; si
  `downloadFile` esta activo, el archivo va adjunto (Docs/Presentaciones se
  exportan a PDF, Hojas a CSV, limite 50 MB). La credencial es una API key del
  proveedor `GoogleDrive` (JSON de cuenta de servicio con la "Google Drive API"
  habilitada) y la carpeta debe compartirse con su `client_email`.
  La primera consulta, o cambiar de carpeta, solo toma linea base: lo que ya habia
  no dispara, pero si lo creado despues de guardar el trigger
  (`ProjectTriggerStates.ArmedAt`). `POST /api/projects/{id}/trigger/check-now`
  ("Comprobar ahora") fuerza la consulta sin esperar al intervalo. Cada archivo se registra en `TriggerSeenItems` antes de ejecutar, asi
  que dispara una sola vez aunque la ejecucion falle; el estado vive en
  `ProjectTriggerStates`.

### Cola Del Planificador

Las ejecuciones planificadas de un proyecto (`PlannedPrompt`): el prompt y el valor
de las variables con que correra cada una. Se llenan en lote con el generador o
**una a una a mano**, con la IA como ayuda opcional para redactarlas.

- `GET /api/projects/{projectId}/planned-prompts`: lista la cola.
- `POST /api/projects/{projectId}/planned-prompts/generate`: busca las N mejores
  tematicas sobre lo que pide el usuario (p. ej. "Halloween") y crea una ejecucion
  por tema, con su titulo (`Topic`) y su descripcion, sin repetir los temas que ya
  estan en la cola o se han usado hace poco.
- `POST /api/projects/{projectId}/planned-prompts/draft`: redacta **una** ejecucion
  (prompt + variables) a partir de la idea del usuario y del borrador que lleve
  escrito. No guarda nada: la propuesta vuelve al formulario para revisarla.
- `POST /api/projects/{projectId}/planned-prompts`: anade una ejecucion a la cola.
- `PUT|DELETE /api/projects/{projectId}/planned-prompts/{promptId}`: edita (prompt,
  variables o titulo del tema) o quita una ejecucion pendiente.
- `POST /api/projects/{projectId}/planned-prompts/reorder`: reordena la cola.
- `POST /api/projects/{projectId}/planned-prompts/{promptId}/execute`: lanza esa
  ejecucion ahora, sin esperar a la programacion.

- `GET|PUT|DELETE /api/projects/{projectId}/theme-engine`: motor de tematicas, otro
  pipeline que rellena la cola cuando se vacia ([docs/MOTOR_TEMATICAS.md](docs/MOTOR_TEMATICAS.md)).
  `POST .../theme-engine/run` le pide tematicas ahora (en segundo plano) y
  `GET .../theme-engine/preview?count&brief` devuelve la peticion y el formato exigido.

### Integraciones De Mensajeria Y Publicacion

Las credenciales se definen una sola vez como **conexiones reutilizables** y
luego cada proyecto solo asigna cual usar (no se reintroducen por proyecto):

- Redes sociales (Buffer): `GET|POST /api/social-connections`,
  `PUT|DELETE /api/social-connections/{id}`. Cada conexion guarda token de Buffer
  + canal para una plataforma (`instagram`, `tiktok` o `pinterest`).
- Mensajeria (Telegram): `GET|POST /api/messaging-connections`,
  `PUT|DELETE /api/messaging-connections/{id}`. Cada conexion guarda el bot token
  + chat id.
- Shopify: `GET|POST /api/shopify-connections`,
  `PUT|DELETE /api/shopify-connections/{id}`. Cada conexion guarda el dominio de la
  tienda + Client ID + Client Secret de una app del Dev Dashboard; el access token se
  obtiene por client credentials grant (caduca cada 24 h, se renueva solo). El modulo
  `ShopifyBlog` publica articulos de blog; el blog destino se elige en cada nodo
  (`GET /api/projects/{projectId}/shopify/blogs`). Ademas del titulo y el cuerpo,
  el nodo permite configurar extracto, identificador URL (slug), titulo de pagina
  y metadescripcion SEO; si se dejan vacios se generan a partir del titulo/contenido.
  El extracto y el slug son campos nativos del articulo, y el SEO se guarda como
  metafields `global.title_tag` / `global.description_tag` (requiere scope `write_content`).
  El nodo tiene ademas un puerto de entrada opcional `input_image` (imagen destacada):
  si conectas un modulo de Imagen, el articulo se publica con esa portada usando el
  campo nativo `image` del articulo (Shopify descarga la URL publica del archivo y la
  re-hostea en su CDN al crear el articulo). El texto alternativo sale del nodo, del
  JSON (`imagen_alt`) o, en su defecto, del titulo. Si no conectas nada, se publica sin
  imagen como antes.
  El modulo de IA anterior puede emitir el articulo ya estructurado en un unico JSON
  usando el "Formato de la conexion" del cable (hay una plantilla predefinida de
  Shopify con `titulo`, `cuerpo`, `extracto`, `slug`, `seo_titulo`, `seo_descripcion`,
  `imagen_alt`, `tags`); el nodo parsea ese JSON y reparte cada campo. Precedencia:
  config del nodo > JSON del modulo anterior > autogenerado. Si la salida no es JSON,
  todo el texto se usa como cuerpo (retrocompatible).
  Con **Accion: Modificar un articulo existente** (config `mode=update`) el nodo edita un
  articulo que ya existe. El articulo lo elige siempre la entrada: la conexion de entrada
  tiene que llevar un Formato de la conexion con, como minimo, el campo `url` (el editor
  no deja guardarlo sin el, y el nodo falla si falta), y el modulo anterior emite ahi la
  URL del articulo. El icono (?) del nodo lo explica. Solo cambian los
  campos que llegan con valor (titulo, cuerpo, extracto, autor, tags, SEO, imagen); el
  handle y el estado de publicacion se conservan. Antes de escribir guarda la version
  anterior como archivo de la ejecucion (`shopify-anterior-{handle}-{fecha}.json`).
- Canales de Buffer disponibles para un token: `GET /api/buffer/channels?apiKey=...`.

Asignacion por proyecto:

- `GET|PUT /api/projects/{projectId}/connections`: asigna las conexiones de
  Instagram, TikTok, Pinterest, Telegram y Shopify que usa el proyecto (por Id).

En la UI esto vive en Configuracion, en las pestanas **Redes sociales**
(`/configuracion/redes-sociales`), **Mensajeria** (`/configuracion/mensajeria`) y
**Shopify** (`/configuracion/shopify`); dentro del proyecto, las pestanas de
configuracion solo muestran selectores de la conexion guardada.

Webhooks:

- `GET /api/webhooks/whatsapp`: verificacion del webhook.
- `POST /api/webhooks/whatsapp`: recepcion de mensajes y reanudacion de
  interacciones.
- `POST /api/webhooks/telegram`: recepcion de updates Telegram.

Si Telegram no tiene `WebhookBaseUrl`, el servicio intenta trabajar en modo
polling mediante `TelegramPollingService`.

### Build Info

- `GET /api/build-info`: devuelve `commitHash` (SHA corto, 7 caracteres),
  `buildDate` (fecha del build en horario de Madrid, `dd/MM/yyyy HH:mm`),
  `commitFull` (el hash entero, para comparar con GitHub), `source` (`imagen` o
  `entorno`, de donde ha salido el sello) y `runtimeBuilt` (fecha del
  `Server.dll` en ejecucion: no la sella nadie, asi que delata un contenedor sin
  reconstruir). Lee primero `build-info.json` de la imagen y despues las
  variables `GIT_COMMIT` y `BUILD_DATE`; si no hay nada, devuelve `unknown`. La
  logica esta en `Server/Services/BuildInfo.cs`.

### SignalR

Hub:

- `/hubs/execution`.

Metodos cliente-servidor:

- `JoinProject(projectId)`.
- `LeaveProject(projectId)`.

Eventos emitidos por servidor:

- `ExecutionLog`: log de ejecucion.
- `StepProgress`: estado de modulo.
- `OrchestratorTaskProgress`: progreso detallado de tareas del orquestador.

`SignalRExecutionLogger` emite en tiempo real y, si tiene `UserDbContext`,
persiste tambien en `ExecutionLogs`.

## Integraciones Externas

### OpenAI, Anthropic, Gemini Y Grok

Usados como proveedores de generacion de texto y capacidades IA segun el tipo de
modulo. Las claves se guardan en `/configuracion/apikeys` y se asocian a modulos
en `/modules`.

### Leonardo

Proveedor de imagen. Puede producir archivos persistidos como `ExecutionFile`
en el workspace de la ejecucion.

### ElevenLabs

Proveedor de texto a voz (modulo Audio). La voz se elige de las de la cuenta de
la API key, incluidas las clonadas. Ver "Modulo Audio" en `docs/architecture.md`.

### Canva

`CanvaService` permite crear disenos, ejecutar autofill, exportar, subir assets
y consultar datasets/listas de disenos. Lo usan modulos `Design` y flujos de
publicacion cuando aplica.

### Google Search Console

`SearchConsoleService` lee Search Analytics con una cuenta de servicio (JSON
guardado como API key del proveedor `SearchConsole`). Lo usa el modulo
`SearchConsole`; `GET /api/search-console/sites?apiKeyId=...` lista las
propiedades a las que tiene acceso la cuenta. Detalle de parametros y
configuracion en `docs/architecture.md`.

### Amazon Seller (SP-API)

`AmazonSellerService` llama a la Selling Partner API con el access token de
Login with Amazon que obtiene del refresh token (JSON guardado como API key del
proveedor `AmazonSeller`). Lo usa el modulo `AmazonSeller`;
`GET /api/amazon-seller/marketplaces?apiKeyId=...&region=eu` lista los
marketplaces de la cuenta y sirve para probar la credencial. Operaciones,
parametros y credencial en `docs/architecture.md`.

### Shopify (modulo de tienda)

`ShopifyService.OpenSessionAsync` obtiene el token de una conexion de Shopify y
devuelve una `ShopifyAdminSession` (Admin API `2026-10`, reintentos ante
limitacion). Lo usa el modulo `Shopify`;
`GET /api/shopify-connections/{id}/check` devuelve la tienda, la moneda y los
permisos (scopes) de la app, y sirve para probar la conexion;
`GET /api/shopify-module/spec?acciones=...` devuelve el catalogo de acciones, las
instrucciones para la IA (`Server/Assets/Shopify/instrucciones.md`) y el formato
de la conexion. Acciones, permisos y formato en `docs/architecture.md`.

### Buffer, Instagram Y TikTok

El archivo `Server/Services/Instagram/MetricoolService.cs` contiene clases
`BufferService`, `BufferConfig`, `BufferChannel` y resultados de publicacion. El
servicio publica contenido en canales configurados para Instagram/TikTok.

**IMPORTANTE**: Para que Buffer pueda descargar las imágenes y videos generados,
debes configurar la variable `PUBLIC_IP` con tu IP pública o dominio accesible
desde internet. Ver `docs/BUFFER_SETUP.md` para instrucciones detalladas.

`BufferMetricsService` (`Server/Services/Instagram/BufferMetricsService.cs`) lee
el rendimiento de lo publicado en un canal para el modulo Estadisticas
(`SocialStats`), solo al ejecutar el pipeline. Ver `docs/ESTADISTICAS_BUFFER.md`.

### WhatsApp

`WhatsAppService` envia texto, sube media y envia imagenes/videos. Las
respuestas entrantes se correlacionan con `WhatsAppCorrelation` para reanudar
pipelines pausados.

### Telegram

`TelegramService` envia mensajes, opciones inline, fotos y videos, y gestiona
webhook. `TelegramUpdateHandler` procesa updates y
`TelegramPollingService` cubre el modo polling.

## Estructura De Archivos

```text
.
|-- Client/
|   |-- Components/Models/
|   |-- Components/Pipeline/
|   |-- Layout/
|   |-- Models/
|   |-- Pages/
|   |-- Services/
|   `-- wwwroot/
|-- Data/
|-- Server/
|   |-- Data/
|   |-- Hubs/
|   |-- Models/
|   |-- Services/
|   |   |-- Ai/
|   |   |   `-- Handlers/
|   |   |-- AmazonSeller/
|   |   |-- Canva/
|   |   |-- Instagram/
|   |   |-- GoogleDrive/
|   |   |-- Scheduler/
|   |   |-- SearchConsole/
|   |   |-- Shopify/
|   |   |-- ShopifyStore/
|   |   |-- Telegram/
|   |   |-- Triggers/
|   |   `-- WhatsApp/
|   |-- GeneratedMedia/     runtime
|   `-- storage/            runtime
|-- docs/
|-- docker-compose.yml
|-- Dockerfile
|-- nginx.conf
|-- deploy.sh
`-- entrypoint.sh
```

## Documentacion Existente

`docs/MIGRATION_PLAN_GRAPH_EXECUTOR.md` y `docs/MIGRATION_PROGRESS.md`
documentan la migracion hacia el executor basado en grafos. Son utiles como
contexto historico, pero no deben leerse como unica fuente de verdad.

Estado actual relevante:

- `GraphPipelineExecutor` ya esta registrado como `IPipelineExecutor`.
- `ProjectModule` no conserva orden ni ramas; la ejecucion depende de
  `ModuleConnection`.
- `StepExecution` no conserva orden; se vincula a `ProjectModuleId`.
- No se detectan proyectos de tests en el repo.

## Comandos Utiles

Restaurar y compilar:

```powershell
dotnet restore .\Server\Server.sln
dotnet build .\Server\Server.sln
```

Ejecutar servidor:

```powershell
dotnet run --project .\Server\Server.csproj
```

Ejecutar cliente:

```powershell
dotnet run --project .\Client\Client.csproj
```

Levantar stack Docker:

```powershell
docker compose up -d --build
```

Ver estado de contenedores:

```powershell
docker compose ps
```

Ver logs:

```powershell
docker compose logs -f pixelagents
```

## Notas De Mantenimiento

- Mantener `Client/Models/Dtos.cs` y `Server/Models/Dtos.cs` sincronizados
  cuando cambien contratos HTTP.
- Si se agregan tipos de modulo, actualizar servidor, handler, DI,
  `ModulePortRegistry`, UI de configuracion y documentacion.
- Si se agregan proveedores, implementar `IAiProvider`, registrarlo en DI y
  documentar `ProviderType` y tipos soportados.
- Si se cambian rutas HTTP, actualizar `ApiClient` y esta guia.
- Evitar guardar secretos reales en archivos versionados. Usar placeholders,
  variables de entorno o la pantalla de API keys.
- No versionar salidas de `GeneratedMedia`, `storage`, `bin` u `obj`.
- El modelo de migraciones actual usa `EnsureCreated` y SQL manual; cualquier
  cambio fuerte de esquema deberia planear compatibilidad con bases tenant ya
  existentes.
