using System.Text.Json;
using Server.Models;

namespace Server.Services.Ai;

/// <summary>
/// Builds and manages the runtime execution graph from ProjectModules and ModuleConnections.
/// Replaces all branch logic, sceneInputs, templateInputs, etc.
/// </summary>
public class ExecutionGraph
{
    public Dictionary<Guid, ModuleNode> Nodes { get; } = [];
    public Guid ProjectId { get; set; }
    public Guid ExecutionId { get; set; }
    public string WorkspacePath { get; set; } = "";
    public string? UserInput { get; set; }
    /// <summary>Archivos de entrada de la ejecucion (los que trae un trigger). Solo
    /// existen en memoria en la ejecucion original: el modulo de Inicio los emite y
    /// a partir de ahi quedan guardados como archivos de su paso.</summary>
    public IReadOnlyList<Handlers.ProducedFile> InputFiles { get; set; } = [];
    /// <summary>Formato exigido al resultado del pipeline por quien lo ha lanzado (motor de
    /// tematicas). Lo reciben los modulos de texto terminales.</summary>
    public string? OutputContract { get; set; }
    /// <summary>Tenant-level mandatory rules joined into a single block, injected
    /// into every AI provider call. Es el bloque sin excepciones; lo que recibe
    /// cada modulo lo resuelve <see cref="ModuleRules.MandatoryRulesFor"/>.</summary>
    public string? MandatoryRules { get; set; }

    /// <summary>Reglas propias activas del tenant, sueltas, para poder rehacer el
    /// bloque de un modulo que tenga alguna excepcion.</summary>
    public IReadOnlyList<Rule> TenantRules { get; set; } = [];

    /// <summary>Claves de regla que no recibe cada modulo del catalogo
    /// (tabla RuleExceptions). Vacio = todas las reglas aplican a todos.</summary>
    public IReadOnlyDictionary<Guid, IReadOnlySet<string>> RuleExceptionsByModule { get; set; } =
        new Dictionary<Guid, IReadOnlySet<string>>();

    /// <summary>Valores efectivos de las variables del pipeline para esta ejecucion
    /// ("tematica", "keyword"...). Se resuelven una vez al arrancar y los comparten
    /// todos los modulos: se sustituyen en sus prompts y se inyectan como bloque.</summary>
    public IReadOnlyDictionary<string, string> Variables { get; set; } = ExecutionVariables.None;

    /// <summary>Bloque etiquetado con esas variables, listo para el system prompt.</summary>
    public string? VariablesBlock { get; set; }

    /// <summary>Definicion de esas variables (tipo, directorio y carpeta elegida). Los
    /// valores solos no bastan para el nodo Directorio: necesita saber cuales son de
    /// tipo carpeta y a que biblioteca apuntan.</summary>
    public IReadOnlyList<ProjectVariable> VariableDefinitions { get; set; } = [];

    /// <summary>Aprendizajes activos del proyecto en JSON (ProjectLearningDoc.ActiveLearningsJson).
    /// Se carga una vez por ejecución; cada nodo filtra los que le aplican para inyectarlos.</summary>
    public string? ActiveLearningsJson { get; set; }

