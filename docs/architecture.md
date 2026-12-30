# Arquitectura PixelAgents

## Que es

PixelAgents es una aplicacion web para construir y ejecutar pipelines visuales de agentes IA.
El usuario conecta modulos reutilizables en un editor de grafo y lanza ejecuciones que pueden
producir texto, imagenes, video, audio, disenos y publicaciones en redes sociales, con soporte
para interacciones humanas via Telegram o WhatsApp. Stack: .NET 8 (Blazor WASM + ASP.NET Core
Minimal API + EF Core + SignalR) sobre PostgreSQL.

---

## Mapa de capas

```
Browser
  |
  |  Blazor WebAssembly (HTTP/cookie auth + SignalR WS)
  v
nginx (:80)
  |-- /            --> static files Blazor WASM (/var/www/html)
  |-- /api/        --> proxy HTTP  --> Server :5000
  |-- /hubs/       --> proxy WS    --> Server :5000  (SignalR)
  |-- /swagger     --> proxy HTTP  --> Server :5000
  v
ASP.NET Core Minimal API (:5000)
  |-- Identity + CoreDbContext  (DB: pixelagents_core)
  |-- TenantDbContextFactory    (DB: una por usuario/cuenta)
  |-- GraphPipelineExecutor     (motor de ejecucion de grafos)
  |-- IModuleHandler x21        (handlers por tipo de modulo)
  |-- IAiProvider x6            (OpenAI, Anthropic, Google, xAI,
  |                               LeonardoAI, ElevenLabs)
  |-- ExecutionHub (SignalR)
  |-- TelegramPollingService    (hosted service)
  |-- SchedulerBackgroundService (hosted service, cron via Cronos)
  |-- StaleInteractionResumeService (hosted service, 1 vez al dia reanuda ejecuciones huerfanas en WaitingForInput)
  |-- TriggerBackgroundService  (hosted service, pipelines de tipo Trigger)
  |-- AgentSchedulerBackgroundService (hosted service, despierta a los agentes; ver AGENTES.md)
  |-- ProviderAccountBackgroundService (hosted service, saldo y estado de las cuentas; ver SALDO_PROVEEDORES.md)
  v
PostgreSQL :5432 (Docker interno) / :5433 (host)
```

---

## Componentes principales

| Componente                  | Carpeta / archivo                                      | Rol                                                               |
|-----------------------------|--------------------------------------------------------|-------------------------------------------------------------------|
| Client (Blazor WASM)        | `Client/`                                              | SPA; editor de grafo, configuracion, visualizacion de ejecuciones |
| Server (Minimal API)        | `Server/Program.cs`                                    | Todos los endpoints HTTP, DI, middlewares, arranque               |
| CoreDbContext               | `Server/Data/CoreDbContext.cs`                         | BD global: identidad, cuentas, correlaciones Telegram/WhatsApp    |
| UserDbContext               | `Server/Data/UserDbContext.cs`                         | BD por tenant: modulos, proyectos, ejecuciones, logs, reglas      |
| TenantDbContextFactory      | `Server/Services/TenantDbContextFactory.cs`            | Crea instancias de UserDbContext apuntando a la BD del usuario     |
| GraphPipelineExecutor       | `Server/Services/Ai/GraphPipelineExecutor.cs`          | Ejecuta el grafo de modulos; gestiona paralelismo y pausas        |
| ExecutionGraph              | `Server/Services/Ai/ExecutionGraph.cs`                 | Construye el grafo en memoria; propaga datos entre puertos         |
| ExecutionHub (SignalR)      | `Server/Hubs/ExecutionHub.cs`                          | Emite logs y progreso de ejecucion al cliente en tiempo real       |
| TelegramPollingService      | `Server/Services/Telegram/TelegramPollingService.cs`   | Hosted service; recibe respuestas de usuarios via Telegram         |
| SchedulerBackgroundService  | `Server/Services/Scheduler/SchedulerBackgroundService.cs` | Hosted service; lanza ejecuciones programadas con expresiones cron |
| StaleInteractionResumeService | `Server/Services/Scheduler/StaleInteractionResumeService.cs` | Hosted service; a las 09:00 (Europe/Madrid) reanuda con "continue" las ejecuciones en `WaitingForInput` con mas de 12 h y sin interaccion de Telegram abierta |

---

## Modelo de datos

**CoreDb** (`pixelagents_core`) es la base global compartida. Contiene las tablas de ASP.NET
Identity (`ApplicationUser`, `IdentityRole`, etc.), la entidad `Account` (una por usuario
registrado) y las tablas de correlacion `TelegramCorrelations` / `WhatsAppCorrelations`, que
almacenan el estado de interacciones externas pendientes de respuesta (con su `Token`,
`BotMessageId` y `MessageThreadId` para saber a que pregunta responde cada mensaje), mas
`TelegramPendingReplies`, donde espera un texto suelto hasta que el usuario aclara a que
interaccion pertenece.

**UserDb** (nombre dinamico, uno por cuenta) almacena todos los datos funcionales del tenant:
`ApiKeys`, `AiModules`, `SocialConnections`, `MessagingConnections`, `ShopifyConnections`,
`ProjectGroups` (proyectos de alto nivel que agrupan pipelines; ver mas abajo),
`Projects`, `ProjectVariables` (variables del pipeline, ver mas abajo), `ProjectModules`,
`ModuleConnections`, `ProjectExecutions`, `StepExecutions`,
`ExecutionFiles`, `ExecutionLogs`, `ProjectSchedules`, `ProjectTriggerStates` y
`TriggerSeenItems` (estado de los pipelines de tipo Trigger), `Agents`, `AgentSkills`,
`AgentSkillRuns`, `AgentMessages` y `TenantSettings` (agentes, ver `AGENTES.md`),
`OrchestratorOutputs`, `Rules`,
`PromptVersions` (historial de versiones del prompt de cada modulo) y las tres tablas del
servicio de deteccion de cambios del catalogo de modelos: `ModelCatalogSnapshots` (la
ultima foto conocida de cada modelo), `ModelCatalogChanges` (historico append-only de lo
que ha cambiado) y `ModelScanRuns` (cada pasada del servicio). Las
credenciales de redes sociales (Buffer), mensajeria (Telegram) y Shopify son conexiones
reutilizables que los proyectos referencian por Id.
No hay migraciones EF formales: la BD se crea con `EnsureCreated` y los cambios de
esquema incrementales se aplican con `ExecuteSqlRaw` (`CREATE TABLE IF NOT EXISTS`,
`ALTER TABLE ... ADD COLUMN IF NOT EXISTS`) al arrancar el servidor.

---

## Proyectos y pipelines

La pagina `/projects` trabaja con dos niveles:

- **Proyecto** (`ProjectGroup`): agrupacion de alto nivel con titulo y descripcion. Es
  **puramente organizativa**: no interviene en la ejecucion, no aporta contexto ni
  configuracion, y su unico efecto es como se lista el trabajo.
- **Pipeline** (`Project`): lo que se edita en el canvas y se ejecuta. Pertenece como
  mucho a un proyecto (`Project.ProjectGroupId`, `null` = sin agrupar).

Consecuencias de que la agrupacion sea organizativa:

- Borrar un proyecto (`DELETE /api/project-groups/{id}`) deja sus pipelines sin agrupar;
  nunca los borra.
- Anadir un pipeline que ya estaba en otro proyecto lo mueve: un pipeline no puede estar
  en dos sitios a la vez.
- Duplicar un pipeline deja la copia en el mismo proyecto que el original.
- Los pipelines sin agrupar se listan al final, en la seccion "Sin proyecto"; los
  marcados como prueba (`IsTestProject`) y sin agrupar, en "Pipelines de prueba". Dentro
  de cada proyecto el orden es el mismo del listado general: fijados primero, pruebas al
  final y, a igualdad, los mas recientes antes.

Endpoints: `GET|POST /api/project-groups`, `PUT|DELETE /api/project-groups/{id}`,
`POST /api/project-groups/{id}/projects` (anade pipelines existentes) y
`PUT /api/projects/{id}/group` (mueve un pipeline; `null` lo saca del proyecto).

### Papelera de pipelines

`DELETE /api/projects/{id}` es un **borrado logico**: marca `Project.DeletedAt` y
deja el pipeline entero en la BD (modulos, conexiones, ejecuciones, logs y
archivos). El pipeline pasa a la papelera (`/papelera`), de donde solo sale por
decision del usuario: `POST /api/projects/{id}/restore` lo devuelve al listado y
`DELETE /api/projects/{id}/permanent` lo borra de verdad (cascada). **No hay purga
automatica ni caducidad**: lo borrado se queda hasta que alguien lo elimine.

Un pipeline en la papelera esta fuera del sistema a todos los efectos:

- No se lista (`GET /api/projects`) ni se abre (`GET /api/projects/{id}` devuelve 404).
- No se ejecuta: ni a mano, ni por reintento, ni por programacion (el scheduler
  filtra `s.Project.DeletedAt == null`), ni como sub-proyecto de otro pipeline.
- Al borrarlo se cancela lo que tuviera en curso, para que no siga publicando.
- No cuenta en los contadores de un proyecto, ni en los usos de un modulo o de una
  conexion, y sus archivos no aparecen en la biblioteca.
- Al restaurarlo, si tenia programacion activa se recalcula `NextRunAt` desde ese
  momento, para que no dispare de golpe la ejecucion que vencio estando borrado.

Borrar el proyecto que agrupaba un pipeline lo desagrupa aunque este en la papelera,
para que al restaurarlo no apunte a una agrupacion que ya no existe.

---

## Flujo de ejecucion de un pipeline

1. El usuario pulsa "Ejecutar" en el cliente; el navegador llama a
   `POST /api/projects/{id}/execute`.
2. El servidor resuelve la BD tenant del usuario autenticado y llama a
   `GraphPipelineExecutor.ExecuteAsync`.
3. El executor carga el proyecto con todos sus `ProjectModules` y `ModuleConnections` desde
   la BD tenant.
4. `ExecutionGraph.Build` construye el grafo en memoria: nodos (modulos activos) y puertos
   conectados entre si.
5. Se marca como `Ready` el nodo `Start` (unico punto de entrada obligatorio).
6. El bucle `RunGraphAsync` despacha en paralelo todos los nodos `Ready`, cada uno ejecutado
   por su `IModuleHandler` correspondiente.
7. Al completarse un nodo, `CompleteNodeAndPrepareDownstream` propaga la salida a los puertos
   de entrada de los nodos siguientes; si todos sus puertos requeridos estan satisfechos, el
   nodo pasa a `Ready` y se ejecuta.
8. Los logs y cambios de estado se emiten en tiempo real via `SignalRExecutionLogger` hacia el
   cliente a traves de `ExecutionHub`.
9. Si un nodo es de tipo `Interaction` o `Checkpoint`, el executor pausa la ejecucion
   (`PausedStepData` serializado en la BD) y espera respuesta externa (Telegram, WhatsApp o
   UI). La ejecucion se reanuda con `ResumeFromInteractionAsync` o `ResumeFromCheckpointAsync`.
   Desde Telegram, la reanudacion (y "Reiniciar" / "Siguiente ejecucion") corre en segundo
   plano via `ITelegramWorkDispatcher`: el bucle de updates nunca espera a un pipeline.
10. Si un nodo `Conditional` descarta una rama, sus modulos quedan en `Skipped` y el
    resto del grafo sigue con normalidad (ver "Modulo Condicional" mas abajo).
11. Al terminar todos los nodos, la ejecucion queda en `Completed`, `Failed` o `Cancelled`.

---

## Variables de ejecucion

Un pipeline puede declarar **variables** — por ejemplo `tematica` y `keyword` — cuyo valor
se elige en cada ejecucion. La definicion vive en el proyecto (`ProjectVariables`: solo nombre
y descripcion; una variable **no tiene valor fijo**, si lo tuviera seria parte del prompt) y el
valor de cada corrida se guarda en la ejecucion (`ProjectExecutions.VariablesJson`), en la
programacion (`ProjectSchedules.VariablesJson`) o en el prompt planificado
(`PlannedPrompts.VariablesJson`).

Una variable que se quede sin valor **no se sustituye**: el marcador queda visible y el
executor lo avisa en el log, en vez de mandar al modelo un hueco vacio sin rastro.

`GraphPipelineExecutor` las resuelve una sola vez al arrancar (`LoadVariablesAsync`) y las
deja en el grafo, de modo que todos los modulos ven exactamente los mismos valores. Se aplican
de dos formas complementarias (`Server/Services/Ai/ExecutionVariables.cs`):

