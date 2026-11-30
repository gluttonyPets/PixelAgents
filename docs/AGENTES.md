# Agentes

Un **agente** es una capa por encima de los pipelines. Tiene unas indicaciones,
unas **skills** (pipelines que puede lanzar con un prompt), un bot de Telegram propio
para hablar con su responsable y una frecuencia con la que se despierta a trabajar.

Rutas: `/agentes` (listado y alta) y `/agentes/{id}` (detalle con pestañas Actividad,
Indicaciones, Skills, Despertar y Telegram). En el menú lateral aparece encima de
Proyectos.

## Qué configura el usuario

- **Indicaciones**: "Quiero que actúes como…" (`Role`), "Cuáles son tus tareas"
  (`Tasks`), "De qué te responsabilizas" (`Responsibilities`) e indicaciones
  adicionales.
- **Modelo que razona**: uno propio o, si se deja vacío, el modelo por defecto de
  Configuración > Agentes. Si allí tampoco hay ninguno, se usa el barato de
  `AnalystDefaults`: gpt-4o-mini, después Claude Haiku y después Gemini Flash, el primero
  del que haya API key.
- **Autonomía** (`RequireApproval`):
  - **Autónomo**: lanza las skills y avisa por Telegram de lo que lanza y de su
    resultado.
  - **Pide aprobación**: manda cada propuesta con botones Aprobar/Rechazar (en Telegram
    y en la pestaña Actividad) y solo la lanza si se aprueba.
- **Skills**: los pipelines asignados. Cada uno tiene un máximo de usos al día
  (`AgentSkill.MaxRunsPerDay`; vacío = sin límite). Qué skills tiene lo decide el
  usuario; cuándo usarlas lo decide el agente.
- **Despertar**: cron de 5 campos (con presets: cada X horas, diaria, dos veces al día o
  semanal) y zona horaria. La zona horaria también marca cuándo empieza el día para el
  cupo diario.
- **Telegram**: una conexión de Configuración > Mensajería. Son **un bot por agente**:
  dos agentes no pueden compartir conexión, porque no se sabría a quién va cada
  mensaje. Solo el `ChatId` de esa conexión puede hablar con el agente; los mensajes
  de otros chats se ignoran.

## Descripción de las skills

Cada pipeline tiene una descripción exacta de lo que hace (`Project.SkillDescription`),
que es lo único que el agente lee para decidir si lo usa. La genera
`SkillDescriptionService` con el modelo de Configuración > Agentes (por defecto, el
barato) a partir del **plano** del pipeline: módulos en orden de canvas, modelo,
configuración, conexiones y variables.

- La huella del plano (`SkillDescriptionHash`, SHA-256) dice si la descripción está al
  día. Si el pipeline cambia, se regenera en segundo plano en el siguiente turno del
  agente. Si un pipeline no tiene descripción, se genera en el momento antes de que el
  agente decida.
- Al asignar una skill, su descripción se genera en segundo plano.
- Desde la pestaña Skills se puede **regenerar** (muestra el error si no hay modelo) o
  **editar a mano**. Una edición manual se respeta hasta que el pipeline cambie.
- El prompt de descripción quita las reglas integradas (ASCII, sin marcas…): una
  descripción exacta tiene que poder decir "publica en Instagram".

## Cómo trabaja un turno (`AgentRuntime`)

