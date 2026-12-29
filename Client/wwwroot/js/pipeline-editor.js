// Pipeline visual editor — Drawflow wrapper for Blazor interop
window.pipelineEditor = {
    _editor: null,
    _dotNetRef: null,
    // El listener de Ctrl+Z se registra una sola vez, aunque se reinicie el editor.
    _undoBound: false,
    _portMap: {},       // drawflowNodeId → { inputs: [portId...], outputs: [portId...] }
    _moduleMap: {},     // drawflowNodeId → moduleId (guid string)
    _reverseMap: {},    // moduleId → drawflowNodeId
    // Rectangulos de loop: nodos de Drawflow que NO son modulos, sino parte de su
    // orquestador. Su unica salida es el puerto "output_loop" del orquestador.
    _frameMap: {},      // moduleId del orquestador → drawflowNodeId del rectangulo
    _frameOwner: {},    // drawflowNodeId del rectangulo → moduleId del orquestador
    _suppressEvents: false,
    _connectionFormats: [], // [{fromModuleId, fromPort, toModuleId, toPort, hasFormat}]
    _formatBadges: {},  // key(from-to-port-port) → DOM element

    init: function (dotNetRef, containerId) {
        var container = document.getElementById(containerId);
        if (!container) return;

        this._editor = new Drawflow(container);
        this._editor.reroute = false;
        this._editor.force_first_input = false;
        this._editor.start();
        this._dotNetRef = dotNetRef;

        // ── Ctrl+Z / Cmd+Z: deshacer lo ultimo del editor ──
        // Va en el documento y no en el contenedor porque el canvas no tiene
        // foco propio: el usuario acaba de pulsar un boton del inspector. Se
        // ignora mientras se escribe, para no pisar el deshacer del campo.
        if (!this._undoBound) {
            this._undoBound = true;
            var self = this;
            document.addEventListener('keydown', function (e) {
                if (e.key !== 'z' && e.key !== 'Z') return;
                if (!(e.ctrlKey || e.metaKey) || e.shiftKey || e.altKey) return;
                if (!self._dotNetRef) return;

                var el = document.activeElement;
                if (el && (el.tagName === 'INPUT' || el.tagName === 'TEXTAREA' ||
                           el.tagName === 'SELECT' || el.isContentEditable)) return;

                e.preventDefault();
                self._dotNetRef.invokeMethodAsync('OnUndoShortcut');
            });
        }

        // El rectangulo de loop no se borra con Supr: es parte de su orquestador y
        // se quita desde el panel de este. Va en captura para llegar antes que Drawflow.
        if (!this._frameKeyBound) {
            this._frameKeyBound = true;
            var me = this;
            window.addEventListener('keydown', function (e) {
                if (e.key !== 'Delete' && e.key !== 'Backspace') return;
                var sel = me._editor && me._editor.node_selected;
                if (sel && sel.classList && sel.classList.contains('df-loopframe')) e.stopImmediatePropagation();
            }, true);
        }

        // ── Infinite canvas: allow panning even when .drawflow has scrolled out of view ──
        var editorRef = this._editor;
        var precanvas = container.querySelector('.drawflow');
        var panActive = false;

        container.addEventListener('mousedown', function (e) {
            var target = e.target;
            if (target.closest('.drawflow-node') || target.closest('.connection') ||
                target.classList.contains('input') || target.classList.contains('output')) {
                return;
            }

            editorRef.editor_selected = true;
            editorRef.pos_x = e.clientX;
            editorRef.pos_y = e.clientY;
            editorRef.pos_x_start = e.clientX;
            editorRef.pos_y_start = e.clientY;
            panActive = true;
            e.preventDefault();
        });

        document.addEventListener('mousemove', function (e) {
            if (!panActive || !editorRef.editor_selected) return;

            var x = editorRef.canvas_x + (-(editorRef.pos_x - e.clientX));
            var y = editorRef.canvas_y + (-(editorRef.pos_y - e.clientY));
            editorRef.dispatch('translate', { x: x, y: y });
            precanvas.style.transform = "translate(" + x + "px, " + y + "px) scale(" + editorRef.zoom + ")";
        });

        document.addEventListener('mouseup', function (e) {
            if (!panActive) return;

            if (editorRef.editor_selected) {
                editorRef.canvas_x = editorRef.canvas_x + (-(editorRef.pos_x - e.clientX));
                editorRef.canvas_y = editorRef.canvas_y + (-(editorRef.pos_y - e.clientY));
                editorRef.editor_selected = false;
            }
            panActive = false;
        });

        // El rectangulo de loop va pegado a su orquestador: lo sigue mientras se
        // arrastra, y si se intentara mover el rectangulo vuelve a su sitio.
        this._editor.on('mouseMove', () => {
            var ed = this._editor;
            if (!ed.drag || !ed.ele_selected || !ed.ele_selected.id) return;
            var draggedId = ed.ele_selected.id.replace('node-', '');
            var owner = this._moduleMap[draggedId];
            if (owner && this._frameMap[owner] !== undefined) this._anchorFrame(owner, false);
        });

        this._editor.on('nodeMoved', id => {
            if (this._suppressEvents) return;
            var info = this._editor.getNodeFromId(id);
            if (this._frameOwner[id]) { this._anchorFrame(this._frameOwner[id], false); return; }
            var movedOwner = this._moduleMap[id];
            if (movedOwner && this._frameMap[movedOwner] !== undefined) this._anchorFrame(movedOwner, true);
            var moduleId = this._moduleMap[id];
            if (moduleId && info)
                this._dotNetRef.invokeMethodAsync('OnNodeMoved', moduleId, info.pos_x, info.pos_y);
            var self = this;
            window.requestAnimationFrame(function () { self._positionFormatBadges(); });
        });

        this._editor.on('connectionCreated', conn => {
            console.log('[pipelineEditor] connectionCreated event:', conn.output_id, conn.output_class, '→', conn.input_id, conn.input_class, 'suppressed:', this._suppressEvents);
            if (this._suppressEvents) return;
            var fromPorts = this._portMap[conn.output_id];
            var toPorts = this._portMap[conn.input_id];
            if (!fromPorts || !toPorts) return;
            var fromIdx = parseInt(conn.output_class.replace('output_', '')) - 1;
            var toIdx = parseInt(conn.input_class.replace('input_', '')) - 1;
            var fromPortId = fromPorts.outputs[fromIdx];
            var toPortId = toPorts.inputs[toIdx];
            var fromModuleId = this._moduleMap[conn.output_id] || this._frameOwner[conn.output_id];
            var toModuleId = this._moduleMap[conn.input_id];
            if (fromPortId && toPortId)
                this._dotNetRef.invokeMethodAsync('OnConnectionMade', fromModuleId, fromPortId, toModuleId, toPortId);
        });

        this._editor.on('connectionRemoved', conn => {
            console.log('[pipelineEditor] connectionRemoved event:', conn.output_id, conn.output_class, '→', conn.input_id, conn.input_class, 'suppressed:', this._suppressEvents);
            if (this._suppressEvents) return;
            var fromPorts = this._portMap[conn.output_id];
            var toPorts = this._portMap[conn.input_id];
            if (!fromPorts || !toPorts) return;
            var fromIdx = parseInt(conn.output_class.replace('output_', '')) - 1;
            var toIdx = parseInt(conn.input_class.replace('input_', '')) - 1;
            var fromPortId = fromPorts.outputs[fromIdx];
            var toPortId = toPorts.inputs[toIdx];
            var fromModuleId = this._moduleMap[conn.output_id] || this._frameOwner[conn.output_id];
            var toModuleId = this._moduleMap[conn.input_id];
            if (fromPortId && toPortId)
                this._dotNetRef.invokeMethodAsync('OnConnectionRemoved', fromModuleId, fromPortId, toModuleId, toPortId);
        });

        this._editor.on('nodeSelected', id => {
            var moduleId = this._moduleMap[id] || this._frameOwner[id];
            if (moduleId) this._dotNetRef.invokeMethodAsync('OnNodeSelected', moduleId);
        });

        this._editor.on('nodeUnselected', () => {
            this._dotNetRef.invokeMethodAsync('OnNodeDeselected');
        });

        // ── Re-drag existing connections ──
        // When mousedown on an input port that already has a connection,
        // remove that connection and start a new drag from the original output.
        this._setupConnectionRedrag(container);
    },

    _setupConnectionRedrag: function (container) {
        var self = this;
        container.addEventListener('mousedown', function (e) {
            if (!self._editor || self._suppressEvents) return;
            var target = e.target;
            // Only handle input ports
            if (!target.classList.contains('input')) return;

            // Find the parent node
            var nodeEl = target.closest('.drawflow-node');
            if (!nodeEl) return;
            var inputNodeId = parseInt(nodeEl.id.replace('node-', ''));
            var inputClass = target.classList[1]; // e.g. 'input_1'
            if (!inputClass) return;

            // Check if this input has an existing connection
            var nodeData = self._editor.getNodeFromId(inputNodeId);
            if (!nodeData || !nodeData.inputs[inputClass]) return;
            var conns = nodeData.inputs[inputClass].connections;
            if (!conns || conns.length === 0) return;

            // If this input port allows multiple connections, don't re-drag — let the user add more
            var portInfo = self._portMap[inputNodeId];
            if (portInfo && portInfo.allowMultiple) {
                var inputIdx = parseInt(inputClass.replace('input_', '')) - 1;
                if (portInfo.allowMultiple[inputIdx]) return;
            }

            // Get the LAST connection to re-drag (most recently added)
            var existingConn = conns[conns.length - 1];
            var outputNodeId = parseInt(existingConn.node);
            var outputClass = existingConn.output; // e.g. 'output_1'

            // Remove the existing connection
            self._editor.removeSingleConnection(outputNodeId, inputNodeId, outputClass, inputClass);

            // Find the output port element and simulate a new drag from it
            var outputPortEl = document.querySelector('#node-' + outputNodeId + ' .' + outputClass);
            if (!outputPortEl) return;

            // Prevent the default input port mousedown from firing
            e.stopPropagation();
            e.preventDefault();

            // Trigger Drawflow's connection drawing from the output port
            // We simulate a click event on the output to start the connection
            var rect = outputPortEl.getBoundingClientRect();
            var fakeDown = new MouseEvent('mousedown', {
                bubbles: true,
                clientX: rect.left + rect.width / 2,
                clientY: rect.top + rect.height / 2
            });
            outputPortEl.dispatchEvent(fakeDown);
        }, true); // capture phase to intercept before Drawflow
    },

    addNode: function (moduleId, name, moduleType, color, icon, inputPortsJson, outputPortsJson, x, y, badgeLabel, modelName, warning, skipped, activeRulesCount, subStepsJson, platform, timed) {
        if (!this._editor) return -1;
        var inputPorts = JSON.parse(inputPortsJson);
        var outputPorts = JSON.parse(outputPortsJson);
        var subSteps = [];
        if (subStepsJson) { try { subSteps = JSON.parse(subStepsJson) || []; } catch (e) { subSteps = []; } }
        var html = this._buildNodeHtml(name, moduleType, color, icon, badgeLabel, modelName, warning, inputPorts.length, outputPorts.length, activeRulesCount | 0, subSteps, platform, !!timed);
        var cssClass = 'df-type-' + moduleType.toLowerCase();
        if (skipped) cssClass += ' df-state-skipped';
        // Modulo de duracion (audio o video): se marca para que se vea de un vistazo
        // que es lo que el orquestador loop mide.
        if (timed) cssClass += ' df-timed';
        var nodeId = this._editor.addNode(
            moduleId, inputPorts.length, outputPorts.length,
            x, y, cssClass,
            { moduleId: moduleId }, html
        );
        this._portMap[nodeId] = {
            inputs: inputPorts.map(p => p.id),
            outputs: outputPorts.map(p => p.id),
            allowMultiple: inputPorts.map(p => !!p.allowMultiple)
        };
        this._moduleMap[nodeId] = moduleId;
        this._reverseMap[moduleId] = nodeId;

        // Ensure node is tall enough for all ports
        var maxPorts = Math.max(inputPorts.length, outputPorts.length);
        if (maxPorts > 2) {
            var el = document.querySelector('#node-' + nodeId);
            if (el) el.style.minHeight = (maxPorts * 28) + 'px';
        }

        return nodeId;
    },

    // ── Rectangulo de loop ──
    // Area de fondo de un orquestador loop: lo que cae dentro se repite. Por
    // debajo es un nodo de Drawflow (asi su salida se conecta como cualquier
    // otra), pero no es un modulo: pertenece a su orquestador, y su salida es el
    // puerto "output_loop" de este. Va unido al orquestador por su lado
    // izquierdo y lo sigue al moverlo; solo se redimensiona, desde las esquinas
    // de la derecha.
    // Va detras del resto y deja pasar los clics salvo en la cabecera, la esquina
    // y la salida. No arrastra a los modulos de dentro: solo los marca.
    _frameMinWidth: 240,
    _frameMinHeight: 140,

    addLoopFrame: function (ownerModuleId, title, x, y, w, h) {
        if (!this._editor) return -1;
        var html = '<div class="df-frame">'
            + '<div class="df-frame-header"><i class="bi bi-arrow-repeat"></i> ' + this._escapeHtml(title)
            + '<span class="df-frame-hint">se repite en cada parte</span></div>'
            + '<div class="df-frame-resize-top" title="Arrastra para cambiar el tamano"></div>'
            + '<div class="df-frame-resize" title="Arrastra para cambiar el tamano"></div>'
            + '</div>';
        var nodeId = this._editor.addNode('loopframe-' + ownerModuleId, 0, 1, x, y, 'df-loopframe', { loopFrameOf: ownerModuleId }, html);
        this._portMap[nodeId] = { inputs: [], outputs: ['output_loop'], allowMultiple: [] };
        this._frameMap[ownerModuleId] = nodeId;
        this._frameOwner[nodeId] = ownerModuleId;

        var el = document.getElementById('node-' + nodeId);
        if (el) {
            el.style.width = w + 'px';
            el.style.height = h + 'px';
            this._frameSaved[nodeId] = { x: x, y: y, w: w, h: h };
            this._setupFrameResize(nodeId, el);

            // La cabecera no arrastra: el rectangulo va con su orquestador. Un clic
            // en ella selecciona el orquestador, que es donde se configura el loop.
            var header = el.querySelector('.df-frame-header');
            var self = this;
            if (header) header.addEventListener('mousedown', function (e) {
                e.stopPropagation();
                if (self._dotNetRef) self._dotNetRef.invokeMethodAsync('OnNodeSelected', ownerModuleId);
            });
        }
        return nodeId;
    },

    _frameSaved: {},    // drawflowNodeId del rectangulo → ultimo {x,y,w,h} guardado

    // Coloca cada rectangulo pegado a su orquestador. Se llama al terminar de
    // pintar los nodos (los rectangulos se anaden antes, para quedar detras).
    anchorLoopFrames: function () {
        for (var owner in this._frameMap) this._anchorFrame(owner, true);
    },

    // El borde izquierdo del rectangulo pasa por la mitad del orquestador (que
    // queda medio dentro, por encima) y el orquestador queda a media altura del
    // rectangulo. Con notify, si la posicion ha cambiado se guarda.
    _anchorFrame: function (ownerModuleId, notify) {
        var frameNodeId = this._frameMap[ownerModuleId];
        var ownerNodeId = this._reverseMap[ownerModuleId];
        if (frameNodeId === undefined || ownerNodeId === undefined) return;

        var ownerEl = document.getElementById('node-' + ownerNodeId);
        var frameEl = document.getElementById('node-' + frameNodeId);
        var ownerInfo = this._editor.getNodeFromId(ownerNodeId);
        if (!ownerEl || !frameEl || !ownerInfo) return;

        // La posicion pintada y no la de los datos de Drawflow, que mientras se
        // arrastra va un paso por detras y dejaria un hueco entre los dos.
        var left = parseFloat(ownerEl.style.left);
        var top = parseFloat(ownerEl.style.top);
        var x = (isNaN(left) ? ownerInfo.pos_x : left) + ownerEl.offsetWidth / 2;
        var y = (isNaN(top) ? ownerInfo.pos_y : top) + ownerEl.offsetHeight / 2 - frameEl.offsetHeight / 2;
        frameEl.style.left = x + 'px';
        frameEl.style.top = y + 'px';
        var data = this._editor.drawflow.drawflow[this._editor.module].data[frameNodeId];
        if (data) { data.pos_x = x; data.pos_y = y; }
        this._editor.updateConnectionNodes('node-' + frameNodeId);

        var saved = this._frameSaved[frameNodeId];
        if (notify && (!saved || Math.abs(saved.x - x) > 0.5 || Math.abs(saved.y - y) > 0.5))
            this._notifyFrameChanged(frameNodeId);
    },

    // Nodo de Drawflow del que sale una conexion: la salida del loop sale del
    // rectangulo, no del orquestador.
    _outNodeId: function (moduleId, portId) {
        if (portId === 'output_loop' && this._frameMap[moduleId] !== undefined)
            return this._frameMap[moduleId];
        return this._reverseMap[moduleId];
    },

    _notifyFrameChanged: function (nodeId) {
        var owner = this._frameOwner[nodeId];
        var el = document.getElementById('node-' + nodeId);
        var info = this._editor.getNodeFromId(nodeId);
        if (!owner || !el || !info || !this._dotNetRef) return;
        this._frameSaved[nodeId] = { x: info.pos_x, y: info.pos_y, w: el.offsetWidth, h: el.offsetHeight };
        this._dotNetRef.invokeMethodAsync('OnLoopFrameChanged', owner, info.pos_x, info.pos_y, el.offsetWidth, el.offsetHeight);
    },

    // Dos esquinas, arriba y abajo a la derecha. El ancho crece hacia la derecha
    // y el alto hacia arriba y hacia abajo a la vez (el doble de lo arrastrado),
    // para que el orquestador siga a media altura y la esquina siga al raton.
    _setupFrameResize: function (nodeId, el) {
        var self = this;
        [['.df-frame-resize', 1], ['.df-frame-resize-top', -1]].forEach(function (pair) {
            var handle = el.querySelector(pair[0]);
            var dir = pair[1];
            if (!handle) return;

            handle.addEventListener('mousedown', function (e) {
                // Que no lo vea Drawflow: lo tomaria por el inicio de un arrastre del nodo.
                e.stopPropagation();
                e.preventDefault();

                var startX = e.clientX, startY = e.clientY;
                var startW = el.offsetWidth, startH = el.offsetHeight;
                var zoom = (self._editor && self._editor.zoom) || 1;
                var owner = self._frameOwner[nodeId];

                function onMove(ev) {
                    var w = Math.max(self._frameMinWidth, startW + (ev.clientX - startX) / zoom);
                    var h = Math.max(self._frameMinHeightFor(owner),
                        startH + 2 * dir * (ev.clientY - startY) / zoom);
                    el.style.width = w + 'px';
                    el.style.height = h + 'px';
                    self._anchorFrame(owner, false);
                }

                function onUp() {
                    document.removeEventListener('mousemove', onMove);
                    document.removeEventListener('mouseup', onUp);
                    self._notifyFrameChanged(nodeId);
                }

                document.addEventListener('mousemove', onMove);
                document.addEventListener('mouseup', onUp);
            });
        });
    },

    // Alto minimo: que el orquestador quepa entero y quede sitio para la cabecera.
    _frameMinHeightFor: function (ownerModuleId) {
        var ownerNodeId = this._reverseMap[ownerModuleId];
        var ownerEl = ownerNodeId !== undefined ? document.getElementById('node-' + ownerNodeId) : null;
        return Math.max(this._frameMinHeight, ownerEl ? ownerEl.offsetHeight + 80 : 0);
    },

    addConnection: function (fromModuleId, fromPortId, toModuleId, toPortId) {
        if (!this._editor) return;
        var fromNodeId = this._outNodeId(fromModuleId, fromPortId);
        var toNodeId = this._reverseMap[toModuleId];
        if (fromNodeId === undefined || toNodeId === undefined) {
            console.warn('[pipelineEditor] addConnection: node not found', fromModuleId, toModuleId);
            return;
        }
        var fromPorts = this._portMap[fromNodeId];
        var toPorts = this._portMap[toNodeId];
        if (!fromPorts || !toPorts) {
            console.warn('[pipelineEditor] addConnection: portMap not found', fromNodeId, toNodeId);
            return;
        }
        var fromIdx = fromPorts.outputs.indexOf(fromPortId) + 1;
        var toIdx = toPorts.inputs.indexOf(toPortId) + 1;
        if (fromIdx > 0 && toIdx > 0) {
            var nodeModule = this._editor.getModuleFromNodeId(fromNodeId);
            if (nodeModule && this._editor.module !== nodeModule) {
                this._editor.changeModule(nodeModule);
            }
            var wasSuppressed = this._suppressEvents;
            this._suppressEvents = true;
            try {
                console.log('[pipelineEditor] addConnection:', fromNodeId, 'output_' + fromIdx, '→', toNodeId, 'input_' + toIdx);
                this._editor.addConnection(fromNodeId, toNodeId, 'output_' + fromIdx, 'input_' + toIdx);
            } catch (e) {
                console.error('[pipelineEditor] addConnection error:', e);
            }
            this._suppressEvents = wasSuppressed;
        } else {
            console.warn('[pipelineEditor] addConnection: port index not found', fromPortId, '→', toPortId, 'fromIdx:', fromIdx, 'toIdx:', toIdx);
        }
    },

    removeNodeByModuleId: function (moduleId) {
        if (!this._editor) return;
        var nodeId = this._reverseMap[moduleId];
        if (nodeId !== undefined) {
            this._suppressEvents = true;
            this._editor.removeNodeId('node-' + nodeId);
            delete this._portMap[nodeId];
            delete this._moduleMap[nodeId];
            delete this._reverseMap[moduleId];
            this._suppressEvents = false;
        }
    },

    updateNodePosition: function (moduleId, x, y) {
        if (!this._editor) return;
        var nodeId = this._reverseMap[moduleId];
        if (nodeId === undefined) return;
        var el = document.querySelector('#node-' + nodeId);
        if (el) {
            el.style.left = x + 'px';
            el.style.top = y + 'px';
            this._editor.drawflow.drawflow.Home.data[nodeId].pos_x = x;
            this._editor.drawflow.drawflow.Home.data[nodeId].pos_y = y;
            this._editor.updateConnectionNodes('node-' + nodeId);
        }
    },

    refreshConnections: function () {
        if (!this._editor) return;
        var data = this._editor.drawflow.drawflow.Home.data;
        for (var nodeId in data) {
            this._editor.updateConnectionNodes('node-' + nodeId);
        }
    },

    removeConnection: function (fromModuleId, fromPortId, toModuleId, toPortId) {
        if (!this._editor) return;
        var fromNodeId = this._outNodeId(fromModuleId, fromPortId);
        var toNodeId = this._reverseMap[toModuleId];
        if (fromNodeId === undefined || toNodeId === undefined) return;
        var fromPorts = this._portMap[fromNodeId];
        var toPorts = this._portMap[toNodeId];
        if (!fromPorts || !toPorts) return;
        var fromIdx = fromPorts.outputs.indexOf(fromPortId) + 1;
        var toIdx = toPorts.inputs.indexOf(toPortId) + 1;
        if (fromIdx > 0 && toIdx > 0) {
            var wasSuppressed = this._suppressEvents;
            this._suppressEvents = true;
            try {
                this._editor.removeSingleConnection(fromNodeId, toNodeId, 'output_' + fromIdx, 'input_' + toIdx);
            } catch (e) { }
            this._suppressEvents = wasSuppressed;
        }
    },

    setSuppressEvents: function (suppress) {
        this._suppressEvents = suppress;
    },

    clear: function () {
        if (this._editor) {
            var wasSuppressed = this._suppressEvents;
            this._suppressEvents = true;
            this._editor.clear();
            this._suppressEvents = wasSuppressed;
            if (!this._editor.drawflow.drawflow['Home']) {
                this._editor.drawflow.drawflow['Home'] = { data: {} };
            }
            this._editor.module = 'Home';
        }
        this._portMap = {};
        this._moduleMap = {};
        this._reverseMap = {};
        this._frameMap = {};
        this._frameOwner = {};
        this._frameSaved = {};
        this._removeAllFormatBadges();
    },

    // ── Format badges painted at the midpoint of each connection line ──
    setConnectionFormats: function (payloadJson) {
        if (!this._editor) return;
        try {
            this._connectionFormats = JSON.parse(payloadJson) || [];
        } catch (e) {
            this._connectionFormats = [];
        }
        this._rebuildFormatBadges();
    },

    _formatBadgeKey: function (fromMod, fromPort, toMod, toPort) {
        return fromMod + '|' + fromPort + '|' + toMod + '|' + toPort;
    },

    _removeAllFormatBadges: function () {
        Object.keys(this._formatBadges).forEach(k => {
            var el = this._formatBadges[k];
            if (el && el.parentNode) el.parentNode.removeChild(el);
        });
        this._formatBadges = {};
    },

    _rebuildFormatBadges: function () {
        var precanvas = this._editor.precanvas;
        if (!precanvas) return;
        this._removeAllFormatBadges();
        var self = this;
        this._connectionFormats.forEach(function (entry) {
            var badge = self._createFormatBadge(entry);
            if (!badge) return;
            precanvas.appendChild(badge);
            self._formatBadges[self._formatBadgeKey(entry.fromModuleId, entry.fromPort, entry.toModuleId, entry.toPort)] = badge;
        });
        this._positionFormatBadges();
    },

    _createFormatBadge: function (entry) {
        var btn = document.createElement('button');
        btn.type = 'button';
        btn.className = 'df-format-badge' + (entry.hasFormat ? ' has-format' : '');
        btn.setAttribute('title', entry.hasFormat ? 'Formato definido para esta conexion' : 'Define un formato JSON para esta conexion');
        btn.innerHTML = '<i class="bi bi-braces"></i>';
        var self = this;
        btn.addEventListener('mousedown', function (e) { e.stopPropagation(); });
        btn.addEventListener('click', function (e) {
            e.stopPropagation();
            if (!self._dotNetRef) return;
            self._dotNetRef.invokeMethodAsync('OpenConnectionFormat',
                entry.fromModuleId, entry.fromPort, entry.toModuleId, entry.toPort);
        });
        return btn;
    },

    _positionFormatBadges: function () {
        var precanvas = this._editor.precanvas;
        if (!precanvas) return;
        var self = this;
        this._connectionFormats.forEach(function (entry) {
            var key = self._formatBadgeKey(entry.fromModuleId, entry.fromPort, entry.toModuleId, entry.toPort);
            var badge = self._formatBadges[key];
            if (!badge) return;

            var fromNodeId = self._outNodeId(entry.fromModuleId, entry.fromPort);
            var toNodeId = self._reverseMap[entry.toModuleId];
            if (fromNodeId === undefined || toNodeId === undefined) { badge.style.display = 'none'; return; }
            var fromPorts = self._portMap[fromNodeId];
            var toPorts = self._portMap[toNodeId];
            if (!fromPorts || !toPorts) { badge.style.display = 'none'; return; }
            var fromIdx = fromPorts.outputs.indexOf(entry.fromPort) + 1;
            var toIdx = toPorts.inputs.indexOf(entry.toPort) + 1;
            if (fromIdx <= 0 || toIdx <= 0) { badge.style.display = 'none'; return; }

            var selector = '.connection.node_in_node-' + toNodeId + '.node_out_node-' + fromNodeId
                + '.output_' + fromIdx + '.input_' + toIdx;
            var connEl = precanvas.querySelector(selector);
            if (!connEl) { badge.style.display = 'none'; return; }
            var path = connEl.querySelector('path.main-path') || connEl.querySelector('path');
            if (!path) { badge.style.display = 'none'; return; }

            try {
                var total = path.getTotalLength();
                var pt = path.getPointAtLength(total / 2);
                badge.style.display = '';
                badge.style.left = pt.x + 'px';
                badge.style.top = pt.y + 'px';
            } catch (e) {
                badge.style.display = 'none';
            }
        });
    },

    // ── Update badge on a node without full rebuild ──
    updateNodeBadge: function (moduleId, badgeLabel) {
        var nodeId = this._reverseMap[moduleId];
        if (nodeId === undefined) return;
        var el = document.querySelector('#node-' + nodeId + ' .df-order-badge');
        if (el) {
            el.textContent = badgeLabel || '';
            el.style.display = badgeLabel ? '' : 'none';
        }
    },

    // ── Toggle skipped visual state on a node ──
    setNodeSkipped: function (moduleId, skipped) {
        var nodeId = this._reverseMap[moduleId];
        if (nodeId === undefined) return;
        var el = document.querySelector('#node-' + nodeId);
        if (el) {
            if (skipped) {
                el.classList.add('df-state-skipped');
            } else {
                el.classList.remove('df-state-skipped');
            }
        }
    },

    // ── Set execution state on a node: 'idle', 'running', 'completed', 'failed' ──
    setNodeState: function (moduleId, state) {
        var nodeId = this._reverseMap[moduleId];
        if (nodeId === undefined) return;
        var el = document.querySelector('#node-' + nodeId);
        if (!el) return;
        el.classList.remove('df-state-running', 'df-state-completed', 'df-state-failed', 'df-state-waiting');
        if (state && state !== 'idle') {
            el.classList.add('df-state-' + state);
        }
    },

    // ── Set connection state: 'active' (green animated) or 'idle' ──
    setConnectionState: function (fromModuleId, toModuleId, state) {
        if (!this._editor) return;
        var fromNodeId = this._reverseMap[fromModuleId];
        var toNodeId = this._reverseMap[toModuleId];
        if (fromNodeId === undefined || toNodeId === undefined) return;
        // Find SVG connection paths between these two nodes
        var container = this._editor.precanvas;
        if (!container) return;
        var paths = container.querySelectorAll('.connection');
        paths.forEach(function (conn) {
            var classes = conn.classList;
            if (classes.contains('node_out_node-' + fromNodeId) && classes.contains('node_in_node-' + toNodeId)) {
                if (state === 'active') {
                    conn.classList.add('df-conn-active');
                } else {
                    conn.classList.remove('df-conn-active');
                }
            }
        });
    },

    // ── Clear all execution states ──
    clearAllStates: function () {
        if (!this._editor) return;
        var container = this._editor.precanvas;
        if (!container) return;
        container.querySelectorAll('.df-state-running, .df-state-completed, .df-state-failed').forEach(function (el) {
            el.classList.remove('df-state-running', 'df-state-completed', 'df-state-failed', 'df-state-waiting');
        });
        container.querySelectorAll('.df-conn-active').forEach(function (el) {
            el.classList.remove('df-conn-active');
        });
    },

    _escapeHtml: function (s) {
        return String(s == null ? '' : s)
            .replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;')
            .replace(/"/g, '&quot;').replace(/'/g, '&#39;');
    },

    _buildSubProjectSteps: function (subSteps) {
        // Tarjeta grande: lista los pasos internos del proyecto insertado para
        // que se vea de un vistazo que hace ese proyecto.
        if (!subSteps || subSteps.length === 0) {
            return '<div class="df-subproject-steps df-subproject-empty">Proyecto sin pasos</div>';
        }
        var self = this;
        var rows = subSteps.map(function (s, i) {
            return '<div class="df-subproject-step">'
                + '<span class="df-subproject-step-index">' + (i + 1) + '</span>'
                + '<i class="bi ' + self._moduleIcon(s.moduleType) + '"></i>'
                + '<span class="df-subproject-step-name">' + self._escapeHtml(s.name) + '</span>'
                + '<span class="df-subproject-step-type">' + self._escapeHtml(s.moduleType) + '</span>'
                + '</div>';
        }).join('');
        return '<div class="df-subproject-steps">' + rows + '</div>';
    },

    // Iconos por tipo, en paralelo a ModulePortRegistry.GetModuleIcon del cliente.
    _moduleIcon: function (type) {
        var map = {
            Text: 'bi-chat-left-text', Image: 'bi-image', Audio: 'bi-volume-up',
            Transcription: 'bi-mic', Orchestrator: 'bi-diagram-3', Design: 'bi-palette',
            Interaction: 'bi-chat-dots', Publish: 'bi-send', ShopifyBlog: 'bi-shop',
            Embeddings: 'bi-grid-3x3', Checkpoint: 'bi-check-circle', FileUpload: 'bi-paperclip',
            Scene: 'bi-layers', StaticText: 'bi-fonts', Start: 'bi-play-circle',
            SubProject: 'bi-diagram-2', Conditional: 'bi-signpost-split',
            SearchConsole: 'bi-graph-up',
            SocialStats: 'bi-bar-chart-line',
            AmazonSeller: 'bi-amazon',
            Shopify: 'bi-bag'
        };
        return map[type] || 'bi-gear';
    },

    // Redes de destino del modulo Publicar. Los colores estan elegidos para leerse
    // sobre el fondo oscuro de la tarjeta (el negro de TikTok/Threads no serviria).
    _platforms: {
        instagram: { icon: 'bi-instagram', label: 'Instagram', color: '#E1306C' },
        tiktok:    { icon: 'bi-tiktok',    label: 'TikTok',    color: '#25F4EE' },
        pinterest: { icon: 'bi-pinterest', label: 'Pinterest', color: '#E60023' },
        threads:   { icon: 'bi-threads',   label: 'Threads',   color: '#F0F0F0' }
    },

    // Insignia con el logo de la red donde publica el nodo. Solo aplica al modulo
    // Publicar; el resto de tipos no tienen destino que mostrar.
    _buildPlatformBadge: function (type, platform) {
        if (type !== 'Publish') return '';
        var meta = this._platforms[(platform || 'instagram').toLowerCase()] || this._platforms.instagram;
        return '<div class="df-node-platform" style="color: ' + meta.color + ';" title="Publica en ' + meta.label + '">'
            + '<i class="bi ' + meta.icon + '"></i>'
            + '<span>' + meta.label + '</span>'
            + '</div>';
    },

    // Repinta la insignia sin reconstruir el grafo, para que al cambiar la red en
    // el inspector el nodo lo refleje al momento.
    updateNodePlatform: function (moduleId, platform) {
        var nodeId = this._reverseMap[moduleId];
        if (nodeId === undefined) return;
        var el = document.querySelector('#node-' + nodeId + ' .df-node-platform');
        if (!el) return;
        var meta = this._platforms[(platform || 'instagram').toLowerCase()] || this._platforms.instagram;
        el.style.color = meta.color;
        el.title = 'Publica en ' + meta.label;
        el.innerHTML = '<i class="bi ' + meta.icon + '"></i><span>' + meta.label + '</span>';
    },

    _buildNodeHtml: function (name, type, color, icon, stepLabel, modelName, warning, inputCount, outputCount, activeRulesCount, subSteps, platform, timed) {
        var orderBadge = stepLabel
            ? '<span class="df-order-badge">' + stepLabel + '</span>'
            : '<span class="df-order-badge" style="display:none"></span>';
        var rulesBadge = (activeRulesCount | 0) > 0
            ? '<span class="df-node-rules-badge" title="' + activeRulesCount + ' regla(s) activa(s) en este modulo"><i class="bi bi-shield-check"></i>' + activeRulesCount + '</span>'
            : '';
        var timedBadge = timed
            ? '<span class="df-node-timed-badge" title="Modulo de duracion: su salida es audio o video"><i class="bi bi-stopwatch"></i></span>'
            : '';
        var platformBadge = this._buildPlatformBadge(type, platform);
        // En Publicar el ModelName es siempre la constante "publish": no aporta nada
        // y la insignia de la red ocupa su sitio.
        var modelLine = (modelName && !platformBadge)
            ? '<div class="df-node-model">' + modelName + '</div>'
            : '';
        var warningLine = warning
            ? '<div class="df-node-warning">' + warning + '</div>'
            : '';

        // Nodo de sub-proyecto: tarjeta grande con los pasos del proyecto insertado.
        if (type === 'SubProject') {
            return '<div class="df-node-content df-subproject-card" style="border-left: 3px solid ' + color + ';">'
                + '<div class="df-node-overlay-spinner"></div>'
                + '<div class="df-node-title">' + orderBadge + '<i class="bi ' + icon + '"></i> ' + this._escapeHtml(name) + rulesBadge + '</div>'
                + '<div class="df-node-type">Sub-proyecto</div>'
                + this._buildSubProjectSteps(subSteps)
                + warningLine
                + '</div>';
        }

        var portSummary = '';
        if ((inputCount || 0) > 0 || (outputCount || 0) > 0) {
            portSummary = '<div class="df-node-ports-summary">';
            if ((inputCount || 0) > 0)
                portSummary += '<span class="df-port-count df-port-in" title="Entradas">' + inputCount + ' in</span>';
            if ((outputCount || 0) > 0)
                portSummary += '<span class="df-port-count df-port-out" title="Salidas">' + outputCount + ' out</span>';
            portSummary += '</div>';
        }
        return '<div class="df-node-content" style="border-left: 3px solid ' + color + ';">'
            + '<div class="df-node-overlay-spinner"></div>'
            + '<div class="df-node-title">' + orderBadge + '<i class="bi ' + icon + '"></i> ' + name + timedBadge + rulesBadge + '</div>'
            + '<div class="df-node-type">' + type + '</div>'
            + platformBadge
            + modelLine
            + portSummary
            + warningLine
            + '</div>';
    },

    // Auto-scroll the execution log to the newest entry, but only while the user
    // is already pinned to the bottom. If they scroll up to read older lines we
    // leave their position alone until they scroll back down.
    scrollLogToBottom: function (elementId) {
        var el = document.getElementById(elementId);
        if (!el) return;
        if (!el._logScrollBound) {
            el._logScrollBound = true;
            el._logPinned = true;
            el.addEventListener('scroll', function () {
                var distance = el.scrollHeight - el.scrollTop - el.clientHeight;
                el._logPinned = distance < 24;
            });
        }
        if (el._logPinned) {
            el.scrollTop = el.scrollHeight;
        }
    },

    // Guarda un texto generado en el cliente como fichero (el export del
    // pipeline). No usa downloadFileWithCredentials porque aquel pide el
    // contenido al servidor y este ya lo tiene entero en memoria.
    downloadText: function (fileName, content, mimeType) {
        var blob = new Blob([content], { type: mimeType || 'text/plain;charset=utf-8' });
        var url = URL.createObjectURL(blob);
        var a = document.createElement('a');
        a.href = url;
        a.download = fileName;
        document.body.appendChild(a);
        a.click();
        document.body.removeChild(a);
        URL.revokeObjectURL(url);
    },

    dispose: function () {
        if (this._editor) {
            this._editor.clear();
            this._editor = null;
        }
        this._dotNetRef = null;
        this._portMap = {};
        this._moduleMap = {};
        this._reverseMap = {};
    }
};
