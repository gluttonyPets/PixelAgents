# Agentes

Un **agente** es una capa por encima de los pipelines. Tiene unas indicaciones,
unas **skills** (pipelines que puede lanzar con un prompt), un bot de Telegram propio
para hablar con su responsable y una frecuencia con la que se despierta a trabajar.

Rutas: `/agentes` (listado y alta) y `/agentes/{id}` (detalle con pestañas Actividad,
Indicaciones, Skills, Despertar y Telegram). En el menú lateral aparece encima de
Proyectos.

El botón **Descargar logs** del detalle guarda un `.txt` con todo el historial del
agente: configuración, conversación, skills usadas (prompt, motivo, error e id de
ejecución) y cambios propuestos. Lo escribe `Client/Models/AgentLogExport.cs` a partir de
`/api/agents/{id}/activity?all=true`; sin `all`, ese endpoint solo devuelve lo reciente.
Los logs de cada pipeline se exportan aparte, desde el historial del proyecto.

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

## Variables de las skills

Si un pipeline declara variables, el agente no lo lanza hasta que todas tienen valor.

- Si falta alguno, el uso queda `Blocked` y el agente pregunta el valor a su responsable.
  Lo comprueba el código (`AgentBrain.AskForMissing`), no depende del modelo.
- El valor que da el responsable se guarda en `AgentSkill.VariablesJson` (respuesta
  `save_variables` del modelo) y se reutiliza en todos los usos. Para cambiarlo, basta con
  decírselo al agente. Solo se guarda en turnos iniciados por un **mensaje**.
- El agente puede dar otro valor para un uso concreto (un tema, una palabra clave): manda
  sobre el guardado y no se recuerda.
- Lo guardado es de cada agente y skill: al quitar la skill se pierde, y no afecta a las
  ejecuciones manuales ni a la programación del pipeline.

## Cómo trabaja un turno (`AgentRuntime`)

