using Server.Models;
using Server.Services.Agents;
using Xunit;

namespace Server.Tests.Agentes;

/// <summary>
/// Parte pura del agente: prompt con indicaciones y skills, lectura de la decision JSON del
/// modelo, validacion de cupo y dia local para el cupo diario.
/// </summary>
public class AgentBrainTests
{
    private static readonly Guid SkillA = Guid.Parse("11111111-1111-1111-1111-111111111111");

    private static SkillView Skill(int? max, int used) =>
        new(SkillA, "Post Instagram", "QUE HACE: publica un post", ["tematica"], max, used);

    [Fact]
    public void Prompt_IncluyeIndicacionesSkillsYCupo()
    {
        var agent = new Agent
        {
            Name = "CM", Role = "Community manager", Tasks = "Publicar a diario",
            Responsibilities = "La cuenta de Instagram", TimeZone = "Europe/Madrid",
        };

        var prompt = AgentBrain.BuildSystemPrompt(agent, [Skill(3, 1)], new DateTime(2026, 11, 30, 9, 0, 0));

        Assert.Contains("[Actua como]\nCommunity manager", prompt);
        Assert.Contains("[Tus tareas]\nPublicar a diario", prompt);
        Assert.Contains("[De que te responsabilizas]\nLa cuenta de Instagram", prompt);
        Assert.Contains(SkillA.ToString(), prompt);
        Assert.Contains("te quedan 2 de 3 usos hoy", prompt);
        Assert.Contains("variables: tematica", prompt);
        Assert.Contains("QUE HACE: publica un post", prompt);
    }

    [Fact]
    public void Prompt_SinSkills_LoDice()
    {
        var prompt = AgentBrain.BuildSystemPrompt(new Agent { Name = "X", TimeZone = "UTC" }, [], DateTime.UtcNow);
        Assert.Contains("No tienes skills asignadas", prompt);
    }

    [Fact]
    public void Decision_LeeRespuestaAccionesYTareas()
    {
        var raw = $$"""
        ```json
        {"reply": "Lanzo el post", "actions": [{"skill_id": "{{SkillA}}", "prompt": "Post sobre otoño", "variables": {"tematica": "otoño", "n": 3}, "reason": "toca hoy"}], "tasks_update": "Publicar dos veces"}
        ```
        """;

        var d = AgentBrain.ParseDecision(raw);

        Assert.Equal("Lanzo el post", d.Reply);
        var a = Assert.Single(d.Actions);
        Assert.Equal(SkillA, a.ProjectId);
        Assert.Equal("Post sobre otoño", a.Prompt);
        Assert.Equal("otoño", a.Variables["tematica"]);
        Assert.Equal("3", a.Variables["n"]);
        Assert.Equal("toca hoy", a.Reason);
        Assert.Equal("Publicar dos veces", d.TasksUpdate);
    }

    [Fact]
    public void Decision_TextoLibre_NoEjecutaNada()
    {
        var d = AgentBrain.ParseDecision("Hoy no hay nada que hacer.");
        Assert.Equal("Hoy no hay nada que hacer.", d.Reply);
        Assert.Empty(d.Actions);
        Assert.Null(d.TasksUpdate);
    }

    [Fact]
    public void Decision_AccionConIdInvalido_SeDescarta()
    {
        var d = AgentBrain.ParseDecision("""{"reply":"ok","actions":[{"skill_id":"no-es-guid","prompt":"x"}],"tasks_update":null}""");
        Assert.Empty(d.Actions);
        Assert.Null(d.TasksUpdate);
    }

    [Fact]
    public void Validar_SinCupo_SeRechaza()
    {
        var skills = new Dictionary<Guid, SkillView> { [SkillA] = Skill(2, 2) };
        var reason = AgentBrain.Validate(new AgentAction(SkillA, "x", [], null), skills);
        Assert.Contains("sin cupo", reason);
    }

    [Fact]
    public void Validar_SinLimite_SePermite()
    {
        var skills = new Dictionary<Guid, SkillView> { [SkillA] = Skill(null, 50) };
        Assert.Null(AgentBrain.Validate(new AgentAction(SkillA, "x", [], null), skills));
    }

