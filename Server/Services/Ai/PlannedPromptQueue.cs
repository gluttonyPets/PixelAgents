using Microsoft.EntityFrameworkCore;
using Server.Data;
using Server.Models;

namespace Server.Services.Ai;

/// <summary>Alta en lote de ejecuciones al final de la cola del planificador.</summary>
public static class PlannedPromptQueue
{
    public static async Task<List<PlannedPrompt>> AppendAsync(
        UserDbContext db, Guid projectId, IEnumerable<PlannedPromptDraft> drafts, CancellationToken ct = default)
    {
        var now = DateTime.UtcNow;
        var next = (await db.PlannedPrompts
            .Where(p => p.ProjectId == projectId)
            .Select(p => (int?)p.OrderIndex)
            .MaxAsync(ct) ?? -1) + 1;

        var created = drafts.Select(draft => new PlannedPrompt
        {
            Id = Guid.NewGuid(),
            ProjectId = projectId,
            OrderIndex = next++,
            Content = draft.Content,
            Topic = draft.Topic,
            VariablesJson = ExecutionVariables.Serialize(draft.Variables),
            Status = PlannedPromptStatus.Pending,
            CreatedAt = now,
            UpdatedAt = now,
        }).ToList();

        db.PlannedPrompts.AddRange(created);
        await db.SaveChangesAsync(ct);
        return created;
    }
}
