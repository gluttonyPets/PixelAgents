using Server.Models;

namespace Server.Services.Ai;

public enum NodeStatus { Pending, Ready, Running, Completed, Failed, Paused, Skipped }

/// <summary>Runtime representation of a module in the execution graph.</summary>
public class ModuleNode
{
    public Guid ModuleId { get; }
    public ProjectModule ProjectModule { get; }
    public AiModule AiModule => ProjectModule.AiModule;
    public string ModuleType => AiModule.ModuleType;

    public NodeStatus Status { get; set; } = NodeStatus.Pending;
    public List<InputPort> InputPorts { get; } = [];
    public List<OutputPort> OutputPorts { get; } = [];

    public StepOutput? Output { get; set; }
    public StepExecution? StepExecution { get; set; }
    public decimal Cost { get; set; }

    /// <summary>
    /// Puertos de salida cuya rama no se ejecuta (la decide el modulo, p. ej.
    /// el Condicional). Sus conexiones se marcan muertas al completar el nodo.
    /// </summary>
    public HashSet<string> BlockedOutputPorts { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Rectangulo de loop al que pertenece este modulo (es parte de su
    /// cuerpo y se ejecuta una vez por parte), o null.</summary>
    public LoopFrames.FrameInfo? LoopFrame { get; set; }

    /// <summary>Si este nodo es un orquestador loop con rectangulo, lo que contiene.</summary>
    public LoopFrames.FrameInfo? OwnedLoopFrame { get; set; }

    public ModuleNode(ProjectModule pm)
    {
        ModuleId = pm.Id;
        ProjectModule = pm;
    }

    public bool CanStartWithoutInputs => ModuleType switch
    {
        // Source modules: their handlers produce output without consuming
        // upstream data, so they must auto-start even without inputs wired.
        "Start" or "StaticText" or "FileUpload" or FileDirectoryIndex.ModuleType
            or Handlers.SearchConsoleModuleHandler.Type => true,
        // Scene can be a pure source when it has no template-variable ports wired.
        "Scene" => InputPorts.Count == 0,
        // Amazon Seller es una fuente de datos; si se le conecta una entrada (ASINs,
        // SKUs, pedidos...) espera a recibirla.
        Handlers.AmazonSellerModuleHandler.Type => InputPorts.Count == 0,
        // Igual el modulo Shopify: fuente de datos que, con una entrada conectada
        // (busqueda, SKUs, JSON de producto...), espera a recibirla.
        Handlers.ShopifyStoreModuleHandler.Type => InputPorts.Count == 0,
        _ => false,
    };

    /// <summary>
    /// True cuando todas las conexiones de entrada del nodo vienen de ramas
    /// descartadas por un condicional: el nodo es inalcanzable y no debe
    /// ejecutarse (se marcara como Skipped).
    /// </summary>
    public bool IsUnreachable
    {
        get
        {
            var incoming = InputPorts.SelectMany(p => p.Connections).ToList();
            return incoming.Count > 0 && incoming.All(c => c.IsDead);
        }
    }

    /// <summary>True when this node can be marked Ready from its current inputs.</summary>
    public bool CanBecomeReady => (CanStartWithoutInputs
        || (InputPorts.Count > 0 && !IsUnreachable && InputPorts.All(p => p.IsSatisfied)))
        && LoopDriverDone;

    /// <summary>
    /// Un modulo del cuerpo de un loop no puede empezar hasta que el orquestador
    /// loop haya decidido cuantas vueltas hay, aunque no reciba nada de el
    /// directamente (p. ej. el video, que recibe la imagen del modulo de imagen).
    /// </summary>
    private bool LoopDriverDone =>
        LoopFrame is null || LoopFrame.Driver.Status == NodeStatus.Completed;
}

/// <summary>An input port on a module node.</summary>
public class InputPort
{
    public string PortId { get; set; } = "";
    public string DataType { get; set; } = "any";
    public bool IsRequired { get; set; }
    public bool AllowMultiple { get; set; }

    /// <summary>Connections feeding this port (wired from ModuleConnection).</summary>
    public List<PortConnection> Connections { get; } = [];

    /// <summary>Data received from completed upstream modules.</summary>
    public List<PortData> ReceivedData { get; } = [];

    /// <summary>
    /// Satisfied when every connected upstream has delivered its data (fan-in:
    /// N upstreams → wait for N). Optional ports and ports with no connections
    /// don't block — preserves the original pipeline semantics. Las conexiones
    /// muertas (rama descartada por un condicional) no cuentan: si no lo
    /// hicieran, un nodo alimentado por dos ramas se quedaria esperando para
    /// siempre a la que ya no va a ejecutarse.
    /// </summary>
    public bool IsSatisfied => ReceivedData.Count >= Connections.Count(c => !c.IsDead) || !IsRequired;
}

/// <summary>An output port on a module node.</summary>
public class OutputPort
{
    public string PortId { get; set; } = "";
    public string DataType { get; set; } = "any";

    /// <summary>Connections from this port to downstream input ports.</summary>
    public List<PortConnection> Connections { get; } = [];

    /// <summary>Data produced after module completes.</summary>
    public PortData? Data { get; set; }
}

/// <summary>A directed edge between an output port and an input port.</summary>
public class PortConnection
{
    public Guid ConnectionId { get; set; }
    public ModuleNode SourceNode { get; set; } = null!;
    public string SourcePortId { get; set; } = "";
    public ModuleNode TargetNode { get; set; } = null!;
    public string TargetPortId { get; set; } = "";
    /// <summary>Optional JSON schema agreed on this edge; used to steer the
    /// upstream producer and to disaggregate the downstream consumer.</summary>
    public string? Format { get; set; }

    /// <summary>
    /// Arista muerta: su origen decidio no propagar datos por este puerto (rama
    /// descartada por un modulo Condicional). No entrega datos ni bloquea al
    /// nodo destino.
    /// </summary>
    public bool IsDead { get; set; }
}

/// <summary>A unit of data flowing between ports.</summary>
public class PortData
{
    public string DataType { get; set; } = "any";
    public string? TextContent { get; set; }
    public List<OutputFile>? Files { get; set; }
    public StepOutput? FullOutput { get; set; }
    public string? SourcePortId { get; set; }
}