Un turno empieza cuando el agente se despierta (por cron o con el botón "Despertar
ahora") o cuando recibe un mensaje (por Telegram o desde el chat de la web). Cada agente
hace un solo turno a la vez.

1. Actualiza los usos que estaban en curso con el estado real de su ejecución.
2. Monta el system prompt (`AgentBrain.BuildSystemPrompt`). Lleva las indicaciones y
   la fecha local, y cada skill con su id, su descripción, sus variables y el cupo que
   le queda hoy.
3. La entrada lleva los últimos 20 mensajes, los últimos 10 usos de skills y lo que
   dispara el turno.
4. El modelo responde **solo JSON**:
   `{"reply": "...", "actions": [{"skill_id", "prompt", "variables", "reason"}], "tasks_update": null}`.
   Si no devuelve JSON válido, el texto se toma como respuesta y no se ejecuta nada.
5. Cada acción se valida (`AgentBrain.Validate`): la skill tiene que estar asignada,
   el prompt no puede estar vacío y tiene que quedar cupo. Las acciones de un mismo turno
   consumen cupo entre sí. Las rechazadas quedan como `Blocked` y el agente lo dice
   en su respuesta.
6. `tasks_update` solo se aplica si el turno lo inició un **mensaje** del responsable.
   Así se le ajustan las tareas por Telegram. Un despertar nunca cambia sus propias
   tareas.
7. Las skills aprobadas o autónomas se lanzan en segundo plano, **una detrás de otra**:
   el registro de cancelación es por pipeline y dos ejecuciones simultáneas del mismo se
   pisarían. Al terminar se envía a Telegram el `ExecutionSummary` y el enlace al
   pipeline (si hay `BaseUrl`). Si la ejecución queda en pausa por una interacción
   humana, el uso sigue `Running` hasta que termine.

Estados de un uso (`AgentSkillRun.Status`): `PendingApproval`, `Rejected`, `Running`,
`Completed`, `Failed` y `Blocked`. Cuentan para el cupo diario `PendingApproval`,
`Running`, `Completed` y `Failed`: una propuesta pendiente reserva su uso.

## Telegram

- Polling: `TelegramPollingService` ya sondea todos los bots de `MessagingConnections`.
  Antes del flujo de interacciones, `AgentTelegramRouter` mira si el bot es de un agente
  (`AgentBotDirectory`, con caché de 30 s).
- Webhook: la URL se registra como `/api/webhooks/telegram?bot=<huella>`. La huella son
  los 16 primeros hex del SHA-256 del token, así que no expone el token. Para los bots ya
  configurados, el webhook se actualiza al guardar la conexión o al asignar el bot a un
  agente.
- El agente **no** atiende:
  - los botones que no son suyos (`callback_data` sin prefijo `ag:`);
  - las respuestas citadas a una pregunta abierta de un pipeline (`TelegramCorrelation`
    sin resolver con ese `BotMessageId`).

  Ambos siguen al `TelegramUpdateHandler`, así que un pipeline puede usar el mismo bot
  para sus interacciones.
- Botones de aprobación: `ag:ok:{runId}` y `ag:no:{runId}`, que caben en los 64 bytes de
  `callback_data`. La deduplicación usa `ProcessedTelegramUpdates` con la clave
  `agent:{chat}:{update}`.

## Configuración > Agentes

Sección `agentes` de `/configuracion`. Guarda dos modelos en `TenantSettings` (clave/valor):

- `agents.description.*`: el modelo de las descripciones de skills.
- `agents.default.*`: el modelo por defecto de los agentes.

Vacío significa automático (el barato).

## Piezas técnicas

- Modelos: `Server/Models/Agent.cs` (`Agent`, `AgentSkill`, `AgentSkillRun`,
  `AgentMessage`, `TenantSetting`) y las columnas `Project.SkillDescription*`.
- Migración manual: `TenantDbContextFactory.ApplyPendingColumns`. `AgentSkillRuns` y
  `AgentMessages` no tienen FK: son histórico y se borran a mano al borrar el agente.
- Servicios en `Server/Services/Agents/`:
  - `AgentAi`: resuelve el modelo y hace la llamada de texto.
  - `SkillDescriptionService`.
  - `AgentBrain`: la parte pura (prompt, JSON, cupo).
  - `AgentRuntime`.
  - `AgentSchedulerBackgroundService`: revisa cada 30 s y reclama cada despertar con
    un `UPDATE` condicional sobre `NextWakeAt`.
  - `AgentBotDirectory` y `AgentTelegramRouter`.
- Endpoints en `Server/Endpoints/AgentEndpoints.cs`:
  - `/api/agents` (CRUD, más `skills`, `activity`, `chat`, `wake` y
    `runs/{id}/approval`);
  - `/api/projects/{id}/skill-description` (`GET`, `PUT` y `POST …/generate`);
  - `/api/settings/agents`.
- Cliente:
  - `Pages/Agents.razor` y `Pages/AgentDetail.razor`;
  - `Components/Settings/AgentSettings.razor`;
  - estilos `agent-*` al final de `wwwroot/css/app.css`.
- Tests: `Server.Tests/Agentes/`.
