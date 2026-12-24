using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Server.Data;
using Server.Models;
using Server.Services.Ai;

namespace Server.Services.Telegram
{
    /// <summary>
    /// Shared logic for processing Telegram updates (used by both webhook and polling).
    /// </summary>
    public class TelegramUpdateHandler
    {
        private readonly CoreDbContext _coreDb;
        private readonly ITenantDbContextFactory _factory;
        private readonly IPipelineExecutor _executor;
        private readonly TelegramService _telegram;
        private readonly IPromptPlannerService _planner;
        private readonly ILearningAnalysisService _learning;
        private readonly ITelegramWorkDispatcher _work;

        // Defaults used when the user asks for a new planning from Telegram.
        private const string PlanningModel = "gpt-4o-mini";
        private const int PlanningCount = 5;

        // Botones ofrecidos cada vez que esperamos respuesta en un modulo de Interaccion.
        // El token de la correlacion viaja en el callback_data: sin el, pulsar un boton de un
        // mensaje antiguo resolvia la interaccion mas vieja del chat, fuera cual fuera.
        private static List<(string Label, string CallbackData)> ControlOptionsFor(string? token) =>
        [
            ("Continuar", TelegramCallback.Build(TelegramCallback.Continue, token)),
            ("Abortar", TelegramCallback.Build(TelegramCallback.Abort, token)),
            ("Reiniciar", TelegramCallback.Build(TelegramCallback.Restart, token)),
            ("Editar", TelegramCallback.Build(TelegramCallback.Edit, token)),
            ("Siguiente ejecución", TelegramCallback.Build(TelegramCallback.NextExecution, token)),
        ];

        public TelegramUpdateHandler(
            CoreDbContext coreDb,
            ITenantDbContextFactory factory,
            IPipelineExecutor executor,
            TelegramService telegram,
            IPromptPlannerService planner,
            ILearningAnalysisService learning,
            ITelegramWorkDispatcher? work = null)
        {
            _coreDb = coreDb;
            _factory = factory;
            _executor = executor;
            _telegram = telegram;
            _planner = planner;
            _learning = learning;
            _work = work ?? new InlineTelegramWorkDispatcher(new TelegramWork(coreDb, factory, executor, telegram));
        }

        private class EditFlowState
        {
            public string OutputKind { get; set; } = "text"; // "image" or "text"
            public string? ProviderType { get; set; }
            public string? SelectedModelName { get; set; }
        }

        public async Task ProcessUpdateAsync(JsonElement json)
        {
            var update = TelegramService.ParseIncomingUpdate(json);
            var text = update.Text;
            var chatId = update.ChatId;
            var callbackQueryId = update.CallbackQueryId;

            Console.WriteLine($"[TG-Update] Parsed — text={text}, chatId={chatId}, callbackQueryId={callbackQueryId}, "
                + $"messageId={update.MessageId}, replyTo={update.ReplyToMessageId}, thread={update.MessageThreadId}, "
                + $"messageDate={update.MessageDate:O}");

            if (string.IsNullOrWhiteSpace(text) || string.IsNullOrWhiteSpace(chatId))
            {
                Console.WriteLine("[TG-Update] Ignored: text or chatId is empty");
                return;
            }

            var normalizedChatId = chatId.Trim();

            // Idempotencia: el mismo update de Telegram puede procesarse dos veces y provocar
            // que el pipeline se reanude por duplicado (y la publicacion se envie 2 veces).
            // Causas: reintento del webhook cuando la respuesta 200 tarda, reproceso en polling
            // tras un reinicio, o DOS instancias/despliegue solapado consumiendo el mismo update.
            // El guard se respalda en BD (no en memoria) para que sea atomico y compartido entre
            // procesos: un INSERT ... ON CONFLICT DO NOTHING solo tiene exito una vez por update.
            var updateId = TelegramService.GetUpdateId(json);
            if (!await TryClaimUpdateAsync(normalizedChatId, updateId))
            {
                Console.WriteLine($"[TG-Update] Ignored duplicate update {normalizedChatId}:{updateId}");
                return;
            }

            // Pulsacion de boton: el callback_data lleva el token de la interaccion a la que
            // pertenece, asi que sabemos exactamente que pregunta se esta contestando.
            var isCallback = !string.IsNullOrWhiteSpace(callbackQueryId);
            string? token = null;
            if (isCallback)
            {
                var callback = TelegramCallback.Parse(text);
                token = callback.Token;

                // "¿A cual respondes?": el usuario acaba de elegir a que interaccion va el
                // texto que dejo pendiente.
                if (callback.Action == TelegramCallback.Pick)
                {
                    await HandleAmbiguityChoiceAsync(normalizedChatId, token, callbackQueryId!);
                    return;
                }

                text = LegacyTextForAction(callback);
            }

            var resolution = await ResolveCorrelationAsync(normalizedChatId, update, token, isCallback);

            // Varias interacciones abiertas y un texto que no cita ninguna: preguntar en vez
            // de adivinar (adivinar es justamente lo que mezclaba las respuestas).
            if (resolution.Ambiguous.Count > 1)
            {
                await AskWhichInteractionAsync(normalizedChatId, text, resolution.Ambiguous);
                return;
            }

            var correlation = resolution.Match;

            if (correlation is null)
            {
                var pending = await _coreDb.TelegramCorrelations
                    .Where(c => !c.IsResolved)
                    .Select(c => new { c.ChatId, c.ExecutionId, c.Token, c.CreatedAt })
                    .ToListAsync();
                Console.WriteLine($"[TG-Update] No correlation found for chatId={normalizedChatId} "
                    + $"(token={token}, reason={resolution.Reason}). Pending: {JsonSerializer.Serialize(pending)}");

                if (isCallback)
                    await NotifyClosedInteractionAsync(normalizedChatId, token, callbackQueryId!);
                return;
            }

            Console.WriteLine($"[TG-Update] Matched correlation {correlation.Id} (token={correlation.Token}, "
                + $"via={resolution.Reason}) for execution {correlation.ExecutionId}");

            await HandleCorrelationAsync(correlation, text, callbackQueryId, normalizedChatId);
        }

        /// <summary>
        /// Traduce la accion de un boton al texto que espera el flujo existente. Los callbacks
        /// antiguos (sin token) llegan ya en ese formato y pasan tal cual.
        /// </summary>
        private static string LegacyTextForAction(TelegramCallback callback) => callback.Action switch
        {
            TelegramCallback.Continue => "continue",
            TelegramCallback.Abort => "abort",
            TelegramCallback.Restart => "restart",
            TelegramCallback.Edit => "edit",
            TelegramCallback.NextExecution => "next_execution",
            TelegramCallback.EditProvider => $"edit_provider:{callback.Payload}",
            TelegramCallback.EditModel => $"edit_model:{callback.Payload}",
            _ => callback.Action,
        };