1. **Sustitucion**: cualquier `{{clave}}` del prompt inicial o de la configuracion de un modulo
   (systemPrompt, imagePrompt, contenido estatico, caption, condicion...) se reemplaza por el
   valor. Los marcadores que no correspondan a una variable con valor se dejan intactos, para
   no romper plantillas ajenas ni ejemplos de JSON.
2. **Inyeccion**: los valores viajan ademas como bloque etiquetado
   (`=== VARIABLES DE LA EJECUCION ===`) dentro del system prompt de cada llamada a IA, asi que
   un modulo puede usarlas aunque su prompt no lleve el marcador. `SystemPromptComposer` lo
   coloca detras del contexto del proyecto y delante del historial: es invariante durante toda
   la ejecucion, asi que no rompe el prefijo cacheable.

Como los valores quedan guardados en la ejecucion, reintentar desde un modulo, reanudar una
pausa o reiniciar desde Telegram usan **los mismos** valores que la corrida original. Un nodo
`SubProject` pasa sus valores al pipeline insertado: este aplica los suyos propios para cada
variable que declare con el mismo nombre (las que no declare, se ignoran).

### De donde sale el valor de cada corrida

| Como se lanza | Prompt | Valor de las variables |
|---------------|--------|------------------------|
| Manual (boton Ejecutar) | Lo que se escribe en el panel | Un campo por variable en ese mismo panel |
| Programada sin cola | `ProjectSchedules.UserInput` | `ProjectSchedules.VariablesJson` |
| Programada con cola del planificador | El siguiente `PlannedPrompt` | Los del prompt planificado, y por debajo los de la programacion |
| Prompt de la cola lanzado a mano | Ese `PlannedPrompt` | Los del prompt planificado |
| Repetir una ejecucion del historial | El de la ejecucion original | Los de la ejecucion original |
| Reintento, reanudacion o reinicio desde Telegram | El de la ejecucion original | Los de la ejecucion original |

Las capas se combinan con `ExecutionVariables.Merge` (gana la ultima); lo que quede sin valor
corre sin sustituir.

### Tipo de variable

Cada variable declara **como se pide su valor** (`ProjectVariable.Type`); lo que
recibe el modulo es siempre el mismo texto, el tipo solo cambia la interfaz:

| Tipo | Que declara | Como se le da valor |
|------|-------------|---------------------|
| `text` (por defecto) | nombre y descripcion | campo de texto libre |
| `folder` | nombre y de que biblioteca se elige (`SourceModuleId`), sin descripcion | desplegable con las carpetas que esa biblioteca tiene |

**El valor sigue siendo siempre de la ejecucion**: se da al lanzarla, al programarla
o en la cola del planificador. La definicion de una variable `folder` no guarda
carpeta —eso seria un valor fijo, que las variables no tienen—, solo dice de donde
se elige. Sin `SourceModuleId` se ofrecen las carpetas de todos los directorios del
pipeline, agrupadas por nodo. Las sirve
`GET /api/projects/{projectId}/directory-folders`, que lee las carpetas del indice
de cada nodo Directorio (`FileDirectoryIndex.ReadFolders`, sin resolver URLs, para
que un indice con alguna entrada rota siga ofreciendo las suyas).

El nodo Directorio las aplica solo: `VariableFolders.ForModule` recorta el directorio
con las carpetas que las variables `folder` traen en esa ejecucion, sin necesidad de
escribir `{{carpeta}}` en su configuracion. Reglas:

- Lo escrito en el nodo gana: las variables solo entran si su campo `folder` esta vacio.
- Una variable atada a otra biblioteca no recorta esta.
- Si hay variable de carpeta aplicable y la ejecucion no eligio ninguna, el modulo
  **falla**. Publicar la biblioteca entera seria lo contrario de lo que pide el
  pipeline, y es el error que el usuario puede arreglar eligiendo carpeta.
- Con carpeta elegida, los fallos de entradas de **otras** carpetas (descripcion
  vacia, ruta repetida, fichero sin URL) no tumban el modulo: pasan a
  `ParseResult.Warnings` y se avisan en el log, porque esas entradas no se publican.
  Sin carpeta elegida se publica todo y cualquier entrada mal sigue siendo error.
  El explorador marca en el arbol las carpetas con ficheros sin descripcion.

En la planificacion con IA el modelo tambien rellena estas variables: se le pasan las
carpetas reales y se le exige elegir una (`PlannerSchema.BuildInstruction`), y al leer
su respuesta se descarta lo que no sea una de ellas. La fila de la cola se queda
entonces sin carpeta —visible, con su desplegable— en vez de salir a ejecutar con una
carpeta inventada.

El desplegable lo pinta `Client/Components/VariableValueInput.razor`, que se usa en
los tres sitios donde se da valor a una variable: la ejecucion manual, la cola del
planificador y la programacion. Si el valor guardado ya no existe entre las carpetas
(se renombro o se borro), se ofrece marcado como "(ya no existe)" en vez de
desaparecer sin avisar.

Es la pieza que cierra el filtro de carpeta del Directorio: se declara `carpeta` como
variable de tipo `folder`, se escribe `{{carpeta}}` en el ajuste `folder` del nodo, y
cada ejecucion elige de una lista en vez de teclear una ruta que puede no existir.

Endpoints: `GET|POST|PUT|DELETE /api/projects/{projectId}/variables`. En la UI se declaran en
el propio editor del pipeline (boton **Variables** de la barra del canvas, junto a "+ Modulo"),
porque forman parte de la definicion del pipeline y no de la configuracion del proyecto; el
valor se rellena en el panel de ejecucion, en la programacion y en cada prompt de la cola del
planificador.

---

## Ejecuciones programadas y planificador

`SchedulerBackgroundService` revisa cada 30 s los `ProjectSchedules` vencidos y lanza el
pipeline. El input de cada corrida se decide asi:

- Si el schedule tiene `UsePromptQueue` (checkbox "usar planificador"), consume el siguiente
  `PlannedPrompt` pendiente de la cola del proyecto (por `OrderIndex`) y lo usa como input.
- Si la cola esta vacia, cae al `UserInput` estatico del schedule.
- Con `AutoPlanTopics` (checkbox "tematicas automaticas", requiere la cola) el scheduler llama a
  `PromptPlannerService.GenerateAutoAsync` cada vez que la cola se queda sin pendientes —al gastar
  la ultima, o al arrancar una corrida con la cola vacia—. El modelo recibe el contexto del proyecto
  y el historial de todas las ejecuciones completadas (prompt + resumen, hasta 300) ademas de lo que
  ya esta en la cola, y genera 10 tematicas nuevas que se anaden al final. Si falla (sin API Key...)
  solo se registra y la ejecucion sigue su camino habitual; si el proyecto tiene Telegram, se avisa
  con la lista de temas.
- Si el pipeline tiene un **motor de tematicas** (otro pipeline que las aporta), manda sobre
  `AutoPlanTopics`: ver [MOTOR_TEMATICAS.md](MOTOR_TEMATICAS.md).

Cuando el proyecto declara variables, una ejecucion planificada no es solo un prompt: cada
`PlannedPrompt` guarda tambien el valor de esas variables (`PlannedPrompts.VariablesJson`).
`PromptPlannerService` se las pide al modelo en la misma llamada que los prompts —el contrato
de ida y vuelta vive en `PlannerSchema`, que describe cada variable (nombre y descripcion) y lee
la respuesta quedandose solo con las claves declaradas—. Asi el valor y el prompt de cada
corrida salen coherentes entre si. Si el modelo ignora el esquema y devuelve la lista de cadenas de siempre, los
prompts se guardan igual y sin valores. En la cola del planificador cada prompt pendiente
muestra sus variables y se pueden corregir a mano antes de que le toque el turno.

El generador de la cola es un **buscador de tematicas**: el usuario escribe sobre que quiere
las proximas ejecuciones ("Halloween") y cuantos temas (5), y `PromptPlannerService.GenerateAsync`
le pide al modelo que piense muchas ideas dentro de eso, se quede con las N mejores —concretas
y distintas entre si— y dedique una ejecucion a cada una. Cada `PlannedPrompt` guarda el titulo
corto del tema (`Topic`, campo `tema` del contrato de `PlannerSchema`), que la cola muestra como
cabecera y se puede renombrar, y en `Content` la descripcion de esa ejecucion. Si el pipeline
tiene una variable para la tematica, su valor es ese mismo tema. El prompt deja claro que cada
ejecucion produce **una sola pieza**: pedir "tematicas" es trabajo del planificador, asi que el
prompt de una ejecucion nunca le pide al pipeline varias tematicas o publicaciones (antes una
peticion como "creame tematicas de Halloween" acababa copiada como "Genera 5 tematicas..." en
cada una). Para no gastar ejecuciones en
lo mismo, al modelo se le pasan la fecha de hoy (peticiones de temporada) y los temas que ya
estan en la cola —salvo que se vayan a reemplazar— o se han usado hace poco (las 30 ultimas
ejecuciones planificadas gastadas).

En la interfaz el planificador es una ventana (`ThemePlanner.razor`) que se abre con el
boton "Planificador" de la barra del canvas (junto a "Sub-proyecto"). A la izquierda se
elige de donde salen los temas (con IA, motor o a mano) y a la derecha estan la cola, los
temas usados y las ultimas ejecuciones. Cada tema pendiente lleva, si hay programacion
activa consumiendo la cola, la fecha estimada en que se lanzara. Las fechas las proyecta `GET /api/projects/{projectId}/schedule/upcoming`, que encadena
`SchedulerBackgroundService.ComputeNextRun` sobre su propio resultado.

### Ejecuciones planificadas a mano (con ayuda de la IA)

La cola no depende del generador: en "A mano" hay un formulario donde el usuario escribe a mano el prompt y el valor de cada variable, y lo
guarda con "Añadir a la cola" (al final, como una ejecucion pendiente mas) o con
"Añadir y ejecutar", que ademas la lanza en el momento sin esperar al cron.

Dentro de ese formulario esta el asistente: el usuario cuenta la idea en una linea y
`POST /api/projects/{projectId}/planned-prompts/draft` devuelve el prompt redactado y el
valor propuesto para las variables **sin guardar nada**, para que lo revise antes de
anadirlo. Lo resuelve `PromptPlannerService.DraftAsync` con el mismo contrato de
`PlannerSchema` que la generacion en lote, pero pidiendo una sola ejecucion; el borrador
que el usuario ya tenga escrito viaja en la peticion para pulirlo en vez de tirarlo, y
los valores de variable que haya fijado a mano se le declaran intocables al modelo (y
tampoco se pisan al volver la propuesta).

Cuando el planificador esta activo pero **no queda ningun prompt** (cola vacia y sin
`UserInput`), el scheduler no ejecuta el pipeline con un prompt vacio: crea una correlacion
Telegram en estado `awaiting_planning` (asociada al proyecto, sin ejecucion) y envia un mensaje
al chat del proyecto pidiendo una nueva planificacion. La respuesta del usuario se procesa en
`TelegramUpdateHandler`, que toma la respuesta como la tematica y busca los temas con
`PromptPlannerService` (o, si no hay API Key, toma cada linea como un prompt), los encola como
`PlannedPrompt` para las proximas corridas y contesta con la lista de temas elegidos.
Solo se abre una peticion por proyecto a la vez; si sigue sin respuesta, cada corrida que se
salta por eso repite el aviso en el chat (se puede citar cualquiera de los mensajes).

`ProjectSchedules.LastRunAt` solo cambia cuando la programacion crea una ejecucion. Si tocaba
ejecutar y no se creo ninguna (cola vacia, pipeline sin modulo de Inicio...), se guardan
`LastSkippedAt` y `LastSkipReason`, que Ajustes > Programacion muestra como "Ultima omitida".

### Correlacion de respuestas: dos pipelines en el mismo chat

Varios pipelines pueden estar esperando respuesta en el mismo chat a la vez. Para que una
respuesta no se aplique a la interaccion equivocada, cada correlacion lleva un `Token` corto
(8 hex) y, cuando se envia, se guarda el `BotMessageId` del mensaje. `TelegramUpdateHandler`
atribuye cada update por orden de fiabilidad (`ResolveCorrelationAsync`):

1. **Token del boton** — el `callback_data` es `accion|token|payload` (`TelegramCallback`),
   asi que una pulsacion siempre resuelve SU interaccion. Si esa interaccion ya esta cerrada,
   el update se ignora (antes caia en la mas antigua del chat).
2. **Mensaje citado** — `reply_to_message.message_id` contra el `BotMessageId` guardado.
   Si la pregunta no cabia en un mensaje (4096 caracteres, limite de Telegram), se envia en
   varios (`TelegramService.SplitText`) con los botones en el ultimo; citar cualquiera de los
   anteriores tambien vale (`PreviousPartIds`).