    /// <summary>
    /// Build the execution graph from DB entities.
    /// </summary>
    public static ExecutionGraph Build(
        List<ProjectModule> modules,
        List<ModuleConnection> connections)
    {
        var graph = new ExecutionGraph();

        // 1. Create nodes
        foreach (var pm in modules)
        {
            if (!pm.IsActive) continue;
            var node = new ModuleNode(pm);
            graph.Nodes[pm.Id] = node;
        }

        // 2. Discover ports from connections + known required ports
        // First, register ports that appear in connections
        foreach (var conn in connections)
        {
            if (!graph.Nodes.TryGetValue(conn.FromModuleId, out var fromNode)) continue;
            if (!graph.Nodes.TryGetValue(conn.ToModuleId, out var toNode)) continue;

            // Ensure output port exists on source
            var outputPort = fromNode.OutputPorts.FirstOrDefault(p => p.PortId == conn.FromPort);
            if (outputPort is null)
            {
                outputPort = new OutputPort
                {
                    PortId = conn.FromPort,
                    DataType = InferDataType(conn.FromPort),
                };
                fromNode.OutputPorts.Add(outputPort);
            }

            // Ensure input port exists on target
            var inputPort = toNode.InputPorts.FirstOrDefault(p => p.PortId == conn.ToPort);
            if (inputPort is null)
            {
                inputPort = new InputPort
                {
                    PortId = conn.ToPort,
                    DataType = InferDataType(conn.ToPort),
                    IsRequired = true,
                    AllowMultiple = conn.ToPort.StartsWith("input_scene_") || conn.ToPort.StartsWith("input_tpl_"),
                };
                toNode.InputPorts.Add(inputPort);
            }

            // Wire the connection
            var portConn = new PortConnection
            {
                ConnectionId = conn.Id,
                SourceNode = fromNode,
                SourcePortId = conn.FromPort,
                TargetNode = toNode,
                TargetPortId = conn.ToPort,
                Format = string.IsNullOrWhiteSpace(conn.Format) ? null : conn.Format,
            };
            outputPort.Connections.Add(portConn);
            inputPort.Connections.Add(portConn);
        }

        // 3. Add standard output ports for modules with no outgoing connections
        // (e.g., terminal modules still need their output port for StepOutput)
        foreach (var node in graph.Nodes.Values)
        {
            EnsureStandardOutputPorts(node);
        }

        // 4. Rectangulos de loop: que modulos quedan dentro de cada orquestador loop.
        LoopFrames.Wire(graph);

        return graph;
    }

    /// <summary>Marks initial runnable nodes. Only Start modules may run without inputs.</summary>
    public void MarkInitialReadyNodes()
    {
        foreach (var node in Nodes.Values.Where(n => n.Status == NodeStatus.Pending && n.CanStartWithoutInputs))
            node.Status = NodeStatus.Ready;
    }

    /// <summary>Returns all nodes explicitly marked Ready.</summary>
    public List<ModuleNode> GetReadyNodes()
    {
        return Nodes.Values
            .Where(n => n.Status == NodeStatus.Ready)
            .ToList();
    }

    /// <summary>
    /// After a node completes, deliver data to downstream input ports and mark
    /// only satisfied downstream modules as Ready.
    /// </summary>
    public void CompleteNodeAndPrepareDownstream(ModuleNode completedNode)
    {
        PortDataResolver.ResolveOutputPorts(completedNode);
        ApplyConditionalBranching(completedNode);

        var touchedTargets = new HashSet<ModuleNode>();
        foreach (var outputPort in completedNode.OutputPorts)
        {
            // Rama descartada: sus aristas quedan muertas y no entregan datos.
            if (completedNode.BlockedOutputPorts.Contains(outputPort.PortId))
            {
                foreach (var conn in outputPort.Connections)
                    conn.IsDead = true;
                continue;
            }

            if (outputPort.Data is null) continue;

            // La salida del loop no sale con el orquestador: sale cuando acaba el
            // cuerpo del rectangulo (ver DeliverLoopOutput).
            if (completedNode.OwnedLoopFrame is not null && outputPort.PortId == LoopFrames.OutputPort)
                continue;

            foreach (var conn in outputPort.Connections)
            {
                var targetPort = conn.TargetNode.InputPorts
                    .FirstOrDefault(p => p.PortId == conn.TargetPortId);
                targetPort?.ReceivedData.Add(outputPort.Data);
                touchedTargets.Add(conn.TargetNode);
            }
        }

        foreach (var target in touchedTargets)
            MarkReadyIfSatisfied(target);

        // El orquestador loop desbloquea todo el cuerpo de su rectangulo, tambien
        // los modulos que no reciben nada de el directamente.
        if (completedNode.OwnedLoopFrame is { } owned)
            foreach (var member in owned.Members)
                MarkReadyIfSatisfied(member);

        if (completedNode.LoopFrame is { } frame)
            DeliverLoopOutput(frame);
    }

