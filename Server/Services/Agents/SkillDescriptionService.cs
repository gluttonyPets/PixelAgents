using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Server.Data;
using Server.Models;
using Server.Services.Ai;

namespace Server.Services.Agents
{
    /// <summary>
    /// Genera la descripcion exacta de un pipeline como skill de agente. Se hace con un
    /// modelo barato (Configuracion &gt; Agentes) a partir del "plano" del pipeline: sus
    /// modulos, configuracion, conexiones y variables. El plano tambien da la huella
    /// (<see cref="Project.SkillDescriptionHash"/>) que dice si la descripcion esta al dia.
    /// </summary>
    public class SkillDescriptionService
    {
        private const int MaxConfigChars = 1500;
        private const int MaxBlueprintChars = 30000;

        private readonly ITenantDbContextFactory _factory;
        private readonly IAiProviderRegistry _registry;
        private readonly ILogger<SkillDescriptionService> _log;

        public SkillDescriptionService(ITenantDbContextFactory factory, IAiProviderRegistry registry,
            ILogger<SkillDescriptionService> log)
        {
            _factory = factory;
            _registry = registry;
            _log = log;
        }

        public const string SystemPrompt = @"Eres un analista tecnico. Recibes el plano de un pipeline de IA (modulos, configuracion, conexiones y variables) y escribes la descripcion EXACTA de lo que hace, para que un agente autonomo decida si usarlo como herramienta.

Escribe en espanol, en texto plano, con estas secciones y nada mas:
QUE HACE: una o dos frases con el resultado final.
ENTRADA: que prompt espera (tema, instrucciones, datos...) y las variables que admite.
PASOS: los pasos en orden, en una linea cada uno.
SALIDA Y EFECTOS: lo que produce (texto, imagen, video...) y cualquier efecto externo (publica en redes, envia mensajes, crea entradas en una tienda...). Si pide aprobacion humana por Telegram o pausa, dilo.
CUANDO USARLO: una frase.

No inventes nada que no este en el plano. Maximo 220 palabras.";

        /// <summary>Plano determinista del pipeline: misma entrada, mismo texto, misma huella.</summary>
        public static string BuildBlueprint(Project project, IEnumerable<ProjectModule> modules,
            IEnumerable<ModuleConnection> connections, IEnumerable<ProjectVariable> variables)
        {
            var sb = new StringBuilder();
            sb.AppendLine($"Pipeline: {project.Name}");
            if (!string.IsNullOrWhiteSpace(project.Description)) sb.AppendLine($"Descripcion del usuario: {project.Description}");
            if (!string.IsNullOrWhiteSpace(project.Context)) sb.AppendLine($"Contexto: {Cut(project.Context!, MaxConfigChars)}");
            sb.AppendLine($"Tipo: {project.ProjectType}" + (project.TriggerType is null ? "" : $" ({project.TriggerType})"));

            var vars = variables.OrderBy(v => v.SortOrder).ThenBy(v => v.Key).ToList();
            if (vars.Count > 0)
            {
                sb.AppendLine("Variables:");
                foreach (var v in vars)
                    sb.AppendLine($"- {v.Key} ({v.Type})" + (string.IsNullOrWhiteSpace(v.Description) ? "" : $": {v.Description}"));
            }

            var ordered = modules.OrderBy(m => m.PosX).ThenBy(m => m.PosY).ThenBy(m => m.Id).ToList();
            var names = ordered.ToDictionary(m => m.Id, m => m.StepName ?? m.AiModule?.Name ?? m.Id.ToString());
            sb.AppendLine("Modulos:");
            foreach (var m in ordered)
            {
                var ai = m.AiModule;
                sb.Append($"- {names[m.Id]} [{ai?.ModuleType}");
                if (!string.IsNullOrWhiteSpace(ai?.ProviderType) && !string.IsNullOrWhiteSpace(ai?.ModelName))
                    sb.Append($", {ai!.ProviderType}/{ai.ModelName}");
                sb.Append(']');
                if (!m.IsActive) sb.Append(" (desactivado)");
                if (m.SubProjectId is not null) sb.Append($" (sub-pipeline {m.SubProjectId})");
                sb.AppendLine();
                if (!string.IsNullOrWhiteSpace(ai?.Description)) sb.AppendLine($"  descripcion: {ai!.Description}");
                if (!string.IsNullOrWhiteSpace(ai?.Configuration)) sb.AppendLine($"  config base: {Cut(ai!.Configuration!, MaxConfigChars)}");
                if (!string.IsNullOrWhiteSpace(m.Configuration)) sb.AppendLine($"  config: {Cut(m.Configuration!, MaxConfigChars)}");
            }

            var conns = connections
                .Where(c => names.ContainsKey(c.FromModuleId) && names.ContainsKey(c.ToModuleId))
                .Select(c => $"- {names[c.FromModuleId]}.{c.FromPort} -> {names[c.ToModuleId]}.{c.ToPort}")
                .OrderBy(s => s, StringComparer.Ordinal)
                .ToList();
            if (conns.Count > 0)
            {
                sb.AppendLine("Conexiones:");
                foreach (var c in conns) sb.AppendLine(c);
            }

            return Cut(sb.ToString(), MaxBlueprintChars);
        }

