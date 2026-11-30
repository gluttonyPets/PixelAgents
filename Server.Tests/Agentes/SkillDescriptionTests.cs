using Microsoft.EntityFrameworkCore;
using Server.Data;
using Server.Models;
using Server.Services.Agents;
using Xunit;

namespace Server.Tests.Agentes;

/// <summary>
/// El plano del pipeline (lo que lee el modelo barato para describirlo) es determinista y su
/// huella cambia cuando cambia el pipeline: asi se sabe si la descripcion esta al dia.
/// </summary>
public class SkillDescriptionTests
{
    private static UserDbContext CreateDb(string name) =>
        new(new DbContextOptionsBuilder<UserDbContext>().UseInMemoryDatabase(name).Options);

    private static async Task<Guid> SeedAsync(UserDbContext db)
    {
        var projectId = Guid.NewGuid();
        var textModule = new AiModule { Id = Guid.NewGuid(), Name = "Redactor", ProviderType = "OpenAI", ModuleType = "Text", ModelName = "gpt-4o-mini", Configuration = "{\"prompt\":\"Escribe un post\"}" };
        var publish = new AiModule { Id = Guid.NewGuid(), Name = "Publicar", ProviderType = "System", ModuleType = "Publish", ModelName = "" };
        db.AiModules.AddRange(textModule, publish);
        db.Projects.Add(new Project { Id = projectId, Name = "Post diario", Description = "Post en Instagram", CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow });
        var m1 = new ProjectModule { Id = Guid.NewGuid(), ProjectId = projectId, AiModuleId = textModule.Id, PosX = 0 };
        var m2 = new ProjectModule { Id = Guid.NewGuid(), ProjectId = projectId, AiModuleId = publish.Id, PosX = 300 };
        db.ProjectModules.AddRange(m1, m2);
        db.ModuleConnections.Add(new ModuleConnection { Id = Guid.NewGuid(), ProjectId = projectId, FromModuleId = m1.Id, FromPort = "output", ToModuleId = m2.Id, ToPort = "input" });
        db.ProjectVariables.Add(new ProjectVariable { Id = Guid.NewGuid(), ProjectId = projectId, Key = "tematica", Description = "Tema del post" });
        await db.SaveChangesAsync();
        return projectId;
    }

    [Fact]
    public async Task Plano_DescribeModulosConexionesYVariables()
    {
        await using var db = CreateDb(nameof(Plano_DescribeModulosConexionesYVariables));
        var id = await SeedAsync(db);

        var (_, blueprint) = (await SkillDescriptionService.LoadBlueprintAsync(db, id))!.Value;

        Assert.Contains("Pipeline: Post diario", blueprint);
        Assert.Contains("- tematica (text): Tema del post", blueprint);
        Assert.Contains("- Redactor [Text, OpenAI/gpt-4o-mini]", blueprint);
        Assert.Contains("Escribe un post", blueprint);
        Assert.Contains("Redactor.output -> Publicar.input", blueprint);
        // El modulo de texto (x=0) va antes que el de publicar (x=300).
        Assert.True(blueprint.IndexOf("Redactor [", StringComparison.Ordinal) < blueprint.IndexOf("Publicar [", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Huella_CambiaAlCambiarElPipeline()
    {
        await using var db = CreateDb(nameof(Huella_CambiaAlCambiarElPipeline));
        var id = await SeedAsync(db);
        var (project, blueprint) = (await SkillDescriptionService.LoadBlueprintAsync(db, id))!.Value;

        project.SkillDescription = "Publica un post";
        project.SkillDescriptionHash = SkillDescriptionService.Hash(blueprint);
        await db.SaveChangesAsync();
        Assert.False(await SkillDescriptionService.IsStaleAsync(db, id));

        var module = await db.ProjectModules.Include(m => m.AiModule).FirstAsync(m => m.AiModule.Name == "Redactor");
        module.Configuration = "{\"prompt\":\"Escribe un hilo\"}";
        await db.SaveChangesAsync();
        Assert.True(await SkillDescriptionService.IsStaleAsync(db, id));
    }

    [Fact]
    public async Task SinDescripcion_EstaDesactualizada()
    {
        await using var db = CreateDb(nameof(SinDescripcion_EstaDesactualizada));
        var id = await SeedAsync(db);
        Assert.True(await SkillDescriptionService.IsStaleAsync(db, id));
    }
}