Un turno empieza cuando el agente se despierta (por cron o con el botón "Despertar
ahora") o cuando recibe un mensaje (por Telegram o desde el chat de la web). Cada agente
hace un solo turno a la vez.

1. Actualiza los usos que estaban en curso con el estado real de su ejecución.
2. Monta el system prompt (`AgentBrain.BuildSystemPrompt`). Lleva las indicaciones y
   la fecha local, y cada skill con su id, su descripción, sus variables, el cupo que
   le queda hoy y su **estado** (ajustes, programación y cola; ver "Cambios en los
   pipelines").
3. La entrada lleva los últimos 20 mensajes, los últimos 10 usos de skills, la salida
   de los 2 últimos usos terminados, sin repetir skill (máximo 7 días y 14.000 caracteres
   por uso; lo que no cabe se marca como cortado), y lo que dispara el turno.
4. El modelo responde **solo JSON**:
   `{"reply": "...", "actions": [{"skill_id", "prompt", "variables", "reason"}], "changes": [{"type", "project_id", "payload", "reason"}], "save_variables": [{"skill_id", "variables"}], "tasks_update": null}`.
   Si no devuelve JSON válido, el texto se toma como respuesta y no se ejecuta nada.
   Si anuncia trabajo ("voy a analizar…") sin ninguna acción
   (`AgentBrain.IsEmptyPromise`), se le pide una vez que lo corrija; si insiste, la
   respuesta avisa de que no hay nada en marcha. Lo mismo si acaba anunciando algo que
   no aparece ("aquí está el informe:", `IsUnfinished`); antes se intenta recuperar el
   contenido que el modelo haya dejado en otro campo o detrás del JSON. La respuesta
   original queda en el log del servidor.
5. Cada acción se valida (`AgentBrain.Validate`): la skill tiene que estar asignada,
   el prompt no puede estar vacío y tiene que quedar cupo. Las acciones de un mismo turno
   consumen cupo entre sí. Las rechazadas quedan como `Blocked` y el agente lo dice
   en su respuesta.
6. `tasks_update` solo se aplica si el turno lo inició un **mensaje** del responsable.
   Así se le ajustan las tareas por Telegram. Un despertar nunca cambia sus propias
   tareas.
7. Las skills aprobadas o autónomas se lanzan en segundo plano, **una detrás de otra**:
   el registro de cancelación es por pipeline y dos ejecuciones simultáneas del mismo se
   pisarían. Si la ejecución queda en pausa por una interacción humana, el uso sigue
   `Running` hasta que termine.
8. Al terminar una skill se envía el resumen (o el motivo del fallo) y el enlace al
   pipeline (si hay `BaseUrl`), y el agente hace un **turno de resultado**: lee la salida
   y cuenta sus conclusiones. En ese turno no lanza skills, solo propone el siguiente
   paso, para que no se encadenen sin fin. `AgentSkillRun.ReportPending` marca lo que
   falta por contar; si terminó tras una pausa, lo recoge
   `AgentSchedulerBackgroundService` (cada 30 s) o el siguiente mensaje.

Los `changes` no se lanzan: se proponen y esperan confirmación (siguiente sección).

Estados de un uso (`AgentSkillRun.Status`): `PendingApproval`, `Rejected`, `Running`,
`Completed`, `Failed` y `Blocked`. Cuentan para el cupo diario `PendingApproval`,
`Running`, `Completed` y `Failed`: una propuesta pendiente reserva su uso.

## Cambios en los pipelines (`AgentChanges`)

El agente conoce y puede proponer cambios en la programación, la cola de
planificaciones y los ajustes de sus skills. **No** puede tocar la estructura del
pipeline: módulos, conexiones, variables y prompts de los módulos quedan fuera.

- **Estado en el prompt** (`AgentChanges.BuildStatesAsync`): por cada skill, sus
  ajustes, su `ProjectSchedule` (cron, zona, activa, usa la cola, próxima ejecución) y
  hasta 10 elementos pendientes de la cola de `PlannedPrompt` con su `planned_id`.
- **Tipos** (`AgentChangeTypes`):
  - `schedule_set`: crea la programación o cambia parte de ella (cron, zona, activa,
    usa la cola, prompt). Para crearla hace falta el cron; el cron y la zona se validan.
  - `schedule_delete`: borra la programación.
  - `planned_add`, `planned_update` y `planned_delete`: añade al final de la cola, edita
    o quita un elemento. Solo se editan y quitan elementos pendientes.
  - `settings_update`: nombre, descripción, contexto, fijado, de prueba y aprendizaje.
    Solo se acepta en un turno que haya iniciado un **mensaje** del responsable: el
    agente no se cambia ajustes por su cuenta al despertar.
- **Siempre se confirman**, también en agentes autónomos. Cada cambio se valida (tipo
  conocido y pipeline asignado como skill), se describe en seco y se guarda como
  `Pending`. Se manda a Telegram con botones Confirmar/Rechazar (`ag:cy:{id}` y
  `ag:cn:{id}`) y aparece en la pestaña Actividad.
- Al confirmar (`AgentRuntime.ResolveChangeAsync`) se vuelve a comprobar que el pipeline
  sigue asignado y se aplica. Estados: `Pending`, `Applied`, `Rejected` y `Failed` (con
  el motivo en `Error`).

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
- Botones de aprobación: `ag:ok:{runId}` y `ag:no:{runId}` para skills, y
  `ag:cy:{changeId}` y `ag:cn:{changeId}` para cambios. Caben en los 64 bytes de
  `callback_data`. La deduplicación usa `ProcessedTelegramUpdates` con la clave
  `agent:{chat}:{update}`.

## Configuración > Agentes

Sección `agentes` de `/configuracion`. Guarda dos modelos en `TenantSettings` (clave/valor):

- `agents.description.*`: el modelo de las descripciones de skills.
- `agents.default.*`: el modelo por defecto de los agentes.

Vacío significa automático (el barato).

## Piezas técnicas

- Modelos: `Server/Models/Agent.cs` (`Agent`, `AgentSkill`, `AgentSkillRun`,
  `AgentMessage`, `AgentChange`, `TenantSetting`) y las columnas
  `Project.SkillDescription*`.
- Migración manual: `TenantDbContextFactory.ApplyPendingColumns`. `AgentSkillRuns`,
  `AgentMessages` y `AgentChanges` no tienen FK: son histórico y se borran a mano al borrar el agente.
- Servicios en `Server/Services/Agents/`:
  - `AgentAi`: resuelve el modelo y hace la llamada de texto.
  - `SkillDescriptionService`.
  - `AgentBrain`: la parte pura (prompt, JSON, cupo).
  - `AgentChanges`: estado de las skills y cambios propuestos (validar, describir,
    aplicar).
  - `AgentRuntime`.
  - `AgentSchedulerBackgroundService`: revisa cada 30 s y reclama cada despertar con
    un `UPDATE` condicional sobre `NextWakeAt`. También cuenta los resultados pendientes.
  - `AgentBotDirectory` y `AgentTelegramRouter`.
- Endpoints en `Server/Endpoints/AgentEndpoints.cs`:
  - `/api/agents` (CRUD, más `skills`, `activity`, `chat`, `wake`,
    `runs/{id}/approval` y `changes/{id}/approval`);
  - `/api/projects/{id}/skill-description` (`GET`, `PUT` y `POST …/generate`);
  - `/api/settings/agents`.
- Cliente:
  - `Pages/Agents.razor` y `Pages/AgentDetail.razor`;
  - `Components/Settings/AgentSettings.razor`;
  - estilos `agent-*` al final de `wwwroot/css/app.css`.
- Tests: `Server.Tests/Agentes/`.