    /// <summary>
    /// Cuando termina el ultimo modulo del cuerpo de un loop, entrega por la salida
    /// del loop (puerto del orquestador) lo que produjeron los ultimos de dentro.
    /// Una sola vez: al reanudar una ejecucion se vuelven a completar nodos.
    /// </summary>
    private void DeliverLoopOutput(LoopFrames.FrameInfo frame)
    {
        if (frame.Delivered) return;

        var data = LoopFrames.BuildOutput(frame);
        if (data is null) return;
        frame.Delivered = true;

        var port = frame.Driver.OutputPorts.FirstOrDefault(p => p.PortId == LoopFrames.OutputPort);
        if (port is null) return;

        port.Data = data;
        foreach (var conn in port.Connections)
        {
            var targetPort = conn.TargetNode.InputPorts.FirstOrDefault(p => p.PortId == conn.TargetPortId);
            targetPort?.ReceivedData.Add(data);
            MarkReadyIfSatisfied(conn.TargetNode);
        }
    }

    /// <summary>
    /// Recupera la rama viva de un nodo Condicional cuando el executor no ha
    /// pasado los puertos bloqueados: pasa al reconstruir un grafo pausado o
    /// reintentado, donde el nodo ya viene completo desde la BD y lo unico que
    /// queda del veredicto es el metadato de su salida.
    /// </summary>
    private static void ApplyConditionalBranching(ModuleNode node)
    {
        if (node.ModuleType != ConditionalBranching.ModuleType) return;
        if (node.BlockedOutputPorts.Count > 0) return;

        var met = ConditionalBranching.ReadConditionMet(node.Output);
        if (met is null) return;

        foreach (var portId in ConditionalBranching.BlockedPortsFor(met.Value))
            node.BlockedOutputPorts.Add(portId);
    }

    /// <summary>
    /// Marca como <see cref="NodeStatus.Skipped"/> todo nodo pendiente cuyas
    /// entradas vengan solo de ramas descartadas por un condicional, y propaga
    /// el corte a sus propios sucesores hasta alcanzar un punto fijo. Un nodo
    /// que ademas recibe datos de una rama viva NO se salta: se ejecuta con lo
    /// que le llega por esa rama.
    /// </summary>
    /// <returns>Los nodos saltados en esta pasada (para registrarlos como pasos).</returns>
    public List<ModuleNode> SkipUnreachableNodes()
    {
        var skipped = new List<ModuleNode>();
        bool changed;

        do
        {
            changed = false;
            foreach (var node in Nodes.Values)
            {
                if (node.Status != NodeStatus.Pending) continue;
                if (!node.IsUnreachable) continue;

                node.Status = NodeStatus.Skipped;
                foreach (var conn in node.OutputPorts.SelectMany(p => p.Connections))
                    conn.IsDead = true;

                skipped.Add(node);
                changed = true;
            }
        }
        while (changed);

        return skipped;
    }

    public void MarkReadyIfSatisfied(ModuleNode node)
    {
        if (node.Status == NodeStatus.Pending && node.CanBecomeReady)
            node.Status = NodeStatus.Ready;
    }

    public void RefreshReadyNodes()
    {
        foreach (var node in Nodes.Values)
            MarkReadyIfSatisfied(node);
    }

    /// <summary>Mark a failed node and cascade failure to all unreachable downstream nodes.</summary>
    public void CascadeFailure(ModuleNode failedNode)
    {
        var visited = new HashSet<Guid>();
        var queue = new Queue<ModuleNode>();

        // Start from all direct downstream nodes
        foreach (var outputPort in failedNode.OutputPorts)
        foreach (var conn in outputPort.Connections)
        {
            if (visited.Add(conn.TargetNode.ModuleId))
                queue.Enqueue(conn.TargetNode);
        }

        while (queue.Count > 0)
        {
            var node = queue.Dequeue();
            if (node.Status is NodeStatus.Completed or NodeStatus.Running)
                continue;

            node.Status = NodeStatus.Failed;

            foreach (var outputPort in node.OutputPorts)
            foreach (var conn in outputPort.Connections)
            {
                if (visited.Add(conn.TargetNode.ModuleId))
                    queue.Enqueue(conn.TargetNode);
            }
        }
    }

