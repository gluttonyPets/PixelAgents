using Server.Models;
using Server.Services.Ai;
using Xunit;

namespace Server.Tests.PlanificadorTematicas;

/// <summary>
/// Tematicas automaticas: cuando se acaba la cola, el planificador lee todas las
/// ejecuciones pasadas y propone las siguientes sin que nadie le diga el tema.
/// </summary>
public class TematicasAutomaticasTests
{
    [Fact]
    public void El_prompt_incluye_el_historial_completo_como_cosa_ya_hecha()
    {
        var historial = new List<string> { "(2026-11-01) Prompt: gatos | Resultado: video sobre gatos" };

        var prompt = PromptPlannerService.BuildPlannerPrompt(
            10, "decide tu", null, Array.Empty<ProjectVariable>(), executionHistory: historial);

        Assert.Contains("Historial completo de ejecuciones pasadas", prompt);
        Assert.Contains("video sobre gatos", prompt);
    }

    [Fact]
    public void Sin_historial_no_aparece_el_bloque()
    {
        var prompt = PromptPlannerService.BuildPlannerPrompt(
            3, "halloween", null, Array.Empty<ProjectVariable>());

        Assert.DoesNotContain("Historial completo", prompt);
    }

    [Fact]
    public void La_linea_del_historial_se_recorta_y_aplana()
    {
        var linea = PromptPlannerService.FormatHistoryLine(
            new DateTime(2026, 11, 2), "linea 1\nlinea 2", new string('x', 1000));

        Assert.StartsWith("(2026-11-02) Prompt: linea 1 linea 2 | Resultado: ", linea);
        Assert.EndsWith("...", linea);
        Assert.True(linea.Length < 700);
    }

    [Fact]
    public void Una_ejecucion_sin_prompt_ni_resumen_no_aporta_linea()
    {
        Assert.Equal("", PromptPlannerService.FormatHistoryLine(DateTime.UtcNow, null, "  "));
    }
}