3. **Hilo** — `message_thread_id` contra el `MessageThreadId` de la ejecucion.
4. **Unica interaccion abierta** — comportamiento clasico cuando no hay ambiguedad posible.

Si quedan varias abiertas y el mensaje no trae ninguna pista, **no se adivina**: el texto se
guarda en `TelegramPendingReplies` (uno por chat) y el bot pregunta con botones `pick|token` a
cual corresponde; al elegir, el texto pendiente se procesa como si hubiera citado ese mensaje.
Al atender una interaccion se retira su teclado (`editMessageReplyMarkup`) para que nadie pulse
botones de una pregunta ya cerrada.

**Hilos (forum topics).** Si el chat es un supergrupo con "Temas" activados y el bot puede
crearlos (`getChat.is_forum` + `createForumTopic`), cada ejecucion abre su propio hilo y todos
sus mensajes —preguntas, medios, ediciones, avisos— viajan con `message_thread_id`. El hilo se
cierra al terminar la ejecucion (`Completed`, `Failed` o abortada). Si el chat no admite temas,
todo sigue funcionando por token/cita y los mensajes se etiquetan con `#TOKEN · Proyecto · Paso`
para que el usuario sepa a que esta respondiendo.

### Botones de control de la interaccion (Telegram)

Cuando un nodo `Interaction` pausa el pipeline ("Revisa el contenido y confirma."), el mensaje
enviado al chat incluye los botones **Continuar**, **Abortar**, **Reiniciar**, **Editar** y
**Siguiente ejecución** (`ControlOptionsFor`, con el token de la interaccion en cada boton).
Al pulsar **Siguiente ejecución** (`next_execution`),
`TelegramUpdateHandler` cancela la ejecucion actual como "cancelado por usuario"
(`AbortFromInteractionAsync`, estado `Cancelled`) y lanza de inmediato la siguiente tematica:
consume el siguiente `PlannedPrompt` pendiente del proyecto y arranca una nueva ejecucion con el.
Si la cola esta vacia, reutiliza el flujo `awaiting_planning` para pedir una nueva planificacion.

---

## Editor de pipelines: deshacer

`PipelineCanvas` guarda una pila de acciones deshacibles (boton "Deshacer" en la
barra y Ctrl+Z / Cmd+Z, que el listener de `pipeline-editor.js` ignora mientras
se escribe en un campo). Cubre lo que se pierde por accidente: borrar un nodo, y
borrar o crear una conexion. Mover nodos queda fuera a proposito, porque cada
arrastre llenaria la pila y taparia lo que interesa recuperar.

El borrado de un nodo **no se manda al servidor de inmediato**. El nodo se oculta
del canvas (`_hiddenModuleIds`, que `VisibleModules` filtra al repintar) y la
llamada real se confirma pasados 12 segundos, o antes si el usuario hace
cualquier otra cosa que guarde el grafo, o al salir del editor. Mientras espera
no se ha destruido nada, asi que deshacer devuelve el nodo tal cual estaba, con
su configuracion, sus archivos y sus conexiones.

Ese aplazamiento no es un adorno: `DELETE /api/projects/{id}/modules/{moduleId}`
arrastra en cascada las conexiones, los archivos del nodo y sus StepExecutions.
Recrear el nodo despues daria otro id y perderia los archivos subidos, asi que un
"deshacer" que borrase primero y recrease despues estaria mintiendo.

Mientras el borrado espera tampoco se guarda el grafo, y se cancela el guardado
con retardo que hubiera en vuelo. Si se recarga la pagina en ese hueco, el nodo
sigue intacto con sus conexiones: es el fallo mas benigno posible para algo que
se acaba de borrar sin querer.

## Editor de pipelines: exportar a JSON

El boton **Exportar pipeline** de la barra del canvas (junto a "Planificador")
vuelca el pipeline entero a un JSON y lo ofrece para copiar al portapapeles o
descargar como `pipeline-<proyecto>-<fecha>.json`.

No es el formato interno del grafo ni sirve para reimportar: es un volcado
pensado para leerse **fuera** del editor (pegarselo a otra persona o a un
asistente y que entienda de que pipeline hablamos). Por eso las claves van en
castellano, cada nodo se cita por su nombre visible ademas de por su id, las
conexiones nombran nodo y puerto, y hay un `resumen` con el flujo en texto, los
nodos de entrada y finales, y el orden topologico en que se recorreria el grafo.

Contenido: proyecto (nombre, descripcion y contexto), nodos (tipo, proveedor,
modelo, posicion, puertos, configuracion efectiva, reglas activas, salidas del
orquestador, sub-proyecto y archivos de los nodos `FileUpload`/`FileDirectory`),
conexiones con su contrato de formato, reglas del tenant y programacion.

La configuracion que se exporta es la **efectiva**: lo guardado en el servidor
mas lo que el inspector haya cambiado y aun no se haya recargado. Las claves que
suenan a secreto (`token`, `apiKey`, `secret`, `password`, ...) salen tapadas:
el fichero esta hecho para compartirse.

Donde vive: `PipelineExporter` (`Client/Models/PipelineExport.cs`) decide la
forma del JSON; `PipelineCanvas` reune los datos que ya tiene resueltos y
`pipelineEditor.downloadText` guarda el fichero desde el navegador.

## Historial: exportar el log de una ejecucion

Cada tarjeta del historial lleva un boton **Exportar** junto a "Ver detalle" que
descarga un `.txt` con la ejecucion entera:
`log-ejecucion-<proyecto>-<fecha>-<id corto>.txt`.

Contenido, en este orden: cabecera (proyecto, id de ejecucion, estado, inicio,
fin, duracion, coste estimado y workspace), prompt, variables, cada paso con su
estado, tiempos, coste, entrada, salida, error y archivos, los logs que guardo
el servidor para esa ejecucion y el feedback recibido. No se recorta nada: el
fichero es para leer la ejecucion fuera de la app (adjuntarla a una incidencia o
pegarsela a un modelo), no el resumen que ya ensena la tarjeta.

Se exporta desde el historial sin abrir el detalle, asi que el boton pide el
detalle (`GET /api/executions/{id}`) y los logs (`GET /api/executions/{id}/logs`)
al pulsarlo; el feedback sale del que la pagina ya tiene cargado del proyecto.

Donde vive: `ExecutionLogExporter` (`Client/Models/ExecutionLogExport.cs`) escribe
el texto, `ProjectDetail.ExportExecutionLog` reune los datos y, igual que el
export del pipeline, `pipelineEditor.downloadText` guarda el fichero.

## Modulos soportados

| Tipo          | Handler                    | Descripcion breve                                          |
|---------------|----------------------------|------------------------------------------------------------|
| Start         | StartModuleHandler         | Punto de entrada; inyecta el input del usuario al grafo    |
| StaticText    | StaticTextModuleHandler    | Emite texto estatico configurado en el modulo              |
| FileUpload    | FileUploadModuleHandler    | Pasa archivos adjuntos al modulo como salida               |
| FileDirectory | FileDirectoryModuleHandler | Publica un directorio de ficheros y emite su indice (ver seccion propia) |
| Text          | TextModuleHandler          | Genera texto con un proveedor LLM                          |
| Image         | ImageModuleHandler         | Genera imagenes con un proveedor de imagen; con varias salidas hace una llamada por imagen (ver seccion propia) |
| Audio         | AudioModuleHandler         | Texto a voz (OpenAI); con el texto repartido en tomas genera un audio por toma (ver seccion propia) |
| Video         | VideoModuleHandler         | Anima imagenes: un clip por imagen de entrada, con las llamadas en paralelo (ver seccion propia) |
| VideoAssembly | VideoAssemblyModuleHandler | Une varios clips en un unico MP4 con ffmpeg; con voz en off la pone de pista y ajusta el video a su duracion (modulo de sistema, sin coste) |
| Transcription | TranscriptionModuleHandler | Transcribe audio a texto (OpenAI), opcionalmente con marcas de tiempo |
| Embeddings    | EmbeddingsModuleHandler    | Genera embeddings de texto via proveedor                   |
| Scene         | SceneModuleHandler         | Agrupa campos estaticos y puertos en un objeto de escena   |
| Orchestrator  | OrchestratorModuleHandler  | Planifica salidas dinamicas y las enruta a nodos hijo; en modo loop, N partes segun la duracion de la entrada |
| Coordinator   | CoordinatorModuleHandler   | Combina y resume resultados de ramas anteriores            |
| Interaction   | InteractionModuleHandler   | Pausa el pipeline y espera respuesta humana (Telegram/WA)  |
| Checkpoint    | CheckpointModuleHandler    | Pausa para revision humana antes de continuar              |
| Conditional   | ConditionalModuleHandler   | Evalua una condicion escrita y elige por que rama continua |
| Design        | DesignModuleHandler        | Genera disenos via proveedor grafico (Canva, etc.)         |
| Publish       | PublishModuleHandler       | Publica contenido en Instagram, TikTok, Pinterest o Threads via Buffer API |
| ShopifyBlog   | ShopifyBlogModuleHandler   | Publica un articulo de blog en Shopify (titulo, cuerpo, extracto, slug, SEO e imagen destacada via `input_image`, que se sube a Shopify con `stagedUploadsCreate` y requiere el scope `write_files`). El cuerpo acepta HTML con CSS (inline o `<style>`): si el contenido contiene cualquier etiqueta HTML se envia intacto sin escapar; el texto plano se convierte en parrafos. Publica **visible** por defecto (desmarcar "Publicar" en el nodo lo deja como borrador). Devuelve en la salida y en `metadata` la URL del articulo en el admin (`adminUrl`, sirve para borradores) y la URL publica de la tienda (`publicUrl`). Con `mode=update` modifica un articulo existente: la conexion de entrada debe tener un formato con el campo `url` (`ShopifyUpdateFormat`) y el articulo sale de ese campo del JSON de entrada; solo los campos con valor, conserva handle y estado de publicacion, y guarda la version anterior como archivo de la ejecucion |
| SearchConsole | SearchConsoleModuleHandler | Descarga datos de Search Analytics de Google Search Console (clics, impresiones, CTR, posicion) con los parametros del modulo (ver seccion propia) |
| SocialStats | SocialStatsModuleHandler | Rendimiento en Buffer de lo publicado en los ultimos 30 dias, con su tema (ver [ESTADISTICAS_BUFFER.md](ESTADISTICAS_BUFFER.md)) |
| AmazonSeller  | AmazonSellerModuleHandler  | Consulta o actualiza la cuenta de Amazon Seller con la Selling Partner API; la operacion es el modelo del modulo (ver seccion propia) |
| Shopify       | ShopifyModuleHandler       | Ejecuta en orden la lista de acciones de Shopify (JSON) que recibe por la entrada, segun las permitidas en el modulo (ver seccion propia) |

### Configuracion de un modulo: crear y editar

Crear un modulo y editarlo en la pagina Modulos ofrecen lo mismo. La
configuracion vive en `ModuleConfigDraft` (lee el JSON guardado y lo vuelve a
escribir) y se edita con un unico formulario, `ModuleConfigForm`, que usan el paso
de resumen del alta y la pestana Configuracion del editor. Antes eran dos copias
y se habian separado: al editar faltaban campos del alta y al guardar se perdia
el numero de imagenes de gpt-image.

En el editor se cambian tambien el proveedor, el tipo y el modelo (pestana
Modelo). El tipo solo si el modulo no se usa en ningun pipeline: cambia sus
entradas y salidas y dejaria colgadas las conexiones. Al cambiar de proveedor se
preselecciona su API key si solo hay una, y se conserva lo que siga teniendo
sentido (el system prompt de un texto que pasa de OpenAI a Anthropic).

**Al guardar no se pierde lo que el formulario no muestra.** Cada tipo declara las
claves que gestiona (`ModuleConfigDraft.ManagedKeys`); esas se reescriben y el
resto de las que tuviera el modulo se conservan. Si cambian el proveedor o el
tipo, las claves anteriores se descartan, porque ya no significan nada. El popup
"Editar nodo" del pipeline (`ModuleConfigEditor`) sigue la misma regla: antes
reconstruia el JSON desde cero y guardar un nodo de video, transcripcion o
embeddings le borraba la configuracion entera.