        private async Task HandleCorrelationAsync(
            TelegramCorrelation correlation,
            string text,
            string? callbackQueryId,
            string normalizedChatId)
        {
            await using var db = _factory.Create(correlation.TenantDbName);

            // Todo lo que respondamos vuelve al hilo de esta interaccion (si lo tiene), nunca
            // a la raiz del chat, para que la conversacion de cada ejecucion quede separada.
            async Task<TelegramConfig?> GetTgConfigAsync()
            {
                var projectId = correlation.ProjectId;
                if (projectId is null)
                {
                    var exec = await db.ProjectExecutions.FindAsync(correlation.ExecutionId);
                    projectId = exec?.ProjectId;
                }
                if (projectId is null) return null;

                var proj = await db.Projects
                    .Include(p => p.TelegramConnection)
                    .FirstOrDefaultAsync(p => p.Id == projectId);
                if (proj?.TelegramConnection is null) return null;
                return new TelegramConfig
                {
                    BotToken = proj.TelegramConnection.BotToken,
                    ChatId = proj.TelegramConnection.ChatId,
                    MessageThreadId = correlation.MessageThreadId,
                };
            }

            try
            {
                // Answer callback query (removes loading spinner from button)
                if (!string.IsNullOrWhiteSpace(callbackQueryId))
                {
                    var tgConfig = await GetTgConfigAsync();
                    if (tgConfig is not null)
                    {
                        try { await _telegram.AnswerCallbackQueryAsync(tgConfig.BotToken, callbackQueryId); }
                        catch { /* non-critical */ }
                    }
                }

                // La pregunta ya se esta atendiendo: se le quita el teclado para que nadie
                // vuelva a pulsar los botones de una interaccion que va a quedar cerrada.
                if (correlation.State == "waiting")
                    await ClearCorrelationKeyboardAsync(correlation, await GetTgConfigAsync());

                // State: awaiting_planning — a scheduled run had no prompt and asked the user
                // to describe a new planning from the chat. The reply text becomes the planner
                // instructions; the generated prompts are queued for upcoming scheduled runs.
                if (correlation.State == "awaiting_planning")
                {
                    await HandlePlanningReplyAsync(correlation, db, text.Trim());
                    return;
                }

                // State: awaiting_restart
                if (correlation.State == "awaiting_restart")
                {
                    var clarification = text.Trim().ToLowerInvariant() == "ok" ? null : text.Trim();

                    var execForRestart = await db.ProjectExecutions.FindAsync(correlation.ExecutionId);
                    var originalInput = execForRestart?.UserInput ?? "";
                    Guid? projectIdForRestart = execForRestart?.ProjectId;

                    // Fallback: if UserInput on the execution is empty, try to recover it
                    // from the paused state JSON (PausedGraphState serializes as camelCase).
                    if (string.IsNullOrWhiteSpace(originalInput) && execForRestart?.PausedStepData is not null)
                    {
                        try
                        {
                            var pauseDoc = JsonDocument.Parse(execForRestart.PausedStepData);
                            if (pauseDoc.RootElement.TryGetProperty("userInput", out var uiProp)
                                || pauseDoc.RootElement.TryGetProperty("UserInput", out uiProp))
                                originalInput = uiProp.GetString() ?? "";
                        }
                        catch { }
                    }

                    await _executor.AbortFromInteractionAsync(correlation.ExecutionId, db, correlation.TenantDbName);
                    await _executor.CancelQueuedInteractionsAsync(correlation.ExecutionId);

                    if (projectIdForRestart is not null)
                    {
                        var restartInput = string.IsNullOrWhiteSpace(clarification)
                            ? originalInput
                            : $"{originalInput}\n\nAclaracion del usuario: {clarification}";

                        // Se reinicia lo mismo: las variables de la ejecucion original
                        // (tematica, keyword...) tienen que seguir siendo las mismas.
                        // El pipeline corre en segundo plano: esperarlo aqui bloqueaba el
                        // resto de botones de Telegram hasta que terminaba.
                        var restartProjectId = projectIdForRestart.Value;
                        var restartTenant = correlation.TenantDbName;
                        var restartVariables = ExecutionVariables.Parse(execForRestart?.VariablesJson);
                        var restartTgConfig = await GetTgConfigAsync();
                        await _work.DispatchAsync($"restart {correlation.ExecutionId}", async w =>
                        {
                            await using var bgDb = w.Factory.Create(restartTenant);
                            try
                            {
                                await w.Executor.ExecuteAsync(
                                    restartProjectId, restartInput, bgDb, restartTenant,
                                    variableValues: restartVariables);
                            }
                            catch (Exception ex)
                            {
                                Console.WriteLine($"[TG-Update] Restart of project {restartProjectId} failed: {ex}");
                                if (restartTgConfig is not null)
                                    try { await w.Telegram.SendTextMessageAsync(restartTgConfig, $"⚠️ Error al reiniciar el pipeline: {ex.Message}"); }
                                    catch { /* non-critical */ }
                            }
                        });

                        var tgConfig = restartTgConfig;
                        if (tgConfig is not null)
                        {
                            var restartMsg = string.IsNullOrWhiteSpace(clarification)
                                ? "🔄 Pipeline reiniciado."
                                : $"🔄 Pipeline reiniciado con aclaracion: \"{clarification}\"";
                            try { await _telegram.SendTextMessageAsync(tgConfig, restartMsg); }
                            catch { /* non-critical */ }
                        }
                    }

                    correlation.IsResolved = true;
                    await _coreDb.SaveChangesAsync();
                    return;
                }

                // State: awaiting_abort_feedback — el pipeline ya se abortó y estamos esperando
                // el comentario del usuario sobre qué ha ido mal. Se guarda como feedback negativo
                // de la ejecución (base del bucle de aprendizaje) y se cierra la correlación.
                if (correlation.State == "awaiting_abort_feedback")
                {
                    var comment = text.Trim();
                    var skipped = comment.Length == 0
                        || comment is "-" or "."
                        || string.Equals(comment, "omitir", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(comment, "skip", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(comment, "no", StringComparison.OrdinalIgnoreCase);

                    if (!skipped)
                    {
                        try
                        {
                            var fb = new ExecutionFeedback
                            {
                                Id = Guid.NewGuid(),
                                ExecutionId = correlation.ExecutionId,
                                ProjectModuleId = correlation.ProjectModuleId == Guid.Empty ? null : correlation.ProjectModuleId,
                                Rating = "negative",
                                Comment = comment,
                                Source = "telegram_abort",
                                CreatedAt = DateTime.UtcNow,
                            };
                            db.ExecutionFeedbacks.Add(fb);
                            await db.SaveChangesAsync();

                            // Dispara el analista de aprendizaje en segundo plano (self-contained:
                            // crea su propio DbContext, así que no depende de este scope). Fire-and-forget.
                            var tenantForLearning = correlation.TenantDbName;
                            var feedbackId = fb.Id;
                            _ = Task.Run(() => _learning.AnalyzeAbortAsync(tenantForLearning, feedbackId));
                        }
                        catch (Exception ex)
                        {
                            Console.WriteLine($"[TG-Update] Failed to save abort feedback for execution {correlation.ExecutionId}: {ex.Message}");
                        }
                    }

                    correlation.IsResolved = true;
                    await _coreDb.SaveChangesAsync();

                    var tgConfigFb = await GetTgConfigAsync();
                    if (tgConfigFb is not null)
                    {
                        var msg = skipped
                            ? "👍 Ok, sin comentario. Ejecución abortada."
                            : "✅ Comentario guardado. Lo usaré para afinar las próximas ejecuciones. Gracias.";
                        try { await _telegram.SendTextMessageAsync(tgConfigFb, msg); }
                        catch { /* non-critical */ }
                    }
                    return;
                }

                // State: edit_select_provider — user is choosing which provider to use for the edit
                if (correlation.State == "edit_select_provider")
                {
                    var editState = ParseEditState(correlation.EditStateData) ?? new EditFlowState();
                    if (text.StartsWith("edit_provider:", StringComparison.OrdinalIgnoreCase))
                    {
                        var providerType = text["edit_provider:".Length..].Trim();
                        if (string.IsNullOrWhiteSpace(providerType))
                        {
                            await SendEditProviderChoicesAsync(correlation, db, await GetTgConfigAsync(), editState.OutputKind);
                            return;
                        }

                        editState.ProviderType = providerType;
                        correlation.State = "edit_select_model";
                        correlation.EditStateData = JsonSerializer.Serialize(editState);
                        await _coreDb.SaveChangesAsync();
                        await SendEditModelChoicesAsync(correlation, db, await GetTgConfigAsync(), editState.OutputKind, providerType);
                        return;
                    }

                    // User sent something else — re-prompt with provider buttons
                    await SendEditProviderChoicesAsync(correlation, db, await GetTgConfigAsync(), editState.OutputKind);
                    return;
                }

                // State: edit_select_model — user is choosing which model from the catalog to use
                if (correlation.State == "edit_select_model")
                {
                    var editState = ParseEditState(correlation.EditStateData) ?? new EditFlowState();
                    if (text.StartsWith("edit_model:", StringComparison.OrdinalIgnoreCase))
                    {
                        var modelId = text["edit_model:".Length..].Trim();
                        var moduleType = string.Equals(editState.OutputKind, "image", StringComparison.OrdinalIgnoreCase) ? "Image" : "Text";
                        var providerType = editState.ProviderType ?? "";
                        var catalogModel = ModelCatalog.GetByProviderAndModuleType(providerType, moduleType)
                            .FirstOrDefault(m => string.Equals(m.Id, modelId, StringComparison.OrdinalIgnoreCase));

                        if (catalogModel is null)
                        {
                            await SendEditModelChoicesAsync(correlation, db, await GetTgConfigAsync(), editState.OutputKind, editState.ProviderType);
                            return;
                        }

                        editState.SelectedModelName = catalogModel.Id;
                        correlation.State = "edit_awaiting_prompt";
                        correlation.EditStateData = JsonSerializer.Serialize(editState);
                        await _coreDb.SaveChangesAsync();

                        var tgConfig = await GetTgConfigAsync();
                        if (tgConfig is not null)
                        {
                            try
                            {
                                correlation.BotMessageId = await _telegram.SendTextMessageAsync(tgConfig,
                                    $"✏️ Modelo seleccionado: {catalogModel.DisplayName}\n¿Que quieres editar? Envia tu instruccion.");
                                await _coreDb.SaveChangesAsync();
                            }
                            catch { /* non-critical */ }
                        }
                        return;
                    }

                    // User sent something else — re-prompt with model buttons for the previously chosen provider
                    await SendEditModelChoicesAsync(correlation, db, await GetTgConfigAsync(), editState.OutputKind, editState.ProviderType);
                    return;
                }

                // State: edit_awaiting_prompt — user is sending the edit instruction
                if (correlation.State == "edit_awaiting_prompt")
                {
                    var editState = ParseEditState(correlation.EditStateData);
                    var tgConfig = await GetTgConfigAsync();
                    if (editState is null
                        || string.IsNullOrWhiteSpace(editState.ProviderType)
                        || string.IsNullOrWhiteSpace(editState.SelectedModelName))
                    {
                        if (tgConfig is not null)
                            try { await _telegram.SendTextMessageAsync(tgConfig, "⚠️ Estado de edicion perdido. Cancelando."); } catch { }
                        await ResetToWaitingAsync(correlation, tgConfig, sendButtons: true);
                        return;
                    }

                    var editPrompt = text.Trim();
                    EditOutputResult result;
                    try
                    {
                        result = await _executor.EditPausedOutputAsync(
                            correlation.ExecutionId,
                            editState.ProviderType,
                            editState.SelectedModelName,
                            editPrompt,
                            db,
                            correlation.TenantDbName);
                    }
                    catch (Exception ex)
                    {
                        result = new EditOutputResult { Success = false, Error = ex.Message };
                    }

                    if (tgConfig is not null)
                    {
                        if (!result.Success)
                        {
                            try { await _telegram.SendTextMessageAsync(tgConfig, $"⚠️ Error en edicion: {result.Error}"); }
                            catch { /* non-critical */ }
                        }
                        else
                        {
                            try
                            {
                                if (!string.IsNullOrWhiteSpace(result.TextResponse))
                                    await _telegram.SendTextMessageAsync(tgConfig, result.TextResponse);
                                foreach (var f in result.Files)
                                {
                                    if (f.ContentType.StartsWith("video/", StringComparison.OrdinalIgnoreCase))
                                        await _telegram.SendVideoAsync(tgConfig, f.Data, f.FileName);
                                    else
                                        await _telegram.SendPhotoAsync(tgConfig, f.Data, f.FileName);
                                }
                            }
                            catch { /* non-critical */ }
                        }
                    }

                    await ResetToWaitingAsync(correlation, tgConfig, sendButtons: true);
                    return;
                }

                // State: waiting — "Siguiente ejecución": cancel the current review as
                // "cancelado por usuario" and immediately launch the next planned topic.
                if (text == "next_execution" || text.Contains("Siguiente ejecución"))
                {
                    var execForNext = await db.ProjectExecutions.FindAsync(correlation.ExecutionId);
                    var projectIdForNext = execForNext?.ProjectId;

                    // Cancel the paused execution (status -> "Cancelled", logged as
                    // "Pipeline abortado por el usuario") and drop any queued interactions.
                    await _executor.AbortFromInteractionAsync(correlation.ExecutionId, db, correlation.TenantDbName);
                    await _executor.CancelQueuedInteractionsAsync(correlation.ExecutionId);
                    correlation.IsResolved = true;
                    await _coreDb.SaveChangesAsync();

                    var tgConfigNext = await GetTgConfigAsync();
                    if (tgConfigNext is not null)
                    {
                        try { await _telegram.SendTextMessageAsync(tgConfigNext, "🚫 Contenido cancelado por el usuario."); }
                        catch { /* non-critical */ }
                    }

                    if (projectIdForNext is { } projectId)
                    {
                        await LaunchNextThemeAsync(correlation, db, projectId, tgConfigNext);
                    }
                    else if (tgConfigNext is not null)
                    {
                        try { await _telegram.SendTextMessageAsync(tgConfigNext, "⚠️ No pude identificar el proyecto para lanzar la siguiente temática."); }
                        catch { /* non-critical */ }
                    }
                    return;
                }

                // State: waiting — process pipeline control buttons
                if (text == "abort" || text.Contains("Abortar"))
                {
                    await _executor.AbortFromInteractionAsync(correlation.ExecutionId, db, correlation.TenantDbName);
                    await _executor.CancelQueuedInteractionsAsync(correlation.ExecutionId);

                    // No cerramos la correlación todavía: pedimos un comentario de qué ha ido mal
                    // para guardarlo como feedback y que el sistema aprenda (bucle de aprendizaje).
                    correlation.State = "awaiting_abort_feedback";
                    await _coreDb.SaveChangesAsync();

                    var tgConfig = await GetTgConfigAsync();
                    if (tgConfig is not null)
                    {
                        try
                        {
                            correlation.BotMessageId = await _telegram.SendTextMessageAsync(tgConfig,
                                "❌ Pipeline abortado. ¿Qué ha ido mal? Escribe un comentario (citando este mensaje si hay mas pipelines abiertos) y lo usaré para afinar las próximas ejecuciones (o envía \"-\" para omitir).");
                            await _coreDb.SaveChangesAsync();
                        }
                        catch { /* non-critical */ }
                    }
                    return;
                }

                if (text == "restart" || text.Contains("Reiniciar"))
                {
                    correlation.State = "awaiting_restart";
                    await _coreDb.SaveChangesAsync();

                    var tgConfig = await GetTgConfigAsync();
                    if (tgConfig is not null)
                    {
                        try
                        {
                            correlation.BotMessageId = await _telegram.SendTextMessageAsync(tgConfig,
                                "🔄 Escribe una aclaracion para reiniciar el pipeline (citando este mensaje si hay mas pipelines abiertos), o envia \"ok\" para reiniciar sin cambios.");
                            await _coreDb.SaveChangesAsync();
                        }
                        catch { /* non-critical */ }
                    }
                    return;
                }

                if (text == "edit" || text.Contains("Editar"))
                {
                    var tgConfig = await GetTgConfigAsync();
                    var info = await _executor.GetPausedOutputInfoAsync(correlation.ExecutionId, db);
                    if (info is null)
                    {
                        if (tgConfig is not null)
                            try { await _telegram.SendTextMessageAsync(tgConfig, "⚠️ No hay output pausado para editar."); } catch { }
                        return;
                    }

                    var editState = new EditFlowState { OutputKind = info.OutputKind };
                    correlation.State = "edit_select_provider";
                    correlation.EditStateData = JsonSerializer.Serialize(editState);
                    await _coreDb.SaveChangesAsync();
                    await SendEditProviderChoicesAsync(correlation, db, tgConfig, info.OutputKind);
                    return;
                }

                if (text == "continue" || text.Contains("Continuar"))
                {
                    // "Continuar" with no extra text — keep the original behaviour: forward "continue" as the response.
                }

                // La pregunta se cierra ya, antes de reanudar: si el pipeline llega a otra
                // Interaccion, se envia al momento en vez de quedarse en cola detras de esta.
                Console.WriteLine($"[TG-Update] Resuming execution {correlation.ExecutionId}, moduleId={correlation.ProjectModuleId}");
                correlation.IsResolved = true;
                await _coreDb.SaveChangesAsync();

                // El resto del pipeline corre en segundo plano. Antes se esperaba aqui, dentro
                // del bucle de Telegram: mientras corria, ningun otro "Continuar" se atendia y
                // la ejecucion seguia en "Esperando" aunque ya se hubiera pulsado.
                var correlationId = correlation.Id;
                var executionId = correlation.ExecutionId;
                var tenant = correlation.TenantDbName;
                var tgConfigResume = await GetTgConfigAsync();
                await _work.DispatchAsync($"resume {executionId}", w =>
                    ResumeInBackgroundAsync(w, correlationId, executionId, tenant, text, normalizedChatId, tgConfigResume));
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[TG-Update] ERROR processing update for correlation {correlation.Id}: {ex}");

                // Resolve the correlation to prevent infinite error loops —
                // a failed resume should not block subsequent interactions
                try
                {
                    correlation.IsResolved = true;
                    await _coreDb.SaveChangesAsync();
                }
                catch { /* non-critical */ }

                // Try to notify the user about the error
                try
                {
                    var tgConfig = await GetTgConfigAsync();
                    if (tgConfig is not null)
                        await _telegram.SendTextMessageAsync(tgConfig, $"⚠️ Error al procesar respuesta: {ex.Message}");
                }
                catch { /* non-critical */ }
            }
        }

        /// <summary>
        /// Reclama este update de forma atomica y devuelve true solo la primera vez.
        /// Se respalda en la BD compartida (INSERT ... ON CONFLICT DO NOTHING) para que el
        /// guard siga valido entre reinicios y entre varias instancias del proceso. Devuelve
        /// true cuando no hay update_id sobre el que deduplicar (no hay nada que proteger).
        /// </summary>
        private async Task<bool> TryClaimUpdateAsync(string chatId, long? updateId)
        {
            if (updateId is not { } uid)
                return true; // sin update_id no hay nada sobre lo que deduplicar

            var updateKey = $"{chatId}:{uid}";
            var now = DateTime.UtcNow;

            int inserted;
            try
            {
                inserted = await _coreDb.Database.ExecuteSqlInterpolatedAsync($@"
                    INSERT INTO ""ProcessedTelegramUpdates"" (""UpdateKey"", ""ProcessedAt"")
                    VALUES ({updateKey}, {now})
                    ON CONFLICT (""UpdateKey"") DO NOTHING");
            }
            catch (Exception ex)
            {
                // Si el guard falla (p.ej. la tabla aun no existe), no bloquees el update:
                // es preferible arriesgar un duplicado a perder la interaccion del usuario.
                Console.WriteLine($"[TG-Update] Dedup guard error (processing anyway): {ex.Message}");
                return true;
            }

            if (inserted == 0)
                return false; // ya procesado por otra entrega/instancia

            // Poda oportunista: el volumen de updates es bajo y Telegram nunca reintenta uno
            // antiguo, asi que la tabla se mantiene pequena sin crecer sin limite.
            try
            {
                await _coreDb.Database.ExecuteSqlInterpolatedAsync($@"
                    DELETE FROM ""ProcessedTelegramUpdates"" WHERE ""ProcessedAt"" < {now.AddDays(-1)}");
            }
            catch { /* poda best-effort */ }

            return true;
        }

        /// <summary>
        /// Handles the user's reply to an "awaiting_planning" request: turns the message into a
        /// new planning (via the prompt planner, falling back to one prompt per line) and queues
        /// the resulting prompts so the next scheduled runs have topics to work on.
        /// </summary>
        private async Task HandlePlanningReplyAsync(
            TelegramCorrelation correlation, UserDbContext db, string instructions)
        {
            if (correlation.ProjectId is not { } projectId)
            {
                correlation.IsResolved = true;
                await _coreDb.SaveChangesAsync();
                return;
            }

            var project = await db.Projects
                .Include(p => p.TelegramConnection)
                .FirstOrDefaultAsync(p => p.Id == projectId);

            TelegramConfig? tgConfig = project?.TelegramConnection is null
                ? null
                : new TelegramConfig
                {
                    BotToken = project.TelegramConnection.BotToken,
                    ChatId = project.TelegramConnection.ChatId,
                };

            if (project is null)
            {
                correlation.IsResolved = true;
                await _coreDb.SaveChangesAsync();
                return;
            }

            // Prefer the AI planner; if it can't run (e.g. no OpenAI key) treat each non-empty
            // line the user sent as a literal prompt so the feature still works without a key.
            // El planificador devuelve, ademas del prompt, el valor de las variables
            // del pipeline para esa ejecucion. El fallback por lineas no puede darlos:
            // esos prompts corren con el valor por defecto de cada variable.
            List<PlannedPromptDraft> prompts;
            var result = await _planner.GenerateAsync(db, projectId, PlanningModel, PlanningCount, instructions);
            if (result.Success && result.Prompts.Count > 0)
            {
                prompts = result.Prompts;
            }
            else
            {
                prompts = instructions
                    .Split('\n')
                    .Select(l => l.Trim())
                    .Where(l => !string.IsNullOrWhiteSpace(l))
                    .Select(l => new PlannedPromptDraft(l, ExecutionVariables.NewMap()))
                    .ToList();
            }

            if (prompts.Count == 0)
            {
                if (tgConfig is not null)
                    try { await _telegram.SendTextMessageAsync(tgConfig, "⚠️ No pude generar ninguna temática. Vuelve a intentarlo describiendo los temas."); }
                    catch { /* non-critical */ }
                // Keep the correlation open so the user can retry.
                return;
            }

            var now = DateTime.UtcNow;
            var maxOrder = await db.PlannedPrompts
                .Where(p => p.ProjectId == projectId)
                .Select(p => (int?)p.OrderIndex)
                .MaxAsync() ?? -1;

            var idx = maxOrder + 1;
            foreach (var draft in prompts)
            {
                db.PlannedPrompts.Add(new PlannedPrompt
                {
                    Id = Guid.NewGuid(),
                    ProjectId = projectId,
                    OrderIndex = idx++,
                    Content = draft.Content,
                    Topic = draft.Topic,
                    VariablesJson = ExecutionVariables.Serialize(draft.Variables),
                    Status = PlannedPromptStatus.Pending,
                    CreatedAt = now,
                    UpdatedAt = now,
                });
            }
            await db.SaveChangesAsync();

            correlation.IsResolved = true;
            await _coreDb.SaveChangesAsync();

            if (tgConfig is not null)
            {
                // Se listan los temas elegidos para que el usuario vea en el chat que ha
                // planificado sin tener que abrir la cola.
                var topics = string.Join("\n", prompts.Select((d, i) =>
                    $"{i + 1}. {PromptPlannerService.TopicLabel(d.Topic, d.Content)}"));
                var confirm = $"✅ Nueva planificación creada con {prompts.Count} temática(s):\n{topics}\n\n" +
                    "Se usarán en las próximas ejecuciones programadas.";
                try { await _telegram.SendTextMessageAsync(tgConfig, confirm); }
                catch { /* non-critical */ }
            }
        }

        /// <summary>
        /// Consumes the next pending <see cref="PlannedPrompt"/> for the project and starts a
        /// fresh pipeline execution with it — the "Siguiente ejecución" action. When the queue is
        /// empty, asks the user (via Telegram) to plan new topics, mirroring an empty scheduled run.
        /// </summary>
        private async Task LaunchNextThemeAsync(
            TelegramCorrelation correlation, UserDbContext db, Guid projectId, TelegramConfig? tgConfig)
        {
            var nextPrompt = await db.PlannedPrompts
                .Where(p => p.ProjectId == projectId && p.Status == PlannedPromptStatus.Pending)
                .OrderBy(p => p.OrderIndex)
                .ThenBy(p => p.CreatedAt)
                .FirstOrDefaultAsync();

            if (nextPrompt is null)
            {
                await RequestNewPlanningAsync(projectId, correlation.TenantDbName, tgConfig);
                return;
            }

            if (tgConfig is not null)
            {
                try { await _telegram.SendTextMessageAsync(tgConfig, "⏭️ Lanzando la siguiente temática..."); }
                catch { /* non-critical */ }
            }

            // Cambia la tematica del prompt, no la configuracion del pipeline: la nueva
            // ejecucion arranca con las variables de la que se acaba de abortar, y encima
            // las que el planificador escribio para este prompt concreto.
            var abortedExecution = await db.ProjectExecutions.FindAsync(correlation.ExecutionId);
            var variables = ExecutionVariables.Merge(
                ExecutionVariables.Parse(abortedExecution?.VariablesJson),
                ExecutionVariables.Parse(nextPrompt.VariablesJson));
            var promptId = nextPrompt.Id;
            var content = nextPrompt.Content;
            var tenant = correlation.TenantDbName;

            // Se reserva ya: el pipeline corre en segundo plano y una segunda pulsacion no
            // debe coger la misma tematica mientras tanto. Si no llega a lanzarse, se devuelve.
            nextPrompt.Status = PlannedPromptStatus.Used;
            nextPrompt.UsedAt = DateTime.UtcNow;
            nextPrompt.UpdatedAt = DateTime.UtcNow;
            await db.SaveChangesAsync();

            // El pipeline nuevo corre en segundo plano para no bloquear el resto de Telegram.
            await _work.DispatchAsync($"next execution {projectId}", async w =>
            {
                await using var bgDb = w.Factory.Create(tenant);
                ProjectExecution newExecution;
                try
                {
                    newExecution = await w.Executor.ExecuteAsync(
                        projectId, content, bgDb, tenant, variableValues: variables);
                }
                catch (Exception ex)
                {
                    var failed = await bgDb.PlannedPrompts.FindAsync(promptId);
                    if (failed is not null)
                    {
                        failed.Status = PlannedPromptStatus.Pending;
                        failed.UsedAt = null;
                        failed.UpdatedAt = DateTime.UtcNow;
                        await bgDb.SaveChangesAsync();
                    }
                    if (tgConfig is not null)
                        try { await w.Telegram.SendTextMessageAsync(tgConfig, $"⚠️ Error al lanzar la siguiente temática: {ex.Message}"); }
                        catch { /* non-critical */ }
                    return;
                }

                var prompt = await bgDb.PlannedPrompts.FindAsync(promptId);
                if (prompt is null) return;
                prompt.ExecutionId = newExecution.Id;
                await bgDb.SaveChangesAsync();
            });
        }

        /// <summary>
        /// Reanuda la ejecucion con la respuesta del usuario y, al acabar, envia la siguiente
        /// interaccion en cola. Si falla antes de arrancar (la ejecucion sigue esperando), la
        /// pregunta se reabre con sus botones: antes quedaba cerrada y la ejecucion se quedaba
        /// en "Esperando" sin nada que pulsar.
        /// </summary>
        private static async Task ResumeInBackgroundAsync(
            TelegramWork w, Guid correlationId, Guid executionId, string tenant,
            string text, string chatId, TelegramConfig? tgConfig)
        {
            try
            {
                await using (var db = w.Factory.Create(tenant))
                {
                    await w.Executor.ResumeFromInteractionAsync(executionId, text, db, tenant);
                }
                await w.Executor.SendNextQueuedInteractionAsync(executionId, chatId);
                return;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[TG-Update] ERROR resuming execution {executionId} (correlation {correlationId}): {ex}");
                await RecoverFailedResumeAsync(w, correlationId, executionId, tenant, tgConfig, ex);
            }
        }

        private static async Task RecoverFailedResumeAsync(
            TelegramWork w, Guid correlationId, Guid executionId, string tenant,
            TelegramConfig? tgConfig, Exception error)
        {
            string? status = null;
            try
            {
                await using var db = w.Factory.Create(tenant);
                status = await db.ProjectExecutions
                    .AsNoTracking()
                    .Where(e => e.Id == executionId)
                    .Select(e => e.Status)
                    .FirstOrDefaultAsync();
            }
            catch { /* sin estado no se reabre */ }

            var correlation = status == "WaitingForInput"
                ? await w.CoreDb.TelegramCorrelations.FirstOrDefaultAsync(c => c.Id == correlationId)
                : null;

            if (correlation is null)
            {
                // Fallo a mitad del pipeline: la ejecucion ya no espera, solo queda avisar.
                if (tgConfig is not null)
                    try { await w.Telegram.SendTextMessageAsync(tgConfig, $"⚠️ Error al procesar respuesta: {error.Message}"); }
                    catch { /* non-critical */ }
                return;
            }

            correlation.IsResolved = false;
            correlation.State = "waiting";
            correlation.EditStateData = null;
            await w.CoreDb.SaveChangesAsync();

            if (tgConfig is null) return;
            try
            {
                correlation.BotMessageId = await w.Telegram.SendTextMessageWithOptionsAsync(tgConfig,
                    $"⚠️ No se pudo continuar: {error.Message}\nLa ejecución sigue esperando; puedes volver a intentarlo.",
                    ControlOptionsFor(correlation.Token));
                await w.CoreDb.SaveChangesAsync();
            }
            catch { /* non-critical */ }
        }

        /// <summary>
        /// Opens an "awaiting_planning" correlation and asks the user (via Telegram) for new topics
        /// when the prompt queue is empty. Only one request per project is kept open at a time.
        /// </summary>
        private async Task RequestNewPlanningAsync(Guid projectId, string tenantDbName, TelegramConfig? tgConfig)
        {
            if (tgConfig is null) return;

            var alreadyAsking = await _coreDb.TelegramCorrelations
                .AnyAsync(c => !c.IsResolved && c.State == "awaiting_planning" && c.ProjectId == projectId);
            if (alreadyAsking)
            {
                try
                {
                    await _telegram.SendTextMessageAsync(tgConfig,
                        "📭 No quedan temáticas planificadas. Ya hay una petición de planificación pendiente; " +
                        "respóndela para crear nuevos temas.");
                }
                catch { /* non-critical */ }
                return;
            }

            var correlation = new TelegramCorrelation
            {
                Id = Guid.NewGuid(),
                ExecutionId = Guid.Empty,
                ProjectModuleId = Guid.Empty,
                ProjectId = projectId,
                TenantDbName = tenantDbName,
                ChatId = tgConfig.ChatId,
                CreatedAt = DateTime.UtcNow,
                IsResolved = false,
                State = "awaiting_planning",
                Token = TelegramCallback.NewToken(),
                Label = "Planificacion de temas",
            };
            _coreDb.TelegramCorrelations.Add(correlation);
            await _coreDb.SaveChangesAsync();

            try
            {
                correlation.BotMessageId = await _telegram.SendTextMessageAsync(tgConfig,
                    $"📭 [#{correlation.Token}] No quedan temáticas planificadas.\n\n" +
                    "Responde a este mensaje (citándolo) con la temática de las próximas ejecuciones " +
                    "(p. ej. «Halloween») y buscaré los mejores temas para planificarlas. También puedes enviar varios prompts, uno por línea.");
                await _coreDb.SaveChangesAsync();
            }
            catch { /* non-critical */ }
        }

        /// <summary>
        /// Resultado de intentar atribuir un mensaje entrante a una interaccion abierta.
        /// <see cref="Ambiguous"/> solo se rellena cuando hay varias candidatas y el mensaje
        /// no trae ninguna pista (ni token, ni cita, ni hilo): entonces se pregunta al usuario.
        /// </summary>
        private record CorrelationResolution(
            TelegramCorrelation? Match,
            List<TelegramCorrelation> Ambiguous,
            string Reason);

        /// <summary>
        /// Decide a que interaccion pertenece el mensaje, por orden de fiabilidad:
        /// 1) token del boton pulsado, 2) mensaje citado (reply_to_message),
        /// 3) hilo del chat, 4) unica interaccion abierta. Si quedan varias y no hay pista,
        /// no se adivina: se devuelve la lista para preguntar al usuario.
        /// </summary>
        private async Task<CorrelationResolution> ResolveCorrelationAsync(
            string chatId, IncomingTelegramUpdate update, string? token, bool isCallback)
        {
            var candidates = await _coreDb.TelegramCorrelations
                .Where(c => !c.IsResolved && c.ChatId == chatId && c.State != "queued")
                .OrderBy(c => c.CreatedAt) // FIFO: la mas antigua primero
                .Take(20)
                .ToListAsync();

            Console.WriteLine($"[TG-Update] ResolveCorrelation: {candidates.Count} candidate(s) for chatId={chatId}");
            foreach (var c in candidates)
                Console.WriteLine($"  Candidate {c.Id}: token={c.Token}, execId={c.ExecutionId}, module={c.ProjectModuleId}, "
                    + $"state={c.State}, thread={c.MessageThreadId}, botMsg={c.BotMessageId}, created={c.CreatedAt:O}");

            var empty = new List<TelegramCorrelation>();

            // 1) Token explicito del boton: no hay nada que adivinar.
            if (!string.IsNullOrWhiteSpace(token))
            {
                var byToken = candidates.FirstOrDefault(c =>
                    string.Equals(c.Token, token, StringComparison.OrdinalIgnoreCase));

                // El token basta para identificar la pregunta: si el chat guardado no coincide
                // con el del update (conexion configurada como "@canal" frente al id numerico
                // que manda Telegram), se busca por token en cualquier chat. Antes el clic se
                // descartaba en silencio y la ejecucion se quedaba esperando.
                if (byToken is null)
                {
                    byToken = await _coreDb.TelegramCorrelations
                        .Where(c => !c.IsResolved && c.State != "queued" && c.Token == token)
                        .OrderBy(c => c.CreatedAt)
                        .FirstOrDefaultAsync();
                    if (byToken is not null)
                    {
                        Console.WriteLine($"[TG-Update] Token {token} matched correlation {byToken.Id} in chat "
                            + $"'{byToken.ChatId}' (update chat {chatId}); storing the update chat id");
                        byToken.ChatId = chatId;
                        await _coreDb.SaveChangesAsync();
                    }
                }

                if (byToken is not null && await IsUsableAsync(byToken))
                    return new CorrelationResolution(byToken, empty, "token");

                // El boton pertenece a una interaccion que ya no esta abierta: se ignora
                // en vez de aplicarlo a otra (era la causa de las respuestas cruzadas).
                return new CorrelationResolution(null, empty, "token_cerrado");
            }

            // 2) Respuesta citada al mensaje del bot.
            if (update.ReplyToMessageId is { } replyId)
            {
                var partKey = TelegramCorrelation.PartKey(replyId);
                var byReply = candidates.FirstOrDefault(c => c.BotMessageId == replyId
                    || c.PreviousPartIds?.Contains(partKey) == true);
                if (byReply is not null && await IsUsableAsync(byReply))
                    return new CorrelationResolution(byReply, empty, "cita");
            }

            // 3) Hilo (forum topic) de la ejecucion.
            if (update.MessageThreadId is { } threadId)
            {
                foreach (var c in candidates.Where(c => c.MessageThreadId == threadId))
                {
                    if (await IsUsableAsync(c))
                        return new CorrelationResolution(c, empty, "hilo");
                }

                // Mensaje dentro de un hilo sin interaccion viva: no se traslada a otra ejecucion.
                return new CorrelationResolution(null, empty, "hilo_sin_interaccion");
            }

            // 4) Sin pistas: solo vale si queda una unica interaccion abierta.
            var usable = new List<TelegramCorrelation>();
            foreach (var candidate in candidates)
            {
                // Descarta textos enviados antes de que existiera la pregunta (mensajes viejos).
                // Las pulsaciones de boton estan exentas: siempre son intencionadas.
                if (update.MessageDate is { } sentAt && !isCallback
                    && sentAt < candidate.CreatedAt - TimeSpan.FromSeconds(5))
                {
                    Console.WriteLine($"[TG-Update] Skipping correlation {candidate.Id}: message is older than correlation");
                    continue;
                }

                if (await IsUsableAsync(candidate))
                    usable.Add(candidate);
            }

            if (usable.Count == 0)
                return new CorrelationResolution(null, empty, "sin_candidatas");
            if (usable.Count == 1)
                return new CorrelationResolution(usable[0], empty, "unica");

            // Las correlaciones creadas antes de este cambio no tienen token: se les asigna
            // ahora para poder referenciarlas en los botones de desambiguacion.
            var sinToken = usable.Where(c => string.IsNullOrWhiteSpace(c.Token)).ToList();
            if (sinToken.Count > 0)
            {
                foreach (var c in sinToken)
                    c.Token = TelegramCallback.NewToken();
                await _coreDb.SaveChangesAsync();
            }

            return new CorrelationResolution(null, usable, "ambigua");
        }

        /// <summary>
        /// Comprueba que la correlacion sigue viva y cierra las que quedaron colgadas
        /// (ejecucion borrada o que ya no esta esperando input).
        /// </summary>
        private async Task<bool> IsUsableAsync(TelegramCorrelation candidate)
        {
            // En estos estados fuera de banda la ejecucion puede no estar en WaitingForInput.
            if (candidate.State is "awaiting_restart" or "awaiting_abort_feedback" or "edit_select_provider"
                or "edit_select_model" or "edit_awaiting_prompt" or "awaiting_planning")
                return true;

            await using var db = _factory.Create(candidate.TenantDbName);
            var execution = await db.ProjectExecutions
                .AsNoTracking()
                .FirstOrDefaultAsync(e => e.Id == candidate.ExecutionId);

            if (execution is null)
            {
                Console.WriteLine($"[TG-Update] Resolving stale correlation {candidate.Id}: execution not found");
                candidate.IsResolved = true;
                await _coreDb.SaveChangesAsync();
                return false;
            }

            if (execution.Status != "WaitingForInput")
            {
                Console.WriteLine($"[TG-Update] Resolving stale correlation {candidate.Id}: execution status is '{execution.Status}', not WaitingForInput");
                candidate.IsResolved = true;
                await _coreDb.SaveChangesAsync();
                return false;
            }

            return true;
        }

        /// <summary>
        /// Guarda el texto suelto del usuario y le pregunta a cual de las interacciones abiertas
        /// pertenece. Es la red de seguridad para quien responde sin citar y sin hilos.
        /// </summary>
        private async Task AskWhichInteractionAsync(
            string chatId, string text, List<TelegramCorrelation> candidates)
        {
            var config = await GetChatConfigAsync(candidates[0]);
            if (config is null)
            {
                Console.WriteLine($"[TG-Update] Ambiguous reply in chat {chatId} but no Telegram config available");
                return;
            }

            // Un unico pendiente por chat: un texto nuevo sustituye al anterior.
            var existing = await _coreDb.TelegramPendingReplies
                .FirstOrDefaultAsync(r => r.ChatId == chatId);
            if (existing is null)
            {
                _coreDb.TelegramPendingReplies.Add(new TelegramPendingReply
                {
                    ChatId = chatId,
                    Text = text,
                    CreatedAt = DateTime.UtcNow,
                });
            }
            else
            {
                existing.Text = text;
                existing.CreatedAt = DateTime.UtcNow;
            }
            await _coreDb.SaveChangesAsync();

            var buttons = candidates
                .Select(c => (
                    Label: $"#{c.Token} · {c.Label ?? "Interaccion"}",
                    CallbackData: TelegramCallback.Build(TelegramCallback.Pick, c.Token)))
                .ToList();

            try
            {
                await _telegram.SendTextMessageWithOptionsAsync(config,
                    $"🤔 Hay {candidates.Count} interacciones esperando respuesta y tu mensaje no cita ninguna.\n"
                    + "¿A cual corresponde? (para la proxima, responde citando el mensaje del bot)",
                    buttons);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[TG-Update] Could not ask for disambiguation: {ex.Message}");
            }
        }

        /// <summary>
        /// El usuario ha elegido a que interaccion pertenece el texto que dejo pendiente:
        /// se recupera y se procesa como si hubiera llegado citando ese mensaje.
        /// </summary>
        private async Task HandleAmbiguityChoiceAsync(string chatId, string? token, string callbackQueryId)
        {
            var correlation = string.IsNullOrWhiteSpace(token)
                ? null
                : await _coreDb.TelegramCorrelations.FirstOrDefaultAsync(c =>
                    !c.IsResolved && c.ChatId == chatId && c.Token == token);

            var config = correlation is null ? null : await GetChatConfigAsync(correlation);
            if (config is not null)
            {
                try { await _telegram.AnswerCallbackQueryAsync(config.BotToken, callbackQueryId); }
                catch { /* non-critical */ }
            }

            var pending = await _coreDb.TelegramPendingReplies.FirstOrDefaultAsync(r => r.ChatId == chatId);

            if (correlation is null || pending is null)
            {
                if (config is not null)
                {
                    try
                    {
                        await _telegram.SendTextMessageAsync(config,
                            "⚠️ Ya no tengo guardado ese mensaje (o la interaccion se cerro). Vuelve a enviarlo.");
                    }
                    catch { /* non-critical */ }
                }
                return;
            }

            // Un pendiente muy viejo casi seguro ya no corresponde a nada: se descarta.
            var text = pending.Text;
            var stale = DateTime.UtcNow - pending.CreatedAt > TimeSpan.FromHours(6);
            _coreDb.TelegramPendingReplies.Remove(pending);
            await _coreDb.SaveChangesAsync();

            if (stale)
            {
                if (config is not null)
                {
                    try { await _telegram.SendTextMessageAsync(config, "⚠️ El mensaje pendiente era demasiado antiguo. Vuelve a enviarlo."); }
                    catch { /* non-critical */ }
                }
                return;
            }

            if (!await IsUsableAsync(correlation))
            {
                if (config is not null)
                {
                    try { await _telegram.SendTextMessageAsync(config, "⚠️ Esa interaccion ya no esta abierta."); }
                    catch { /* non-critical */ }
                }
                return;
            }

            await HandleCorrelationAsync(correlation, text, callbackQueryId: null, chatId);
        }

        /// <summary>
        /// Avisa de que el boton pulsado pertenece a una interaccion ya cerrada, en lugar de
        /// dejar al usuario con el spinner y sin respuesta.
        /// </summary>
        private async Task NotifyClosedInteractionAsync(string chatId, string? token, string callbackQueryId)
        {
            if (string.IsNullOrWhiteSpace(token))
                return;

            // Se busca tambien entre las resueltas: solo se necesita el bot token del chat.
            // Por token y no por chat: el chat guardado puede ser "@canal".
            var any = await _coreDb.TelegramCorrelations
                .Where(c => c.Token == token)
                .OrderByDescending(c => c.CreatedAt)
                .FirstOrDefaultAsync();
            if (any is null) return;

            var config = await GetChatConfigAsync(any);
            if (config is null) return;

            try { await _telegram.AnswerCallbackQueryAsync(config.BotToken, callbackQueryId); }
            catch { /* non-critical */ }

            try
            {
                await _telegram.SendTextMessageAsync(config, $"ℹ️ La interaccion #{token} ya esta cerrada.");
            }
            catch { /* non-critical */ }

            if (any.BotMessageId is { } messageId)
            {
                try { await _telegram.ClearMessageKeyboardAsync(config.BotToken, chatId, messageId); }
                catch { /* non-critical */ }
            }
        }

        /// <summary>
        /// Configuracion de Telegram de la correlacion, respetando su hilo cuando lo tiene.
        /// </summary>
        private async Task<TelegramConfig?> GetChatConfigAsync(TelegramCorrelation correlation)
        {
            await using var db = _factory.Create(correlation.TenantDbName);

            var projectId = correlation.ProjectId;
            if (projectId is null)
            {
                var exec = await db.ProjectExecutions.AsNoTracking()
                    .FirstOrDefaultAsync(e => e.Id == correlation.ExecutionId);
                projectId = exec?.ProjectId;
            }
            if (projectId is null) return null;

            var proj = await db.Projects
                .AsNoTracking()
                .Include(p => p.TelegramConnection)
                .FirstOrDefaultAsync(p => p.Id == projectId);
            if (proj?.TelegramConnection is null) return null;

            return new TelegramConfig
            {
                BotToken = proj.TelegramConnection.BotToken,
                ChatId = proj.TelegramConnection.ChatId,
                MessageThreadId = correlation.MessageThreadId,
            };
        }

        /// <summary>
        /// Retira el teclado del mensaje de una interaccion que deja de estar abierta.
        /// </summary>
        private async Task ClearCorrelationKeyboardAsync(TelegramCorrelation correlation, TelegramConfig? config)
        {
            if (correlation.BotMessageId is not { } messageId || config is null)
                return;

            try { await _telegram.ClearMessageKeyboardAsync(config.BotToken, correlation.ChatId, messageId); }
            catch { /* non-critical */ }
        }

        private static EditFlowState? ParseEditState(string? json)
        {
            if (string.IsNullOrWhiteSpace(json)) return null;
            try { return JsonSerializer.Deserialize<EditFlowState>(json); }
            catch { return null; }
        }

        private async Task SendEditProviderChoicesAsync(
            TelegramCorrelation correlation,
            UserDbContext db,
            TelegramConfig? tgConfig,
            string outputKind)
        {
            if (tgConfig is null) return;

            var moduleType = string.Equals(outputKind, "image", StringComparison.OrdinalIgnoreCase) ? "Image" : "Text";

            // Providers with at least one model of this type in the catalog
            var catalogProviders = ModelCatalog.GetProvidersForModuleType(moduleType)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            // Providers for which the tenant has an API Key configured
            var tenantProviders = await db.ApiKeys
                .Select(k => k.ProviderType)
                .Distinct()
                .ToListAsync();

            var providers = tenantProviders
                .Where(p => catalogProviders.Contains(p))
                .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (providers.Count == 0)
            {
                try
                {
                    await _telegram.SendTextMessageAsync(tgConfig,
                        $"⚠️ No tienes API Keys configuradas para proveedores con modelos de tipo {moduleType}.");
                }
                catch { /* non-critical */ }
                await ResetToWaitingAsync(correlation, tgConfig, sendButtons: true);
                return;
            }

            var buttons = providers
                .Select(p => (p, TelegramCallback.Build(TelegramCallback.EditProvider, correlation.Token, p)))
                .ToList();

            try
            {
                await _telegram.SendTextMessageWithOptionsAsync(tgConfig,
                    $"🔌 Elige el proveedor para editar ({moduleType.ToLowerInvariant()}):",
                    buttons);
            }
            catch { /* non-critical */ }
        }

        private async Task SendEditModelChoicesAsync(
            TelegramCorrelation correlation,
            UserDbContext db,
            TelegramConfig? tgConfig,
            string outputKind,
            string? providerType)
        {
            if (tgConfig is null) return;

            if (string.IsNullOrWhiteSpace(providerType))
            {
                // Provider was lost — go back to provider selection
                correlation.State = "edit_select_provider";
                await _coreDb.SaveChangesAsync();
                await SendEditProviderChoicesAsync(correlation, db, tgConfig, outputKind);
                return;
            }

            var moduleType = string.Equals(outputKind, "image", StringComparison.OrdinalIgnoreCase) ? "Image" : "Text";

            // Verify the tenant still has an API Key for this provider
            var hasApiKey = await db.ApiKeys.AnyAsync(k => k.ProviderType == providerType);
            if (!hasApiKey)
            {
                try
                {
                    await _telegram.SendTextMessageAsync(tgConfig,
                        $"⚠️ Ya no tienes API Key para {providerType}.");
                }
                catch { /* non-critical */ }
                correlation.State = "edit_select_provider";
                await _coreDb.SaveChangesAsync();
                await SendEditProviderChoicesAsync(correlation, db, tgConfig, outputKind);
                return;
            }

            var models = ModelCatalog.GetByProviderAndModuleType(providerType, moduleType).ToList();
            if (models.Count == 0)
            {
                try
                {
                    await _telegram.SendTextMessageAsync(tgConfig,
                        $"⚠️ {providerType} no tiene modelos de tipo {moduleType} en el catalogo.");
                }
                catch { /* non-critical */ }
                correlation.State = "edit_select_provider";
                await _coreDb.SaveChangesAsync();
                await SendEditProviderChoicesAsync(correlation, db, tgConfig, outputKind);
                return;
            }

            var buttons = models
                .Select(m => (m.DisplayName, TelegramCallback.Build(TelegramCallback.EditModel, correlation.Token, m.Id)))
                .ToList();

            try
            {
                await _telegram.SendTextMessageWithOptionsAsync(tgConfig,
                    $"🎨 Elige un modelo de {providerType} para editar:",
                    buttons);
            }
            catch { /* non-critical */ }
        }

        private async Task ResetToWaitingAsync(
            TelegramCorrelation correlation,
            TelegramConfig? tgConfig,
            bool sendButtons)
        {
            correlation.State = "waiting";
            correlation.EditStateData = null;
            await _coreDb.SaveChangesAsync();

            if (sendButtons && tgConfig is not null)
            {
                try
                {
                    // El nuevo mensaje pasa a ser el "ancla" de esta interaccion: es el que
                    // el usuario citara si responde por texto.
                    correlation.BotMessageId = await _telegram.SendTextMessageWithOptionsAsync(tgConfig,
                        "¿Que quieres hacer ahora?", ControlOptionsFor(correlation.Token));
                    await _coreDb.SaveChangesAsync();
                }
                catch { /* non-critical */ }
            }
        }
    }
}