        public static string Hash(string blueprint) =>
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(blueprint))).ToLowerInvariant();

        private static string Cut(string s, int max) => s.Length <= max ? s : s[..max] + "...";

        /// <summary>Carga el pipeline con todo lo que entra en su plano.</summary>
        public static async Task<(Project Project, string Blueprint)?> LoadBlueprintAsync(
            UserDbContext db, Guid projectId, CancellationToken ct = default)
        {
            var project = await db.Projects.FirstOrDefaultAsync(p => p.Id == projectId && p.DeletedAt == null, ct);
            if (project is null) return null;
            var modules = await db.ProjectModules.Include(m => m.AiModule)
                .Where(m => m.ProjectId == projectId).ToListAsync(ct);
            var connections = await db.ModuleConnections.Where(c => c.ProjectId == projectId).ToListAsync(ct);
            var variables = await db.ProjectVariables.Where(v => v.ProjectId == projectId).ToListAsync(ct);
            return (project, BuildBlueprint(project, modules, connections, variables));
        }

        /// <summary>True si la descripcion falta o el pipeline cambio desde que se genero.</summary>
        public static async Task<bool> IsStaleAsync(UserDbContext db, Guid projectId, CancellationToken ct = default)
        {
            var loaded = await LoadBlueprintAsync(db, projectId, ct);
            if (loaded is null) return false;
            var (project, blueprint) = loaded.Value;
            return string.IsNullOrWhiteSpace(project.SkillDescription) || project.SkillDescriptionHash != Hash(blueprint);
        }

        /// <summary>
        /// Genera y guarda la descripcion. Sin <paramref name="force"/>, no hace nada si ya
        /// esta al dia. Devuelve el error, o null si fue bien.
        /// </summary>
        public async Task<string?> GenerateAsync(UserDbContext db, Guid projectId, bool force, CancellationToken ct = default)
        {
            var loaded = await LoadBlueprintAsync(db, projectId, ct);
            if (loaded is null) return "Pipeline no encontrado.";
            var (project, blueprint) = loaded.Value;
            var hash = Hash(blueprint);
            if (!force && !string.IsNullOrWhiteSpace(project.SkillDescription) && project.SkillDescriptionHash == hash)
                return null;

            var model = await AgentAi.ResolveModelAsync(db, null, null,
                AgentSettingKeys.DescriptionProvider, AgentSettingKeys.DescriptionModel, ct);
            if (model is null)
                return "No hay modelo para generar descripciones: configura uno en Configuracion > Agentes o anade una API key de OpenAI, Anthropic o Google.";

            var (text, error) = await AgentAi.CompleteAsync(db, _registry, model.Value.Provider, model.Value.Model,
                SystemPrompt, blueprint, 1200, ct);
            if (text is null)
            {
                _log.LogWarning("No se pudo generar la descripcion del pipeline {ProjectId}: {Error}", projectId, error);
                return error;
            }

            project.SkillDescription = text;
            project.SkillDescriptionHash = hash;
            project.SkillDescriptionUpdatedAt = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
            return null;
        }

        /// <summary>Genera en segundo plano (con su propio DbContext) las descripciones
        /// que falten o esten desactualizadas.</summary>
        public void GenerateInBackground(string tenantDbName, IEnumerable<Guid> projectIds)
        {
            var ids = projectIds.Distinct().ToList();
            if (ids.Count == 0) return;
            _ = Task.Run(async () =>
            {
                try
                {
                    await using var db = _factory.Create(tenantDbName);
                    foreach (var id in ids)
                        await GenerateAsync(db, id, force: false);
                }
                catch (Exception ex)
                {
                    _log.LogError(ex, "Fallo generando descripciones de skills en segundo plano");
                }
            });
        }
    }
}