**Configuracion del modulo y del nodo.** Al ejecutar, la configuracion de un
nodo (`ProjectModule.Configuration`) va por encima de la del modulo
(`GraphPipelineExecutor.MergeConfiguration`), salvo en las claves que solo se
editan en el modulo: prompts, voz y sus ajustes, tamano y calidad de imagen,
opciones de video, busqueda web... (`ModuleConfigKeys`). Esas salen siempre del
modulo. Antes, al anadir un modulo a un pipeline se copiaba toda su configuracion
en el nodo, y esa copia ganaba a los cambios posteriores del modulo (se elegia
otra voz y el nodo seguia con la de antes). Ahora el nodo solo recibe lo suyo
(`n`, `numberOfImages`, `sceneCount`, que son sus salidas en el canvas), las
respuestas de la API no devuelven las copias viejas de los nodos antiguos y el
export del pipeline muestra la configuracion con la que se ejecuta (modulo mas
nodo).

Tras guardar en "Editar nodo", el canvas repinta las tarjetas si cambio el
nombre o el modelo de algun nodo (`PipelineCanvas.NodeLabels`). Antes solo
repintaba al cambiar el numero de nodos o de conexiones, y la tarjeta seguia
mostrando el modelo anterior hasta recargar la pagina.

### Modulo Search Console (Search Analytics)

Fuente de datos de la web: no tiene entradas y emite por `output_text` el
resultado de `searchAnalytics.query` de la API de Google Search Console. Pensado
para alimentar un modulo de Texto (p. ej. proponer articulos a partir de las
consultas con muchas impresiones y posicion 8-20).

