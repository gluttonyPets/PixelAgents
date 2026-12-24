using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Server.Data;
using Server.Models;
using Server.Services.Telegram;

namespace Server.Services.Agents
{
    /// <summary>
    /// Primer filtro de los updates de Telegram: si llegan al bot de un agente, los atiende
    /// el agente (conversacion y botones Aprobar/Rechazar). Lo que no es suyo (las
    /// interacciones de un pipeline que comparta ese bot) sigue al <see cref="TelegramUpdateHandler"/>.
    /// </summary>
    public class AgentTelegramRouter
    {
        private readonly AgentBotDirectory _directory;
        private readonly AgentRuntime _runtime;
        private readonly CoreDbContext _coreDb;
        private readonly TelegramService _telegram;
        private readonly ILogger<AgentTelegramRouter> _log;

        public AgentTelegramRouter(AgentBotDirectory directory, AgentRuntime runtime, CoreDbContext coreDb,
            TelegramService telegram, ILogger<AgentTelegramRouter> log)
        {
            _directory = directory;
            _runtime = runtime;
            _coreDb = coreDb;
            _telegram = telegram;
            _log = log;
        }

        /// <summary>True si el update era de un agente y ya esta atendido.</summary>
        public async Task<bool> TryHandleAsync(JsonElement json, AgentBot? bot)
        {
            if (bot is null) return false;

            var update = TelegramService.ParseIncomingUpdate(json);
            if (string.IsNullOrWhiteSpace(update.Text) || string.IsNullOrWhiteSpace(update.ChatId))
                return false;
            var chatId = update.ChatId.Trim();
            var isCallback = !string.IsNullOrWhiteSpace(update.CallbackQueryId);

            // Botones de otro flujo (interacciones de pipeline) en el mismo bot: no son nuestros.
            var isRunCallback = AgentRuntime.TryParseCallback(update.Text, out var runId, out var approved);
            var isChangeCallback = AgentRuntime.TryParseChangeCallback(update.Text, out var changeId, out var changeApproved);
            var isAgentCallback = isRunCallback || isChangeCallback;
            if (isCallback && !isAgentCallback) return false;

            // Respuesta citada a una pregunta de un pipeline: la atiende el flujo de interacciones.
            if (!isCallback && update.ReplyToMessageId is { } replyTo)
            {
                var partKey = TelegramCorrelation.PartKey(replyTo);
                if (await _coreDb.TelegramCorrelations.AnyAsync(c => !c.IsResolved && c.ChatId == chatId
                        && (c.BotMessageId == replyTo || (c.PreviousPartIds != null && c.PreviousPartIds.Contains(partKey)))))
                    return false;
            }

            // Solo el chat configurado en el agente puede hablar con el: el bot es publico.
            var allowedChat = await _telegram.ResolveNumericChatIdAsync(bot.BotToken, bot.ChatId);
            if (!string.Equals(allowedChat, chatId, StringComparison.Ordinal))
            {
                _log.LogWarning("[AgentBot] Mensaje ignorado de un chat no autorizado ({ChatId}) para el agente {AgentId}", chatId, bot.AgentId);
                return true;
            }

            if (!await TryClaimAsync(chatId, TelegramService.GetUpdateId(json)))
                return true;

            var config = new TelegramConfig { BotToken = bot.BotToken, ChatId = chatId };

            if (isCallback)
            {
                try { await _telegram.AnswerCallbackQueryAsync(bot.BotToken, update.CallbackQueryId!); } catch { }
                if (update.MessageId is { } msgId)
                    try { await _telegram.ClearMessageKeyboardAsync(bot.BotToken, chatId, msgId); } catch { }
                var result = isChangeCallback
                    ? await _runtime.ResolveChangeAsync(bot.TenantDbName, changeId, changeApproved)
                    : await _runtime.ResolveApprovalAsync(bot.TenantDbName, runId, approved);
                try { await _telegram.SendTextMessageAsync(config, result); } catch { }
                return true;
            }

            var text = update.Text!.Trim();
            if (text.Equals("/start", StringComparison.OrdinalIgnoreCase))
            {
                try { await _telegram.SendTextMessageAsync(config, "Hola, aqui estoy. Escribeme lo que necesites o ajusta mis tareas."); } catch { }
                return true;
            }

            // El turno llama a un modelo: no se bloquea el bucle de updates mientras piensa.
            _ = Task.Run(async () =>
            {
                try { await _runtime.HandleUserMessageAsync(bot.TenantDbName, bot.AgentId, text); }
                catch (Exception ex) { _log.LogError(ex, "[AgentBot] Fallo atendiendo un mensaje al agente {AgentId}", bot.AgentId); }
            });
            return true;
        }

        /// <summary>Misma deduplicacion que el flujo de pipelines (tabla ProcessedTelegramUpdates).</summary>
        private async Task<bool> TryClaimAsync(string chatId, long? updateId)
        {
            if (updateId is not { } uid) return true;
            var key = $"agent:{chatId}:{uid}";
            try
            {
                var inserted = await _coreDb.Database.ExecuteSqlInterpolatedAsync($@"
                    INSERT INTO ""ProcessedTelegramUpdates"" (""UpdateKey"", ""ProcessedAt"")
                    VALUES ({key}, {DateTime.UtcNow})
                    ON CONFLICT (""UpdateKey"") DO NOTHING");
                return inserted > 0;
            }
            catch
            {
                return true;
            }
        }
    }
}