    [Fact]
    public void Validar_SkillNoAsignada_SeRechaza()
    {
        var reason = AgentBrain.Validate(new AgentAction(Guid.NewGuid(), "x", [], null), new Dictionary<Guid, SkillView>());
        Assert.Contains("no esta asignada", reason);
    }

    [Fact]
    public void Validar_PromptVacio_SeRechaza()
    {
        var skills = new Dictionary<Guid, SkillView> { [SkillA] = Skill(null, 0) };
        Assert.Contains("vacio", AgentBrain.Validate(new AgentAction(SkillA, " ", [], null), skills));
    }

    [Fact]
    public void DiaLocal_EmpiezaALaMedianocheDeLaZonaDelAgente()
    {
        // 30 nov 2026, 23:30 UTC = 1 dic 00:30 en Madrid (UTC+1): el dia del cupo ya es el 1.
        var start = AgentBrain.LocalDayStartUtc(new DateTime(2026, 11, 30, 23, 30, 0, DateTimeKind.Utc), "Europe/Madrid");
        Assert.Equal(new DateTime(2026, 11, 30, 23, 0, 0, DateTimeKind.Utc), start);
    }

    [Fact]
    public void DiaLocal_ZonaDesconocida_UsaUtc()
    {
        var start = AgentBrain.LocalDayStartUtc(new DateTime(2026, 11, 30, 15, 0, 0, DateTimeKind.Utc), "Zona/Inventada");
        Assert.Equal(new DateTime(2026, 11, 30, 0, 0, 0, DateTimeKind.Utc), start);
    }

    [Theory]
    [InlineData("Completed", AgentRunStatus.Completed)]
    [InlineData("Failed", AgentRunStatus.Failed)]
    [InlineData("Cancelled", AgentRunStatus.Failed)]
    [InlineData("WaitingForInput", AgentRunStatus.Running)]
    public void EstadoDeEjecucion_SeTraduceAlDelUso(string execution, string expected) =>
        Assert.Equal(expected, AgentRuntime.MapExecutionStatus(execution));

    [Theory]
    [InlineData("""{"reply":"Aquí está el informe:","actions":[],"informe":[{"pagina":"/a","posicion":20.1}]}""", "- pagina: /a, posicion: 20.1")]
    [InlineData("""{"reply":"Aquí está el informe:","actions":[]}""" + "\n\n- /a: 20.1", "- /a: 20.1")]
    [InlineData("""{"reply":["Aquí está el informe","/a: 20.1"],"actions":[]}""", "- /a: 20.1")]
    public void ContenidoFueraDeReply_SeRecupera(string raw, string expected)
    {
        var decision = AgentBrain.ParseDecision(raw);
        Assert.Contains("Aquí está el informe", decision.Reply);
        Assert.EndsWith(expected, decision.Reply);
        Assert.False(AgentBrain.IsUnfinished(decision));
    }

    [Fact]
    public void RespuestaCompleta_NoAnadeCamposExtra() =>
        Assert.Equal("Hecho.", AgentBrain.ParseDecision("""{"reply":"Hecho.","thoughts":"interno"}""").Reply);

    [Fact]
    public void Callback_AprobarYRechazar()
    {
        var id = Guid.NewGuid();
        Assert.True(AgentRuntime.TryParseCallback(AgentRuntime.CallbackApprove + id.ToString("N"), out var r1, out var ok1));
        Assert.Equal(id, r1);
        Assert.True(ok1);
        Assert.True(AgentRuntime.TryParseCallback(AgentRuntime.CallbackReject + id.ToString("N"), out _, out var ok2));
        Assert.False(ok2);
        Assert.False(AgentRuntime.TryParseCallback("continue|abc", out _, out _));
        // Cabe en los 64 bytes de callback_data de Telegram.
        Assert.True((AgentRuntime.CallbackApprove + id.ToString("N")).Length <= 64);
    }
}