- **Credencial**: API key del proveedor `SearchConsole`, cuyo valor es el JSON
  completo de una cuenta de servicio de Google Cloud (con la "Google Search
  Console API" habilitada). La cuenta (`client_email`) tiene que estar anadida
  como usuario de la propiedad en Search Console. `SearchConsoleService` firma un
  JWT RS256 con su `private_key`, lo cambia por un access token (scope
  `webmasters.readonly`, cacheado ~55 min) y llama a la API; no usa la libreria
  de Google.
- **Creacion**: pagina Modulos -> proveedor "Google Search Console", tipo
  "Datos de busqueda", modelo `search-analytics`. Los parametros se editan con
  `SearchConsoleConfigEditor` (al crear, en "Configurar" y en "Editar nodo"). El
  boton "Cargar propiedades" usa `GET /api/search-console/sites?apiKeyId=...`, que
  ademas sirve para comprobar que la credencial funciona.
- **Parametros** (config del modulo, todos admiten `{{variables}}`): `siteUrl`
  (`sc-domain:dominio.com` o URL con barra final), `dateRange` (`last7`,
  `last28`, `last90`, `last180`, `last365`, `last16months` o `custom` con
  `startDate`/`endDate` AAAA-MM-DD), `dimensions` (query, page, country, device,
  date, searchAppearance), `searchType`, `filters` (uno por linea:
  `dimension operador valor`, se combinan con AND), `rowLimit` (1-25000),
  `startRow`, `aggregationType`, `dataState` (`final` o `all`). Los presets
  terminan 3 dias antes de hoy con `final` (datos cerrados) y 1 dia antes con
  `all`.
- **Post-proceso** (sobre las filas ya descargadas, la API no lo ofrece):
  `minImpressions`, `minClicks`, `minPosition`, `maxPosition` y `orderBy`.
- **Salida**: `outputFormat` `table` (tabla markdown con resumen, la mas util para
  un LLM), `json` o `csv`. Si se llega al limite de filas se avisa en el log.

La logica de parametros, fechas, filtros y formato vive en
`SearchAnalyticsQuery` (sin red) y esta cubierta por
`Server.Tests/SearchConsole`.

### Modulo Amazon Seller (Selling Partner API)

Un unico tipo de modulo, `AmazonSeller`, con una **operacion por "modelo"**: en
el asistente se elige el proveedor "Amazon Seller", el tipo y despues la
operacion como si fuera un modelo. Asi cada operacion tiene su tarjeta sin
duplicar handler.

| Operacion (modelo) | API | Que hace | Entrada (opcional) |
|---|---|---|---|
| `amazon-orders` | Orders v2026-01-01 `searchOrders` | Pedidos con estado, canal FBA/FBM, total y productos | - |
| `amazon-inventory` | FBA Inventory v1 | Stock por SKU: disponible, entrante, reservado, no vendible | SKUs |
| `amazon-catalog` | Catalog Items v2022-04-01 | Busqueda por palabras clave o ASIN/EAN/UPC/SKU: titulo, marca, categoria, ranking, imagen | Palabras clave o identificadores |
| `amazon-offers` | Product Pricing v0 `getItemOffersBatch` | Ofertas, precio mas bajo, Buy Box y si es tuya | ASINs |
| `amazon-listings` | Listings Items v2021-08-01 `searchListingsItems` | Tus listings: estado, precio, stock FBM, problemas | SKUs |
| `amazon-fees` | Product Fees v0 `getMyFeesEstimates` | Comision y tarifa FBA a un precio, y lo que queda | ASINs |
| `amazon-finances` | Finances v2024-06-19 `listTransactions` | Transacciones con totales por tipo (max. 180 dias) | - |
| `amazon-reports` | Reports v2021-06-30 | Pide el informe, sondea hasta `DONE`, descarga (GZIP) y adjunta el documento | - |
| `amazon-listing-update` | Listings Items v2021-08-01 `patchListingsItem` | Cambia precio, stock FBM, titulo, bullets, descripcion o terminos de busqueda | JSON de cambios |
| `amazon-review-request` | Solicitations v1 | Solicita resena y valoracion de los pedidos | IDs de pedido |

- **Credencial**: API key del proveedor `AmazonSeller` con un JSON
  `{"clientId","clientSecret","refreshToken","sellerId"}` (acepta tambien
  snake_case). Es una app privada de Seller Central (Apps y servicios >
  Desarrollar apps) autorizada por el propio vendedor. `sellerId` solo hace falta
  para Listings y para buscar en el catalogo por SKU. Desde 2023 la SP-API no
  pide firma AWS: `AmazonSellerService` cambia el refresh token por un access
  token de LWA (cacheado ~55 min) y lo manda en `x-amz-access-token`. La app
  necesita los roles de cada API que se use; un 403 lo explica en el error.
- **Region**: sale del marketplace (`marketplace`, codigo de pais o id; por
  defecto `ES`). Europa, Norteamerica y Lejano Oriente tienen endpoint propio.
  `sandbox=true` usa el sandbox de Amazon.
- **Nodo**: fuente de datos con un puerto de entrada opcional `input_data`. Sin
  nada conectado arranca solo; conectado, espera y usa el texto recibido segun
  la operacion: ASINs (se extraen con expresion regular), IDs de pedido
  (`123-1234567-1234567`), SKUs (uno por linea o JSON), palabras clave (primera
  linea) o, en "Actualizar listing", un JSON (objeto o lista, tambien dentro de
  un bloque ```json```) con `sku`, `price`, `quantity`, `title`, `bullets`,
  `description` y `searchTerms` que manda sobre la configuracion. Asi se
  encadena Pedidos -> Solicitar resena o Texto (copy) -> Actualizar listing.
- **Parametros comunes**: `outputFormat` (`table`, `json`, `csv`), `maxResults`
  (1-1000; por defecto 100, 20 en catalogo/ofertas/tarifas y 200 en informes),
  `days` o `startDate`/`endDate` (AAAA-MM-DD) para pedidos, finanzas e informes.
  El resto depende de la operacion (`orderStatuses`, `fulfilledBy`,
  `identifierType`, `keywords`, `identifiers`, `itemCondition`, `price`,
  `fulfilledByAmazon`, `reportType`, `reportOptions` clave=valor por linea,
  `reportTimeout` en minutos, `sku`, `productType`...). Todos admiten
  `{{variables}}`.
- **Escritura segura**: las dos operaciones que cambian la cuenta van en modo
  prueba salvo que se marque `applyChanges`. "Actualizar listing" manda
  `mode=VALIDATION_PREVIEW` (Amazon valida y devuelve los problemas sin
  publicar) y "Solicitar resena" solo consulta
  `getSolicitationActionsForOrder`. Si falta `productType` se lee del listing
  actual.
- **Limites de Amazon**: los 429/5xx se reintentan con espera exponencial (o
  `Retry-After`). `searchOrders` admite muy pocas llamadas, asi que se piden
  paginas de 100 y como mucho 10 por ejecucion; si quedan resultados se avisa en
  el log. Las solicitudes de resena se espacian 1 s.
- **Informes**: la salida lleva las primeras `maxResults` filas como tabla (el
  de ventas y trafico se resume por ASIN, ordenado por ventas) y el documento
  completo queda como archivo de la ejecucion. Los informes planos en Latin-1 se
  detectan y se leen bien.

Codigo en `Server/Services/AmazonSeller/`: `AmazonSellerConfig` (parametros y
validacion), `AmazonSellerRequests` (rutas y cuerpos), `AmazonSellerParsers`
(respuestas a filas), `AmazonSellerRunner` (paginacion, sondeo, flujo de cada
operacion) y `AmazonSellerService` (HTTP, token, reintentos). Cliente en
`AmazonSellerConfig` y `AmazonSellerConfigEditor`. Tests en
`Server.Tests/AmazonSeller`. La tabla de resultados (`ResultTable`, en
`Server/Services/Common/`) es comun con el modulo Shopify.

### Modulo Shopify (Admin GraphQL API)

Un unico modulo, `Shopify` (modelo `shopify-acciones`), para todo lo que se hace
en la tienda. No decide nada: recibe por su entrada `input_data` (obligatoria)
una **lista de acciones en JSON**, normalmente escrita por un modulo de Texto, y
las ejecuta una a una en orden:

```json
{
  "acciones": [
    { "accion": "productos.buscar",    "parametros": { "query": "tag:verano", "max": 20 } },
    { "accion": "producto.actualizar", "parametros": { "handle": "taza", "precio": 12.90 } }
  ]
}
```

| Accion | Grupo | Que hace | Permisos (scopes) |
|---|---|---|---|
| `productos.buscar` | lectura | Productos: estado, precio, stock, variantes, etiquetas, URL | `read_products` |
| `pedidos.buscar` | lectura | Pedidos del periodo: cliente, pago, envio, total, productos | `read_orders` |
| `clientes.buscar` | lectura | Clientes: email, pedidos, gasto, pais, etiquetas | `read_customers` |
| `inventario.consultar` | lectura | Stock por variante y SKU, con aviso de agotados y stock bajo | `read_products`, `read_inventory` |
| `colecciones.listar` | lectura | Colecciones y numero de productos | `read_products` |
| `ventas.resumen` | lectura | Ingresos, ticket medio, descuentos y reembolsos, por producto o por dia | `read_orders` |
| `blogs.listar` | blog | Blogs de la tienda | `read_content` |
| `producto.crear` | escritura | Crea un producto (borrador por defecto) | `write_products` |
| `producto.actualizar` | escritura | Cambia campos de un producto; precio por SKU o en todas las variantes | `write_products` |
| `descuento.crear` | escritura | Codigo de descuento (porcentaje o importe) para todo el pedido | `write_discounts` |
| `articulo.crear` | blog | Articulo de blog (borrador salvo `publicado`) | `write_content` |
| `articulo.modificar` | blog | Cambia campos de un articulo existente | `write_content` |
| `graphql.consulta` | avanzado | Consulta libre de la Admin API | los que pida |

- **Permisos**: la config `acciones` (ids separados por comas) dice cuales se
  pueden ejecutar. Sin la clave, solo las de lectura y `blogs.listar`. Si el
  JSON pide una no permitida, desconocida o con parametros no validos, **no se
  ejecuta ninguna**: el plan entero se valida antes (`ShopifyPlan`), con un error
  por paso. Como mucho 20 acciones por ejecucion. Una accion no recibe el
  resultado de la anterior.
- **Modo prueba**: sin `applyChanges` las acciones que cambian la tienda solo
  describen lo que harian (al actualizar un producto, el antes y el despues) y
  una mutacion en `graphql.consulta` no se ejecuta.
- **Errores**: con `onError=stop` (por defecto) el primer paso con error para
  los siguientes y el modulo falla; el informe de lo hecho va al log. Con
  `onError=continue` se ejecutan todos y el modulo termina con los errores en
  el informe.
- **Instrucciones para la IA**: `Server/Assets/Shopify/instrucciones.md`
  (recurso incrustado) explica el JSON y cada accion con sus parametros y un
  ejemplo; tiene una seccion `` ## `id` `` por accion. `TextModuleHandler`, si a
  su salida hay un modulo Shopify, anade al prompt la introduccion y solo las
  secciones de las acciones que ese modulo permite (`ShopifyInstructions.For`).
  En el formulario del modulo se ven en solo lectura. Al anadir una accion hay
  que anadir su seccion: un test comprueba que el .md y el catalogo coinciden.
- **Formato de la conexion**: obligatorio en la entrada; tiene que ser un objeto
  con `acciones` en el primer nivel (`ShopifyInstructions.HasActionsField`). El
  editor del pipeline lo rellena solo con las acciones permitidas
  (`ShopifyInstructions.Format`), no deja quitarlo y el inspector del nodo avisa
  si falta. Sin el, el modulo falla sin ejecutar nada.
- **Credencial**: una conexion de Shopify (`connectionId` o la del proyecto).
  `ShopifyService.OpenSessionAsync` pide el token una vez y devuelve una
  `ShopifyAdminSession` (Admin API `2026-10`, reintentos ante `THROTTLED`, 429 y
  5xx). Las acciones del blog usan los mismos metodos que el nodo Shopify Blog
  (`ShopifyBlogGateway`), que sigue existiendo para los pipelines que lo usan.
- **Salida**: `outputFormat=table` (un apartado por paso con su tabla) o `json`
  (un objeto con `pasos`: accion, estado, error, avisos y resultado).
- **Endpoints**: `GET /api/shopify-module/spec?acciones=...` devuelve el
  catalogo de acciones, las instrucciones y el formato para esas acciones;
  `GET /api/shopify-connections/{id}/check` comprueba la conexion y sus scopes.

Codigo en `Server/Services/ShopifyStore/`: `ShopifyActions` (catalogo,
permisos) y `ShopifyPlan` (lectura y validacion del JSON),
`ShopifyInstructions` (.md y formato), `ShopifyPlanExecutor` (orden, modo
prueba, errores, informe), `ShopifyBlogGateway` (blog) y, por debajo, las
operaciones de tienda: `ShopifyStoreConfig` (parametros), `ShopifyStoreQueries`
(GraphQL), `ShopifyStoreParsers`, `ShopifyStoreRunner` y `ShopifyAdminSession`.
Handler `ShopifyModuleHandler`. Cliente en `ShopifyStoreConfig` y
`ShopifyStoreConfigEditor`. Tests en `Server.Tests/ShopifyStore`.

### Modulo Imagen: varias imagenes son varias llamadas

Para las APIs de imagen (OpenAI, Gemini, Grok, Leonardo) el parametro `n` son
**muestras del mismo prompt**, no partes distintas: las n imagenes se generan de
forma independiente y todas reciben el prompt entero. Pedir `n=2` sobre un texto
que describe dos slides devuelve dos veces la misma composicion con las dos
slides dentro. El modelo no sabe que esta generando dos ni recuerda la anterior.

Por eso un modulo de imagen con varias salidas (`output_image_1`,
`output_image_2`, ...) **no** pide un lote: reparte el texto de entrada y hace
**una llamada por imagen**, cada una con `n=1`.

El contrato entre las dos puntas vive en `MultiImagePrompt`:

- **Quien escribe las partes**: `TextModuleHandler` mira si a su salida hay un
  modulo de imagen con mas de una salida y, si lo hay, antepone al prompt la
  instruccion de escribir un bloque por imagen separado por `===IMAGEN 1===`,
  `===IMAGEN 2===`, ... Se puede forzar con `imageCount` en la config del nodo
  de texto (util cuando entre medias hay otro modulo, porque solo se miran los
  destinos directos).
- **Quien las reparte**: `ImageModuleHandler` busca esas marcas en el texto que
  le llega. Lo anterior a la primera marca es **contexto comun** y se antepone a
  todas las imagenes; cada bloque posterior es el prompt de su imagen. Lo que
  entra por el mismo puerto sin marcas (el indice del modulo Directorio, por
  ejemplo) tambien es contexto comun, no una escena.

Cada llamada resuelve sus propias imagenes de referencia, asi que una parte
puede citar un fichero del directorio y la otra uno distinto; una URL repetida
se descarga una sola vez. Ya descargadas, las URLs del directorio se sustituyen
por el nombre del fichero antes de mandar el texto: el modelo no descarga nada,
la URL ocupa unos 130 de los 4000 caracteres del prompt y un modelo que dibuja
texto puede acabar pintandola.

**El orden importa**: la parte propia de la imagen va PRIMERO y el contexto
comun detras. El proveedor trunca por el final contra el limite del modelo, asi
que con el orden contrario el recorte se llevaba justo lo que diferencia una
imagen de otra y las N volvian a salir iguales. Ademas el modulo reparte el
presupuesto antes de llamar: descuenta lo que el proveedor va a anteponer (regla
de idioma, contexto del proyecto, `systemPrompt`) y, si no cabe todo, recorta el
**contexto comun** dejando la parte propia entera. Solo si la parte propia sola
ya pasa del limite se recorta ella, y queda avisado en el log.

El limite de cada modelo lo declara el catalogo (`PromptChars`, visible en la
pantalla de modelos); ver `docs/CATALOGO_MODELOS.md`.

Si el texto llega sin marcas no hay nada que repartir: se avisa en el log de la
ejecucion y se mantiene el comportamiento antiguo (una llamada con `n=N`, que
devolvera copias). Lo mismo si el numero de partes no coincide con el de
salidas: se generan las que caben y queda avisado.

El numero de imagenes se lee de `n`, `numberOfImages` o `sceneCount`, en ese
orden, con un tope de 20. `sceneCount` cuenta porque es la clave que decide
cuantos puertos de salida se pintan en el editor.

Cada puerto entrega **su** imagen: `output_image_2` propaga la segunda o no
propaga nada. No cae en "todas las imagenes", que era lo que hacia que un modulo
con una sola imagen la mandara por los dos puertos y pareciera haber generado
dos.

### Modulo Audio: texto a voz

Lo implementan OpenAI y ElevenLabs. El handler (`AudioModuleHandler`) no
distingue proveedor: reparte en tomas y pide una locucion por toma.

**OpenAI** (`OpenAiProvider` -> `POST /v1/audio/speech`, por HTTP directo porque
el SDK no expone `instructions`). La peticion la arma `OpenAiSpeech`, porque los
dos TTS no aceptan lo mismo:

- `tts-1` / `tts-1-hd`: se manda `speed` (0.25-4.0) y nunca `instructions`.
- `gpt-4o-mini-tts`: se manda `instructions` (campo "Instrucciones de voz",
  clave `voiceInstructions`: tono, acento, ritmo) y no `speed`, que ignora; si
  hay velocidad configurada se traduce a una indicacion de ritmo dentro de las
  instrucciones.

La voz (`voice`, por defecto `alloy`), la velocidad y las instrucciones se
eligen en la configuracion del modulo: tanto en la pagina Modulos como en el
popup "Editar nodo" del pipeline (`ModuleConfigEditor`). `ballad` y `verse`
solo existen en `gpt-4o-mini-tts`.

**ElevenLabs** (`ElevenLabsProvider` -> `POST /v1/text-to-speech/{voice_id}`,
cabecera `xi-api-key`, salida mp3). La peticion la arma `ElevenLabsSpeech`:

- `voice` guarda el **id** de la voz (va en la ruta) y `voiceName` su nombre,
  solo para mostrarlo. Sin voz se usa la predeterminada `ElevenLabsSpeech.DefaultVoice`.
- **Idioma y biblioteca.** Las voces de la cuenta (predeterminadas, clonadas y
  guardadas) son casi todas en ingles; las nativas de otros idiomas estan en la
  biblioteca publica. El formulario tiene un select de idioma (`voiceLanguage`,
  por defecto `es`) y `GET /api/elevenlabs/voices?apiKeyId&language` devuelve las
  de la cuenta mas las 100 mas usadas de la biblioteca en ese idioma
  (`GET /v1/shared-voices`). La muestra de cada voz es su `preview_url` y no
  gasta caracteres. De la biblioteca se usa la del idioma elegido
  (`verified_languages`, la del acento de la voz si hay varias), porque la
  general puede estar en otro idioma; trae el modelo con el que se grabo y, si
  no es el del modulo, el formulario avisa de que la voz puede sonar distinta
  (cada modelo la reproduce a su manera) y ofrece un boton para cambiar el
  modulo a ese modelo (`OnModelChange`: en el alta, en el editor de Modulos y en
  "Editar nodo", que muestra el modelo del nodo y lo aplica al guardar o
  duplicar). Solo lo ofrece si
  PixelAgents tiene ese modelo; muchas muestras estan grabadas con modelos de
  ElevenLabs que aqui no estan (Turbo v2.5, Flash v2...) y entonces solo lo
  informa. Se oye a traves de `GET /api/elevenlabs/voice-sample?url=`
  (`ApiClient.ElevenLabsSampleUrl`): Google Storage la entrega como `text/plain`,
  que Chrome reproduce pero Firefox y Safari no, y el endpoint la reenvia como
  `audio/mpeg` (cache 6 h, tope 5 MB). Solo acepta URLs https de
  `storage.googleapis.com/eleven-*` (`ElevenLabsSpeech.TryParseSampleUrl`) para no
  ser un proxy abierto.
- **Acento y estilo.** Dos selects mas filtran la biblioteca por acento
  (`voiceAccent`: argentino, peninsular, latino neutro, mexicano...) y por uso
  (`voiceUseCase`: narracion, anuncios, conversacional...). ElevenLabs no publica
  la lista de valores y los de su web no son los de la API, asi que el endpoint
  los saca de las 300 voces mas usadas del idioma (cacheadas 6 h por idioma, la
  biblioteca es comun a todas las cuentas) y los devuelve con su recuento; al
  elegir uno se vuelve a preguntar a ElevenLabs con ese valor exacto. Los nombres
  en castellano estan en `ElevenLabsVoiceConfig`; un valor sin traduccion se
  muestra tal cual.
- **Gratis o de pago.** El selector separa las voces que valen con el plan gratuito
  de ElevenLabs de las que no (`VoiceOptionResponse.NeedsPaidPlan`). Son de pago
  toda la biblioteca (por la API no entra en el plan gratuito, aunque la voz traiga
  `free_users_allowed`: eso solo vale en su web), sus copias en la cuenta y las
  clonadas. Son gratis las creadas con Voice Design y las predeterminadas, que
  ElevenLabs **retira el 31/12/2026**. Una voz con `rate` mayor que 1 lleva
  "x2 creditos" en su etiqueta.
- **Voces de la biblioteca.** La API no locuta con una voz que no este en la
  cuenta, asi que al elegir una se guarda tambien su dueno (`voiceOwner`). Si
  ElevenLabs responde `voice_not_found`, el proveedor busca primero si ya esta
  anadida con otro id (la copia guarda el original en `sharing.original_voice_id`,
  `ElevenLabsSpeech.FindAddedVoice`) y la usa; si no, la anade
  (`POST /v1/voices/add/{owner}/{voice}`, ocupa un hueco de voz del plan) y
  repite. Se hace al locutar y no al elegirla para que curiosear voces no llene
  la cuenta.
- **Que voz se uso.** Cada locucion deja en el log de la ejecucion el id de voz
  que se pidio a ElevenLabs (y si era una copia de la cuenta o se acaba de
  anadir) y su entrada del historial de ElevenLabs (`history-item-id`, si la
  manda), donde se ve el nombre de la voz. Es lo primero que mirar si la voz no
  suena a la elegida.
- `speed` (0.7-1.2, se acota), `stability`, `similarityBoost` y `style` (0-1)
  van en `voice_settings`. `eleven_v3` no admite velocidad y no se le manda.
- **Pausas.** Los saltos de linea del texto llegan como parrafos (antes el
  limpiador los convertia en espacios y la voz lo leia todo de un tiron). En
  Multilingual v2 y Flash/Turbo v2.5 cada cambio de bloque (linea en blanco)
  lleva ademas `<break time="0.5s" />` (`ElevenLabsSpeech.WithPauses`, como
  mucho 3); un salto de linea simple no, ya hace de pausa corta. Con una pausa
  por frase la locucion metia ruidos raros: ElevenLabs avisa de que muchas la
  vuelven inestable. Si el texto ya trae sus `break`, se deja tal cual. v3 y v4
  no entienden `break`; en ellos pausan el parrafo y la puntuacion.
- Limite por locucion segun el modelo (`ElevenLabsSpeech.MaxInputChars`: 10.000
  en v4 y Multilingual v2, 5.000 en v3, 40.000 en Flash v2.5). Pasado el limite
  la toma falla con el motivo, igual que en OpenAI: no se recorta.
- Coste por caracter con la tarifa de pago por uso de `PricingCatalog`; con un
  plan mensual el coste real es menor.

El formulario de ElevenLabs es `ElevenLabsVoiceEditor.razor` (con
`ElevenLabsVoiceConfig` para leer y escribir el JSON), el mismo en la pagina
Modulos y en el popup "Editar nodo". Avisa de cada cambio con `OnChange` (igual
que `SearchConsoleConfigEditor`): sin ese aviso el editor de la pagina Modulos no
se enteraba de que habia cambios y no dejaba guardar otra voz.

**Escuchar voz.** En los modulos de OpenAI, el boton "Escuchar voz"
(`VoicePreview.razor` -> `POST /api/voice-preview`) locuta una frase corta
(`SpeechPreview.Text`) con la voz, la velocidad, las instrucciones, el modelo y
la API key del formulario, aunque no esten guardados. No es una ejecucion: no se
guarda ni se anota coste, pero OpenAI la factura (fracciones de centimo). En
ElevenLabs no hay boton: cada voz trae su muestra gratis (`preview_url`).

**Un audio por toma.** Si el texto llega repartido con el mismo contrato que el
multi-imagen (marcas `===TOMA n===`, `===IMAGEN n===`... o el JSON de la
conexion), se hace una locucion por toma y se entregan en orden como
`voz_1.mp3`, `voz_2.mp3`... El texto anterior a la primera marca es contexto y
no se locuta. Sin marcas sale un unico `output.mp3`. Es lo que permite cuadrar
cada frase con su clip en el montaje: la duracion de cada toma es la de su
audio, no una estimacion.

**Si falla una toma, falla el modulo.** Al contrario que en Video: un hueco
correria las voces siguientes un clip hacia delante, y repetir una locucion
cuesta centimos.

**Limites y coste.** OpenAI admite 4096 caracteres por locucion; un texto mas
largo se rechaza con el motivo en vez de recortarse a mitad de frase. `tts-1`
factura por caracter (coste exacto). `gpt-4o-mini-tts` factura tokens de audio
que la respuesta no devuelve, asi que el coste es una estimacion por caracteres
(~900 caracteres por minuto de locucion, ~$0,015/min).

### Modulo Video: imagen -> video

El pipeline tipico es **N imagenes -> N clips -> un video**: un modulo de imagen
con varias salidas, un modulo Video que anima cada una y un modulo Montaje que
las pega. Estan separados a proposito: generar y montar fallan por motivos
distintos, y volver a montar no tiene que costar otra generacion.

**Una llamada por imagen, en paralelo.** Como en el modulo de imagen, cada clip
es una llamada con su propio prompt. La diferencia es que aqui van EN PARALELO
(hasta tres a la vez): un clip tarda minutos y el executor corta cada modulo a
los 10 minutos, asi que cinco clips en serie no caben en su presupuesto. El
limite de tres existe porque las colas de video son mucho mas estrechas que las
de imagen y lanzarlas todas a la vez es la forma segura de recibir un 429 en
todas.

**El prompt se reparte igual que en imagen.** Se reutiliza `MultiImagePrompt`:
el texto anterior a la primera marca es el contexto comun (estilo, camara,
ritmo) y se antepone a todos los clips; cada segmento `===IMAGEN n===` describe
el movimiento de SU imagen. Sin marcas, todos los clips comparten el mismo
prompt de movimiento.

**Modelos y opciones.** El modulo trabaja con los 36 modelos de video de la API
v2 de Leonardo (Motion, Veo, Kling, Seedance, Hailuo, Wan, LTX, FLUX Video,
Grok Imagine, Happy Horse y Gemini Omni; `POST /v2/generations`, con el
resultado en `GET /v1/generations/{id}`). Cada
uno admite cosas distintas, y su API rechaza con un 400 cualquier combinacion
que no este en su lista, asi que lo que se puede configurar vive en un solo
sitio, `VideoModelOptions`: duraciones (Kling de 3 a 15 s, Veo 4/6/8, Motion
fija en 5), resoluciones con sus formatos en pixeles (algunas con menos
duraciones: Veo hace 1080p y 4K solo a 8 s, Hailuo 2.3 Fast 1080p solo a 6 s),
audio (no tiene / opcional / siempre) y los extras que no todos aceptan
(prompt negativo, semilla, mejora de prompt, interpolacion, calidad). De ahi
sale todo:

- `LeonardoProvider.BuildVideoRequest` manda solo los campos que el modelo
  tiene (la duracion en Motion o el audio en Hailuo 2.3 serian un 400). La
  imagen de entrada va como fotograma inicial, salvo en Gemini Omni Flash, que no
  lo tiene y la recibe como imagen de referencia (`ImageAsReference`).
- La pantalla de modulos y el popup "Editar nodo" piden las opciones a
  `/api/models/video-options` y el formulario (`VideoModuleConfigEditor`) ofrece
  solo esas.
- El orquestador loop lee de ahi los segundos de cada clip.

Lo guardado en el modulo (`duration`, `resolution`, `aspectRatio`, `audio`,
`negativePrompt`, `seed`, `promptEnhance`, `frameInterpolation`,
`videoQuality`) se encaja siempre en el valor permitido mas cercano antes de
llamar (`VideoModelOptions.Resolve`; a igual distancia, la duracion corta), y
los modulos antiguos de Motion con `"RESOLUTION_480"` siguen valiendo. El
formato "auto" elige el de proporcion mas parecida a la imagen de entrada. El
audio va **apagado por defecto**: el clip suele ir bajo una locucion o una
musica, y el montaje solo conserva audio si todos los clips lo traen. Sin
prompt de movimiento se manda uno neutro, porque la v2 lo exige.

**Un clip fallido no tira los demas.** Si fallan algunos, se entregan los que
salieron y el hueco queda anotado en el log y en `metadata.failed`: el gasto de
los que si salieron ya esta hecho, y el montaje posterior saldria mas corto sin
que nada lo dijese. Solo si fallan todos falla el modulo.

**Coste.** El video cambia el orden de magnitud del gasto de un pipeline: se
factura por SEGUNDO generado, no por pieza; cinco clips de 8 s son 40 s, y entre
el modelo mas barato y el mas caro hay mas de un orden de magnitud. Leonardo
cobra en creditos y devuelve el gasto real de cada generacion (`apiCreditCost`,
o `cost` en dolares en el plan de pago por uso), asi que el coste que se apunta
en la ejecucion es ese (`LeonardoProvider.ReadSubmitCost`). La estimacion a
priori sale de `PricingCatalog.VideoRates`: tarifa por segundo por modelo y
resolucion, con y sin audio, orientativa porque Leonardo no publica el precio
por modelo. Con ella el alta de modulos ofrece un simulador de coste en el paso
de modelo (ver `CATALOGO_MODELOS.md`). Un modulo Checkpoint antes del nodo de
video permite aprobar el gasto antes de incurrirlo.

**Montaje.** `VideoAssembler` llama a ffmpeg con el FILTRO `concat`, no con el
demuxer: el demuxer es mas barato pero exige que todos los clips compartan
codec, resolucion, fps y SAR, y con entradas heterogeneas produce un fichero que
unos reproductores abren y otros no, sin dar error al generarlo. El audio solo
se conserva si TODOS los clips lo traen (el filtro exige el mismo numero de
streams en cada entrada). **ffmpeg se instala en la imagen Docker**; sin el, el
modulo de montaje falla con un error que lo dice.

**Montaje con voz en off.** El montaje tiene un segundo puerto, `input_audio`
("Voz"). Si llega la locucion (un audio, o `voz_1..voz_n` que se pegan en
orden) es la unica pista del video y manda en su duracion. Si los clips se
quedan cortos, tras unirlos se ralentizan todos por igual (`setpts`, factor
`voz / clips`, como mucho `VideoAssembler.MaxSlowdown` = x1,5; por debajo de un
0,5 % no se toca, es el relleno de los MP3). Lo que aun falte se cubre
congelando el ultimo fotograma (`tpad=stop_mode=clone`), y el resultado se corta
a la duracion de la voz (`-t`). Asi cubre los dos casos, clips mas largos y mas
cortos que la voz, y el log dice cuanto se recorto, ralentizo o congelo.
Ralentizar reparte el hueco por todo el video en vez de dejar el final quieto,
y mantiene la sincronia con los tramos del orquestador loop, que usa el mismo
factor (`VideoAssembler.SlowdownFor`). Un solo clip con
voz tambien pasa por ffmpeg. Si no se puede medir la voz se usa `-shortest`.

### Orquestador loop: partes segun la duracion

Cada clip de video dura lo que diga su modulo (Motion 2.0 siempre 5 s; el resto,
la duracion configurada, encajada por `VideoModelOptions.ResolveDuration`), asi
que una locucion de 39 s sobre tres clips de 5 s deja 24 s de voz sin imagen nueva. El modo loop del orquestador (`loopMode`,
casilla "Repetir las salidas segun la duracion"; logica en `LoopPlanner`)
calcula cuantas partes hacen falta en vez de dejarlas fijas:

1. **Duracion.** Mide con ffprobe el audio o video que llega por la entrada
   `input_narration` ("Locucion"): la voz en off. Varios ficheros se suman (las
   tomas de voz). Si no llega ninguno el modulo falla diciendolo; un audio que
   entre por "Instrucciones" no cuenta.
2. **Ritmo.** Lo marca un **modulo de duracion** (Audio, Video o Montaje;
   `IsDurationModule`) de dentro de su rectangulo de loop, el de video, con la
   duracion de clip que tenga configurada (la del paso manda sobre la del
   modulo, igual que al ejecutar); si hay varios, el de clip mas corto. Sin
   rectangulo, con el rectangulo vacio o sin ningun modulo de duracion dentro,
   el modulo falla. Si el de dentro no tiene duracion de clip (audio, montaje),
   `loopClipSeconds` ("Segundos por vuelta") la fija a mano. En el editor los
   modulos de duracion van marcados con un contorno discontinuo cian y un
   cronometro.
3. **Partes.** `N = techo((duracion - 0,25 s) / segundos por clip)`, tope 20. Los
   0,25 s absorben el relleno de los MP3; lo que quede lo cubre el montaje.
   Pasado el tope (20 clips de 5 s son 100 s) el log avisa de cuanto se
   ralentizaran los clips en el montaje, de si aun asi se congelara el final, y
   de que se evita acortando la voz en off o con clips mas largos.
4. **Tramos y locucion.** Cada parte cubre su tramo de tiempo: lo que dura un
   clip o, pasado el tope, lo que dura el clip ya ralentizado por el montaje
   (114,5 s de voz sobre 20 clips de 5 s: tramos de 5,725 s), para que el texto
   de cada parte siga cayendo bajo su imagen. Si a Locucion
   llega tambien texto (el de la voz en off), cada tramo recibe lo que se dice en el:
   exacto si trae marcas de tiempo (`[00:04.2 - 00:09.8] texto`, la salida del
   modulo de transcripcion con la casilla "Marcas de tiempo"), o repartido por
   proporcion de palabras si es el guion plano (para una voz sintetica se
   desvia poco). Si a Locucion solo llega el audio, el log avisa: la IA sabe los
   tramos pero no que se dice en cada uno, reparte las Instrucciones a ciegas y
   las imagenes no van con la voz.
5. **Plan.** Las salidas del orquestador son los CAMPOS de cada parte: en cada
   vuelta la IA escribe un valor por salida siguiendo su prompt. La IA
   devuelve `{"parts":[{"index":1,"output_1":"...","output_2":"..."}]}`; si no
   trae exactamente N partes con todos los campos se repite una vez con el
   error y, si sigue mal, el modulo falla.
6. **Reparto.** Cada salida emite sus N valores separados con `===TOMA n===`,
   el contrato de `MultiImagePrompt`.

**Rectangulo de loop (logica en `LoopFrames`).** Area de fondo propia de cada
orquestador loop que marca en el editor que modulos se repiten. No es un modulo:
se guarda en la configuracion del orquestador (`loopFrame`:
`{"x","y","w","h"}` en coordenadas del lienzo) y se crea y quita desde su
panel. Va unido al orquestador por su lado izquierdo, que pasa por la mitad del
nodo, con el orquestador a media altura; lo sigue al moverlo y se redimensiona
desde sus esquinas de la derecha (el alto, simetrico); no arrastra
a los modulos de dentro, solo los marca. Su unica salida es el puerto
`output_loop` ("Salida del loop") del orquestador, que el editor dibuja en el
borde del rectangulo.

- **Cuerpo.** Son los modulos cuya esquina superior izquierda cae dentro del
  rectangulo (la misma regla en el editor y en el servidor).
- **Ejecucion.** `ExecutionGraph.Build` llama a `LoopFrames.Wire`, que anota
  los miembros y los ultimos del cuerpo. Los miembros no arrancan hasta que el
  orquestador termina, aunque no reciban nada de el. El executor ejecuta cada
  miembro una vez por parte (`ExecuteLoopPartsAsync`): en la vuelta i recibe la
  toma i de los textos repartidos en N y el fichero i de las listas de N; lo que
  no viene repartido llega entero a todas las vueltas. Las vueltas van una a
  una, en orden, y cada una tiene su limite de 10 minutos.
- **Resultado.** Las N vueltas se juntan en el resultado del modulo: ficheros
  renombrados `p01_`, `p02_`... en orden y texto como tomas, para que el
  siguiente miembro lo vuelva a cortar igual. Si falla una vuelta falla el
  modulo diciendo cual; un modulo que se pausa no puede ir dentro.
- **Salida del loop.** No sale cuando termina el orquestador sino cuando ha
  terminado todo el cuerpo (`ExecutionGraph.DeliverLoopOutput`, una sola vez):
  entrega lo que produjeron los ultimos de dentro, los clips 1..N listos para el
  montaje. Reintentar un modulo del cuerpo reinicia tambien lo que cuelga de
  ella.
- El rectangulo fue antes un modulo de sistema ("Bucle", tipo `LoopFrame`):
  `SystemModuleCatalog.RemoveRetiredModulesAsync` lo borra al arrancar.

Pipeline tipico: guion -> Instrucciones del orquestador loop; guion -> texto de
voz -> TTS -> Locucion del orquestador (y el texto de voz tambien a Locucion).
Salidas del orquestador "Descripcion imagen" y "Movimiento", cada una con su
prompt. Dentro de su rectangulo: imagen -> video, con "Descripcion imagen" a la
imagen y "Movimiento" al prompt del video. La salida del loop va a Clips del
montaje y el TTS a su Voz.

### Modulo Transcripcion

`OpenAiProvider` -> `POST /v1/audio/transcriptions` (formulario en
`OpenAiTranscription`). Con la casilla `timestamps` se pide `verbose_json` con
frases y la salida es una por linea con su tramo, el formato que lee el
orquestador loop. Si el modelo rechaza ese formato se repite sin marcas y se
avisa (whisper-1 las da). Se transcribe el primer audio de la entrada; el coste
sale de los minutos medidos con la tarifa del catalogo.

### Modulo Subtitulos (palabra a palabra, estilo TikTok)

Tipo `Subtitles`, proveedor ElevenLabs, modelo `scribe_v2`
(`SubtitlesModuleHandler`). Entradas: `input_video` (obligatoria, normalmente la
salida del Montaje) e `input_text` (opcional, el texto de la voz en off). Salida
`output_video` con `video_subtitulado.mp4` y ademas `subtitulos.srt`.

La IA solo da los tiempos de cada palabra; las letras las pinta ffmpeg:

1. `SubtitleBurner.ExtractAudioAsync` saca el audio del video (mp3 mono).
2. `ElevenLabsTimings`: con texto, `POST /v1/forced-alignment` alinea ese texto
   con el audio (subtitulos con el texto exacto). El texto pasa antes por
   `AudioModuleHandler.BuildTakes`, la misma limpieza que para locutarlo: sin
   marcas de toma ni el contexto previo, que no se dicen. Sin texto,
   `POST /v1/speech-to-text` (Scribe, `timestamps_granularity=word`, idioma de la
   configuracion). Las dos cuestan 0,22 $ por hora de audio.
3. `SubtitleBuilder` agrupa las palabras (de 1 a 5; corta antes tras un punto,
   tras una coma si ya hay dos palabras, en un silencio de mas de 0,7 s o si no
   cabria en dos lineas) y escribe un fichero ASS: cada grupo se repite una vez
   por palabra, con esa palabra en color y un pequeno "pop" de escala, asi el
   resaltado avanza mientras el grupo sigue fijo. Tamano y posicion son
   porcentajes del alto del video (6,5 % y 65 % por defecto: por debajo del 75 %
   lo tapan la descripcion y los botones de TikTok).
4. `SubtitleBurner.BurnAsync` lo pinta con el filtro `subtitles` (libass) dentro
   de una carpeta temporal, con nombres relativos para no escapar rutas en el
   filtro. La fuente, Poppins ExtraBold (licencia OFL), va con la app en
   `Server/Assets/Fonts`; sin ella libass usaria una del sistema.

Configuracion (`subtitleWords`, `subtitleColor`, `subtitleSize`,
`subtitlePosition`, `subtitleUppercase`, `language`): formulario
`SubtitlesConfigEditor`, el mismo al crear, en "Configurar" y en "Editar nodo".

**Vista previa real.** A la derecha del formulario hay una plantilla de TikTok
(barra de arriba, botones, usuario y descripcion, en HTML) y detras los
subtitulos tal como saldran: no se imitan con CSS, porque libass dibuja la fuente
con otras proporciones que el navegador, sino que los pinta el servidor con el
mismo `SubtitleBuilder` y ffmpeg (`GET /api/subtitles/preview`,
`SubtitleBurner.RenderPreviewAsync`). Devuelve una tira PNG con un fotograma por
palabra de una frase de muestra (`SubtitleBuilder.PreviewWords`, 360x640 cada
uno) que el formulario anima con CSS. Se pinta sobre un fondo opaco (oscuro, claro
o de color, a elegir) porque el filtro solo respeta la transparencia en ffmpeg
recientes. El formulario espera 250 ms tras el ultimo cambio antes de pedirla y el
servidor cachea cada combinacion una hora.

### Modulo Directorio de archivos: indice y URLs publicas

`FileDirectoryModuleHandler` publica un conjunto de ficheros organizados en
carpetas y subcarpetas. Es un modulo **solo de salida** (`CanStartWithoutInputs`,
como `StaticText` o `FileUpload`) con un unico puerto, `output_index`.

Lo que emite es el **indice**, no los ficheros. Un directorio grande no tiene que
arrastrar su peso por el pipeline: viaja la lista de ficheros con su descripcion
y su URL, y el modulo de destino descarga solo el que necesita.

El indice es obligatorio y se valida entero en `FileDirectoryIndex.Resolve`. Cada
entrada necesita tres cosas, y si falta una el modulo falla en vez de publicar un
directorio a medias:

- `path`: ruta dentro del directorio, con sus carpetas (`logos/primarios/logo.svg`).
- `description`: que es ese fichero. Sin esto el indice no cumple su funcion.
- una ruta accesible, que se resuelve en este orden: el fichero subido al nodo
  (por `fileId`, o por nombre en indices escritos a mano), la `url` absoluta de
  la entrada, o la `baseUrl` del directorio mas la ruta.

Un fichero subido manda sobre la `baseUrl` porque es el que el usuario coloco
ahi; el repositorio externo no tiene por que contenerlo. Las entradas se
identifican por `fileId` y no por nombre: es lo unico que distingue dos ficheros
llamados igual en carpetas distintas. Rutas duplicadas o con `..` se rechazan.

El indice tambien lleva `folders`, la lista de carpetas del directorio, para que
una carpeta recien creada no desaparezca por no tener ficheros todavia.

Configuracion, en el nodo (no en el modulo de catalogo, que es unico y comun a
todos los directorios): `index` (JSON), `baseUrl` (opcional), `format`
(`markdown`, por defecto, o `json`) y `folder` (opcional, ver abajo).

El `index` se lee **solo** de la configuracion del nodo, no de la mezcla
catalogo + nodo que arma el executor. Un indice en el catalogo se aplicaria a
todos los directorios a la vez, con ids de ficheros subidos a otro nodo, y el
explorador (que siempre lee la del nodo) ensenaria una cosa mientras la ejecucion
usaria otra. Si el catalogo arrastra uno antiguo, se ignora y se avisa en el log.
`baseUrl` y `format` si se heredan, porque no referencian ficheros.

### Elegir los documentos de cada ejecucion

Una biblioteca sirve para varias cosas a la vez (manuales, legal, campanas), y
casi nunca hace falta toda: `folder` decide que parte entrega el modulo.

- Vacio: el directorio entero, como siempre.
- Una carpeta (`manuales/2024`): solo sus ficheros y los de sus subcarpetas.
  Se admiten varias separadas por comas.
- El marcador de una variable del pipeline (`{{carpeta}}`): la carpeta la decide
  el valor que se da **al lanzar cada ejecucion**. Es el caso que motiva la
  opcion: el mismo pipeline trabaja hoy con `manuales` y manana con `legal` sin
  tocar el grafo.

Y si el campo se deja vacio pero el pipeline tiene variables de tipo `folder` (ver
"Tipo de variable"), el nodo entrega la carpeta que esas variables traigan en cada
ejecucion, sin cablear el marcador en cada directorio. Si no traen ninguna, el modulo
falla en vez de publicar el directorio entero.

Funciona porque `folder` se lee de `ctx.Config`, que es la configuracion del nodo
ya pasada por `ExecutionVariables.ApplyToConfig`: cuando llega al handler el
marcador ya es un valor. Si la ejecucion deja la variable sin valor, el marcador
sobrevive intacto (`ExecutionVariables.UnresolvedKeys` lo detecta) y el modulo
**falla**: publicar el directorio entero seria darle al modelo documentos que esa
ejecucion no pidio. Por lo mismo, una carpeta que no existe es un error con la
lista de carpetas disponibles, no un filtro que se ignora.

El indice que sale lleva escrito su alcance ("Esta ejecucion trabaja solo con
...") para que el modelo no de por hecho que un documento que no ve no existe;
en formato JSON viaja como `selectedFolders`.

El filtro decide **que ve el modulo**, no quien puede descargar un fichero: las
URL publicas del directorio siguen sirviendo todo lo que el indice declara. La
vista previa del explorador acepta `?folder=` y ensena el recorte cuando la
carpeta es fija; si depende de una variable, avisa de que se resolvera al
ejecutar.

### Del indice a los bytes: imagenes de referencia

El indice resuelve el problema de los tokens (al modelo se le da un catalogo de
20 productos sin adjuntar sus 100 imagenes), pero las APIs de imagen no
descargan URLs: solo aceptan ficheros. Faltaba quien convierte "el modelo eligio
este producto" en bytes.

Lo hace `ReferenceImageFetcher`, que usa `ImageModuleHandler`: del texto que
llega al nodo se extraen las URLs del directorio publico **de este mismo
servidor**, se descargan y se pasan como `InputFiles`. Con ficheros de entrada,
`OpenAiProvider` llama a `/v1/images/edits` en vez de `/v1/images/generations`, y
los manda todos como `image[]` (antes solo enviaba el primero).

La lista blanca es deliberada: el texto lo escribe un modelo, y seguir cualquier
URL que aparezca convertiria el servidor en un proxy de peticiones hacia donde
diga el prompt. Sin `BaseUrl` configurada no se descarga nada, porque no hay con
que comparar.

El indice que emite el modulo incluye la instruccion de copiar la URL literal
para usar un fichero; sin ella el modelo describe lo que elige pero no deja
rastro que el sistema pueda resolver.

El tope por nodo (`maxReferenceImages`, 6 por defecto, 0 lo desactiva) evita que
conectar el Directorio directamente al nodo de imagen intente bajarse la
biblioteca entera; cuando se recorta, queda avisado en el log. Lo suyo es
conectar el Directorio a un modulo de texto que elija, y ese al de imagen.

### Explorador del inspector

El indice no se escribe a mano: `Client/Components/FileDirectoryEditor.razor`
monta un explorador con el arbol de carpetas a la izquierda y el contenido a la
derecha, mas la URL base y el formato de salida. Permite crear carpetas y
subcarpetas, renombrarlas (arrastra las rutas de todo lo que cuelga), subir
ficheros a la carpeta seleccionada, describirlos, moverlos entre carpetas y
eliminarlos.

Aparece en dos sitios, ambos apuntando al mismo nodo, asi que se mantienen
sincronizados: la seccion "Directorio de archivos" del inspector y el popup
"Editar nodo". En el popup se guarda al momento y no depende de su boton
`Guardar cambios`, que escribe en el modulo de catalogo: el contenido del
directorio es del nodo, y el modulo de catalogo es unico y comun a todos los
directorios de todos los proyectos.

Todo lo que hace se serializa al mismo JSON que valida el servidor, y se guarda
en la configuracion del nodo por la via habitual del grafo (`SetModuleConfig` ->
`ModuleConfigEntry`). Las carpetas son virtuales: viven solo en el indice. Los
ficheros se suben al nodo con los endpoints ya existentes de
`/api/project-modules/{id}/files`.

Al abrir un nodo, el explorador pide al servidor los ficheros que de verdad
tiene asociados (`GET /api/project-modules/{id}/files`) y los contrasta con el
indice. El indice dice a que apunta el directorio, pero no prueba que el fichero
siga ahi: si no se cruzan, una entrada huerfana no se nota hasta que falla la
ejecucion, tarde y sin contexto. El explorador avisa de las entradas sin fichero
(marcadas ademas fila a fila) y de los ficheros subidos que el indice no
menciona, estos ultimos con un boton para anadirlos.

Eliminar un fichero o una carpeta (con confirmacion en dos pasos) borra tambien
lo subido: fuera del indice no se sirve por la URL publica ni aparece en ninguna
otra pantalla, asi que conservarlo solo acumularia basura.

El explorador incluye una vista previa, "Indice que recibe el modulo", que pide
al servidor el indice ya resuelto y lista cada fichero con su URL como enlace.
Es la forma de comprobar que las rutas responden sin lanzar el pipeline: las URL
no se pueden construir en el cliente porque dependen del tenant y del dominio
publico. La sirve `GET /api/project-modules/{id}/directory-index`, que pide
sesion y, a diferencia del endpoint publico, devuelve tambien los errores de
validacion.

La biblioteca (`/biblioteca`) muestra ademas, por cada archivo, la URL con la
que este servidor lo expone, o "No expuesto" cuando no lo esta. Solo la tienen
los archivos de un nodo Directorio que su indice declara: un archivo subido pero
no indexado no se sirve. La calcula `FileDirectoryPublisher.BuildHostedUrlsAsync`
desde `/api/module-files`; el resto de endpoints dejan ese campo a null.

El directorio se expone sin autenticacion en:

- `GET /api/public/directory/{tenant}/{moduleId}`: el indice resuelto.
- `GET /api/public/directory/{tenant}/{moduleId}/{ruta}`: un fichero del indice.

El indice es la unica puerta de entrada: una ruta que no aparece en el no se
sirve, aunque el nodo tenga subido un fichero con ese nombre
(`FileDirectoryPublisher.FindHostedFile`).

### Modulo Condicional: ramas del pipeline

`ConditionalModuleHandler` es el unico modulo que decide **si el flujo continua**.
Tiene una entrada (`input`) y dos salidas: `output_true` ("Se cumple") y
`output_false` ("No se cumple"). La entrada se propaga tal cual por la rama viva,
asi que los modulos siguientes reciben lo mismo que si el condicional no
estuviera en medio; el nodo solo elige por donde sigue el grafo.

Configuracion del nodo (inspector del editor):

| Clave | Valores | Para que sirve |
|-------|---------|----------------|
| `condition` | texto libre | La condicion a evaluar. Obligatoria. |
| `conditionMode` | `auto` (defecto), `expression`, `ai` | Como se evalua. |
| `conditionProvider` / `conditionModel` | p. ej. `OpenAI` / `gpt-4o-mini` | Modelo del modo IA. Vacio = modelo por defecto del tenant (`AnalystDefaults`) segun las API Keys configuradas. |

Modos:

- `auto`: intenta primero la evaluacion determinista (`ConditionEvaluator`) y,
  si la condicion no encaja con esa gramatica, la delega en la IA.
- `expression`: solo determinista; si no se entiende, el modulo falla en vez de
  adivinar.
- `ai`: siempre pregunta al modelo, que responde `{"cumple": ..., "motivo": ...}`.

Gramatica del modo expresion (ignora mayusculas y acentos):

```
contiene "descuento"        no contiene "error"
empieza por "OK"            termina en "."
es igual a "aprobado"       distinto de "no"
esta vacio                  no esta vacio
longitud > 500              palabras >= 50
numero > 10                 coincide con /^[0-9]{4}$/
```

Los terminos se combinan con `y`/`and`/`&&` (todos) y `o`/`or`/`||` (alguno),
evaluados como disyuncion de conjunciones: `(A y B) o C`.

**Que pasa con la rama descartada.** El handler devuelve en
`ModuleResult.BlockedOutputPorts` el puerto que no se activa. El grafo marca esas
aristas como muertas (`PortConnection.IsDead`) y
`ExecutionGraph.SkipUnreachableNodes` deja en `Skipped` todos los modulos que
solo colgaban de ellas, en cascada. Detalles que importan:

- Un modulo alimentado ademas por una rama viva **no** se salta: se ejecuta con
  los datos de esa rama (las aristas muertas no cuentan para satisfacer puertos).
- Si `output_false` no esta conectado, no cumplirse la condicion equivale a
  detener ahi el pipeline: la ejecucion termina como **Completed**, no como
  fallida ni bloqueada.
- Cada modulo saltado deja su `StepExecution` en estado `Skipped`, para que la UI
  muestre que no se ejecuto y por que.
- Al reanudar (checkpoint/interaccion) o reintentar, el nodo condicional ya viene
  completo desde la BD: la rama viva se recupera del metadato `conditionMet` de
  su salida (`ConditionalBranching.ReadConditionMet`).
- Marcar "Saltar este paso" en un condicional lo neutraliza: deja pasar el flujo
  por la rama "se cumple".

---

## Proveedores IA

| Proveedor   | ProviderType | Modulos que sirve                              |
|-------------|--------------|------------------------------------------------|
| OpenAI      | `OpenAI`     | Text, Image (DALL-E)                           |
| Anthropic   | `Anthropic`  | Text (Claude)                                  |
| Google      | `Google`     | Text (Gemini), Image                           |
| xAI         | `xAI`        | Text (Grok), Image                             |
| LeonardoAI  | `LeonardoAI` | Image, Video (36 modelos por la API v2)        |
| ElevenLabs  | `ElevenLabs` | Audio (texto a voz)                            |

---

## API HTTP — endpoints clave

| Grupo        | Patron base                                       | Notas                                            |
|--------------|---------------------------------------------------|--------------------------------------------------|
| Auth         | `POST /api/auth/register|login|logout`            | Cookie-based; `GET /api/auth/me`                 |
| ApiKeys      | `GET|POST|PUT|DELETE /api/apikeys`                | Credenciales por proveedor, almacenadas por tenant |
| Saldo        | `GET /api/provider-accounts`, `POST /api/provider-accounts/check` | Estado guardado de cada cuenta / preguntar ahora a los proveedores; ver `SALDO_PROVEEDORES.md` |
| Uso          | `GET /api/usage?days=&offset=&provider=` | Llamadas, tokens y gasto por proveedor, modelo, dia y pipeline; ver `USO_Y_COSTES.md` |
| Rules        | `GET|POST|PUT|DELETE /api/rules`                  | Reglas obligatorias inyectadas en cada ejecucion  |
|              | `GET|POST|DELETE /api/rule-exceptions`            | Excepciones por modulo del catalogo: ese `AiModule` deja de recibir la regla (`RuleKey` = clave de constante o `tenant:GUID`) |
| Modules      | `GET|POST|PUT|DELETE /api/modules`                | Definiciones de modulos reutilizables + archivos  |
|              | `GET /api/modules/{id}/prompt-history`            | Historial de versiones del prompt del modulo (systemPrompt/imagePrompt); se registra una version en cada `PUT` que cambie el prompt, restaurable desde la UI |
|              | `POST /api/modules/{id}/duplicate`                | Copia del modulo con su historial de prompts y sus excepciones de regla; el cuerpo (opcional) sobreescribe nombre, descripcion, configuracion y modelo. Los modulos de sistema no se duplican |
| ProjectGroups| `GET|POST /api/project-groups`, `PUT|DELETE /api/project-groups/{id}` | Proyectos de alto nivel que agrupan pipelines (organizativo) |
|              | `POST /api/project-groups/{id}/projects`          | Anade pipelines existentes al proyecto            |
| Projects     | `GET|POST|PUT|DELETE /api/projects`               | Pipeline; incluye graph save y duplicar           |
|              | `PUT /api/projects/{id}/group`                    | Mueve el pipeline de proyecto (`null` = sin proyecto) |
|              | `GET|PUT /api/projects/{id}/trigger`              | Tipo de pipeline (Normal/Trigger), evento y configuracion; ver README "Pipelines De Tipo Trigger" |
|              | `GET /api/trigger-types`                          | Catalogo de eventos que disparan un Trigger       |
|              | `POST /api/google-drive/check-folder`             | Comprueba el acceso de la cuenta de servicio a una carpeta de Drive |
|              | `GET /api/google-drive/folders`                   | Explorador de carpetas de Drive (raiz o subcarpetas de `parentId`) |
| Papelera     | `DELETE /api/projects/{id}`                       | Borrado logico: el pipeline pasa a la papelera    |
|              | `GET /api/projects/trash`                         | Pipelines en la papelera (no caducan)             |
|              | `POST /api/projects/{id}/restore`                 | Restaura un pipeline de la papelera               |
|              | `DELETE /api/projects/{id}/permanent`             | Borrado definitivo; solo desde la papelera        |
| Variables   | `GET|POST|PUT|DELETE /api/projects/{id}/variables`| Variables del pipeline; su valor se fija en cada ejecucion. `Type`: `text` o `folder` |
|              | `GET /api/projects/{id}/directory-folders`        | Carpetas de las bibliotecas del pipeline (opciones de las variables `folder`) |
| Executions   | `POST /api/projects/{id}/execute`                 | Lanza ejecucion (acepta el valor de las variables) |
|              | `POST /api/projects/{id}/cancel`                  | Cancela ejecucion activa                          |
|              | `POST /api/executions/{id}/retry-from-module`     | Reintenta desde un nodo concreto del grafo        |
|              | `GET /api/executions/{id}/logs`                   | Logs persistidos; progreso en tiempo real por SignalR |
| Webhooks     | `POST /api/webhooks/whatsapp|telegram`            | Recepcion de respuestas externas para reanudar interacciones; cada update se deduplica por `update_id` en BD (`ProcessedTelegramUpdates`) para no procesarlo dos veces |
| PromptBuilder| `GET /api/prompt-builder/models`, `POST /api/prompt-builder/questions|compose|add` | Asistente que ayuda a redactar el prompt de un nodo con IA: preguntas de detalle + composicion final, y `add` integra una peticion en el prompt actual (con diff de aceptacion en la UI) |
| Schedules    | `GET|POST|PUT|DELETE /api/projects/{id}/schedule` | Cron con Cronos; timezone configurable            |
| SignalR      | `/hubs/execution`                                 | Canal de logs y progreso de ejecucion en tiempo real |
| Archivos     | `GET /api/executions/{id}/files/{fileId}`         | Descarga de archivos generados                    |
| Build info   | `GET /api/build-info`                             | Commit corto, hash entero, origen del sello y fecha en hora de Madrid |

---

## Como arrancar en local (modo rapido)

Requiere PostgreSQL en `localhost:5432` con usuario `postgres`.

```bash
# 1. Situarse en la raiz del repositorio clonado

# 2. Configurar connection strings (variables de entorno o appsettings.Development.json)
export ConnectionStrings__Core="Host=localhost;Port=5432;Database=pixelagents_core;Username=postgres;Password=TU_PASSWORD"
export ConnectionStrings__TenantTemplate="Host=localhost;Port=5432;Database={db};Username=postgres;Password=TU_PASSWORD"

# 3. Arrancar el servidor (crea la BD Core en el primer arranque via EnsureCreated)
dotnet run --project Server/

# 4. En otra terminal, servir el cliente (opcional; en produccion el servidor sirve los estaticos)
dotnet run --project Client/

# 5. Con Docker Compose — requiere definir variables de entorno antes de levantar:
#    Variables obligatorias: POSTGRES_PASSWORD, PUBLIC_IP
#    Variables opcionales:   PG_PORT (def. 5433), APP_PORT (def. 8080),
#                            DOZZLE_PORT (def. 9999), DOZZLE_USERNAME, DOZZLE_PASSWORD, DOZZLE_KEY
export POSTGRES_PASSWORD=TU_PASSWORD
export PUBLIC_IP=TU_IP_PUBLICA
docker compose up -d
```

---

## Donde profundizar

- `README.md` — guia tecnica completa de onboarding
- `docs/DOCUMENTACION.md` — como organizar y mantener los documentos del repo
- `docs/fixes/` — registro de incidencias resueltas (bugs y fixes puntuales)
- `docs/MIGRATION_PLAN_GRAPH_EXECUTOR.md` — decision de diseno del executor basado en grafo
- `docs/MIGRATION_PROGRESS.md` — historial de la migracion al executor actual
- `Server/Services/Ai/GraphPipelineExecutor.cs` — logica de ejecucion, pausas, reintentos y publicacion
- `Server/Services/Ai/ExecutionGraph.cs` — construccion del grafo, propagacion de puertos y fallos en cascada
- `Server/Services/Ai/Handlers/` — un archivo por tipo de modulo
- `Server/Program.cs` — todos los endpoints y configuracion DI