    /// <summary>True when all nodes are in a terminal state.</summary>
    public bool IsComplete => Nodes.Values.All(
        n => n.Status is NodeStatus.Completed or NodeStatus.Failed
             or NodeStatus.Skipped or NodeStatus.Paused);

    /// <summary>True when execution is blocked (no ready nodes, nothing running, not complete).</summary>
    public bool IsBlocked => !IsComplete
        && GetReadyNodes().Count == 0
        && Nodes.Values.All(n => n.Status is not NodeStatus.Running);

    /// <summary>Find all nodes downstream of a given node (for retry).</summary>
    public HashSet<Guid> GetDownstreamNodes(Guid moduleId)
    {
        var downstream = new HashSet<Guid>();
        var queue = new Queue<Guid>();
        queue.Enqueue(moduleId);

        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            if (!Nodes.TryGetValue(current, out var node)) continue;

            var targets = node.OutputPorts.SelectMany(p => p.Connections).Select(c => c.TargetNode);

            // Lo que cuelga de la salida del loop depende tambien de cada modulo del cuerpo.
            if (node.LoopFrame is { } frame)
                targets = targets.Concat(frame.Driver.OutputPorts
                    .Where(p => p.PortId == LoopFrames.OutputPort)
                    .SelectMany(p => p.Connections)
                    .Select(c => c.TargetNode));

            foreach (var target in targets)
            {
                if (downstream.Add(target.ModuleId))
                    queue.Enqueue(target.ModuleId);
            }
        }

        return downstream;
    }

    // ── Helpers ──

    private static string InferDataType(string portId) => portId switch
    {
        _ when portId.Contains("image") => "image",
        _ when portId.Contains("video") => "video",
        _ when portId.Contains("audio") => "audio",
        _ when portId.Contains("scene") => "scene",
        _ when portId.Contains("file") || portId.Contains("design") => "file",
        _ when portId.Contains("text") || portId.Contains("prompt") || portId.Contains("result")
            || portId.Contains("response") => "text",
        _ => "any",
    };

    private static void EnsureStandardOutputPorts(ModuleNode node)
    {
        // If the node already has output ports from connections, don't add more
        if (node.OutputPorts.Count > 0) return;

        // Add default output port based on module type so StepOutput can be stored
        var (portId, dataType) = node.ModuleType switch
        {
            "Text" or "Coordinator" => ("output_text", "text"),
            "Image" => ("output_image", "image"),
            "Audio" => ("output_audio", "audio"),
            "Video" or "VideoAssembly" or Handlers.SubtitlesModuleHandler.Type => ("output_video", "video"),
            "Transcription" => ("output_text", "text"),
            "Orchestrator" => ("output_plan", "text"),
            "Scene" => ("output_scene", "scene"),
            "StaticText" => ("output_text", "text"),
            Handlers.SearchConsoleModuleHandler.Type => ("output_text", "text"),
            Handlers.SocialStatsModuleHandler.Type => (Handlers.SocialStatsModuleHandler.OutputPort, "text"),
            Handlers.AmazonSellerModuleHandler.Type => (Handlers.AmazonSellerModuleHandler.OutputPort, "text"),
            Handlers.ShopifyModuleHandler.Type => (Handlers.ShopifyModuleHandler.OutputPort, "text"),
            "FileUpload" => ("output_file", "any"),
            FileDirectoryIndex.ModuleType => (FileDirectoryIndex.OutputPort, "text"),
            "Start" => ("output_prompt", "text"),
            "Interaction" => ("output_response", "text"),
            "Design" => ("output_file", "file"),
            "Publish" => ("output_result", "text"),
            "SubProject" => ("output", "any"),
            "Embeddings" => ("output_embedding", "file"),
            "Checkpoint" => ("output_1", "any"),
            ConditionalBranching.ModuleType => (ConditionalBranching.TruePort, "any"),
            _ => ("output_data", "any"),
        };

        node.OutputPorts.Add(new OutputPort { PortId = portId, DataType = dataType });
    }
}
