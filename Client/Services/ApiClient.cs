using System.Net.Http.Json;
using Microsoft.AspNetCore.Components.WebAssembly.Http;
using Client.Models;

namespace Client.Services;

public class ApiClient
{
    private readonly HttpClient _http;
    private readonly AuthStateService _auth;

    public ApiClient(HttpClient http, AuthStateService auth)
    {
        _http = http;
        _auth = auth;
    }

    // ── Auth ──

    public async Task<(bool Ok, string? Error)> RegisterAsync(string email, string password)
    {
        var resp = await SendAsync(HttpMethod.Post, "/api/auth/register", new RegisterRequest(email, password));
        if (resp.IsSuccessStatusCode) return (true, null);
        return (false, await ReadErrorAsync(resp));
    }

    public async Task<(bool Ok, AuthResponse? User, string? Error)> LoginAsync(string email, string password)
    {
        var resp = await SendAsync(HttpMethod.Post, "/api/auth/login", new LoginRequest(email, password));
        if (!resp.IsSuccessStatusCode)
            return (false, null, "Credenciales incorrectas");
        var user = await resp.Content.ReadFromJsonAsync<AuthResponse>();
        return (true, user, null);
    }

    public async Task LogoutAsync()
    {
        await SendAsync(HttpMethod.Post, "/api/auth/logout");
    }

    public async Task<AuthResponse?> GetMeAsync()
    {
        var resp = await SendAsync(HttpMethod.Get, "/api/auth/me");
        if (!resp.IsSuccessStatusCode) return null;
        return await resp.Content.ReadFromJsonAsync<AuthResponse>();
    }

    // ── Ciclo de vida de modelos ──

    /// <summary>
    /// Estado de retirada y disponibilidad real de cada modelo del catalogo. Devuelve
    /// lista vacia si falla: es informacion para avisar, nunca para bloquear la pantalla.
    /// </summary>
    public async Task<List<ModelLifecycleResponse>> GetModelLifecycleAsync()
    {
        var resp = await SendAsync(HttpMethod.Get, "/api/models/lifecycle");
        if (!resp.IsSuccessStatusCode) return [];
        return await resp.Content.ReadFromJsonAsync<List<ModelLifecycleResponse>>() ?? [];
    }

    /// <summary>Tarifas de todos los modelos de texto e imagen del catalogo.</summary>
    public async Task<List<ModelPriceResponse>> GetModelPricingAsync()
    {
        var resp = await SendAsync(HttpMethod.Get, "/api/models/pricing");
        if (!resp.IsSuccessStatusCode) return [];
        return await resp.Content.ReadFromJsonAsync<List<ModelPriceResponse>>() ?? [];
    }

    /// <summary>
    /// Lo que admite cada modelo de video (duraciones, resoluciones y formatos, audio).
    /// Lista vacia si falla: el formulario dice que no hay opciones en vez de romperse.
    /// </summary>
    public async Task<List<VideoModelOptionsResponse>> GetVideoModelOptionsAsync()
    {
        var resp = await SendAsync(HttpMethod.Get, "/api/models/video-options");
        if (!resp.IsSuccessStatusCode) return [];
        return await resp.Content.ReadFromJsonAsync<List<VideoModelOptionsResponse>>() ?? [];
    }

    // ── Deteccion de cambios en el catalogo ──

    /// <summary>
    /// Lanza el servicio de deteccion: compara catalogo y tarifas contra la ultima
    /// foto y apunta las diferencias. Devuelve null si la llamada falla, para que la
    /// pantalla pueda decir "no se ha podido" en vez de fingir que no habia cambios.
    /// </summary>
    public async Task<ModelScanResultResponse?> RunModelScanAsync()
    {
        var resp = await SendAsync(HttpMethod.Post, "/api/models/scan");
        if (!resp.IsSuccessStatusCode) return null;
        return await resp.Content.ReadFromJsonAsync<ModelScanResultResponse>();
    }

    /// <summary>Ejecuciones del servicio y cambios que ha detectado, de mas reciente a mas antiguo.</summary>
    public async Task<ModelScanHistoryResponse?> GetModelScanHistoryAsync(int runs = 20, int changes = 200)
    {
        var resp = await SendAsync(HttpMethod.Get, $"/api/models/scan/history?runs={runs}&changes={changes}");
        if (!resp.IsSuccessStatusCode) return null;
        return await resp.Content.ReadFromJsonAsync<ModelScanHistoryResponse>();
    }

    // ── ApiKeys ──

    public async Task<List<ApiKeyResponse>> GetApiKeysAsync()
    {
        var resp = await SendAsync(HttpMethod.Get, "/api/apikeys");
        if (!resp.IsSuccessStatusCode) return [];
        return await resp.Content.ReadFromJsonAsync<List<ApiKeyResponse>>() ?? [];
    }

    public async Task<(bool Ok, string? Error)> CreateApiKeyAsync(CreateApiKeyRequest req)
    {
        var resp = await SendAsync(HttpMethod.Post, "/api/apikeys", req);
        if (resp.IsSuccessStatusCode) return (true, null);
        return (false, await ReadErrorAsync(resp));
    }

    public async Task<(bool Ok, string? Error)> UpdateApiKeyAsync(Guid id, UpdateApiKeyRequest req)
    {
        var resp = await SendAsync(HttpMethod.Put, $"/api/apikeys/{id}", req);
        if (resp.IsSuccessStatusCode) return (true, null);
        return (false, await ReadErrorAsync(resp));
    }

    public async Task DeleteApiKeyAsync(Guid id)
    {
        await SendAsync(HttpMethod.Delete, $"/api/apikeys/{id}");
    }

    // ── Saldo y estado de las cuentas ──

    /// <summary>Ultimo estado conocido de cada cuenta; null si no se ha podido leer.</summary>
    public Task<List<ProviderAccountResponse>?> GetProviderAccountsAsync() =>
        ReadProviderAccountsAsync(HttpMethod.Get, "/api/provider-accounts");

    /// <summary>Uso y coste de los ultimos dias, con los dias en la hora del navegador.</summary>
    public async Task<UsageReport?> GetUsageAsync(int days, string? provider)
    {
        var offset = (int)DateTimeOffset.Now.Offset.TotalMinutes;
        var url = $"/api/usage?days={days}&offset={offset}";
        if (provider is not null) url += $"&provider={Uri.EscapeDataString(provider)}";
        var resp = await SendAsync(HttpMethod.Get, url);
        return resp.IsSuccessStatusCode ? await resp.Content.ReadFromJsonAsync<UsageReport>() : null;
    }

    /// <summary>Pregunta ahora a los proveedores y devuelve el estado nuevo.</summary>
    public Task<List<ProviderAccountResponse>?> CheckProviderAccountsAsync() =>
        ReadProviderAccountsAsync(HttpMethod.Post, "/api/provider-accounts/check");

    private async Task<List<ProviderAccountResponse>?> ReadProviderAccountsAsync(HttpMethod method, string url)
    {
        var resp = await SendAsync(method, url);
        if (!resp.IsSuccessStatusCode) return null;
        return await resp.Content.ReadFromJsonAsync<List<ProviderAccountResponse>>();
    }

    // ── Rules ──

    /// <summary>
    /// Reglas propias del tenant. Devuelve tambien el error para que la pantalla
    /// de Configuracion pueda distinguir "no hay reglas" de "no se pudieron
    /// cargar": antes ambos casos acababan en una lista vacia y el usuario veia
    /// el mismo mensaje de "sin reglas configuradas".
    /// </summary>
    public async Task<(List<RuleResponse> Rules, string? Error)> GetRulesAsync()
    {
        var resp = await SendAsync(HttpMethod.Get, "/api/rules");
        if (!resp.IsSuccessStatusCode)
            return ([], await ReadErrorAsync(resp) ?? $"HTTP {(int)resp.StatusCode}");
        try
        {
            var rules = await resp.Content.ReadFromJsonAsync<List<RuleResponse>>();
            return (rules ?? [], null);
        }
        catch (Exception ex)
        {
            return ([], $"Respuesta no valida del servidor: {ex.Message}");
        }
    }

    public async Task<(bool Ok, string? Error)> CreateRuleAsync(CreateRuleRequest req)
    {
        var resp = await SendAsync(HttpMethod.Post, "/api/rules", req);
        if (resp.IsSuccessStatusCode) return (true, null);
        return (false, await ReadErrorAsync(resp));
    }

    public async Task<(bool Ok, string? Error)> UpdateRuleAsync(Guid id, UpdateRuleRequest req)
    {
        var resp = await SendAsync(HttpMethod.Put, $"/api/rules/{id}", req);
        if (resp.IsSuccessStatusCode) return (true, null);
        return (false, await ReadErrorAsync(resp));
    }

    public async Task DeleteRuleAsync(Guid id)
    {
        await SendAsync(HttpMethod.Delete, $"/api/rules/{id}");
    }

    // ── Excepciones de regla por modulo ──

    public async Task<(List<RuleExceptionResponse> Exceptions, string? Error)> GetRuleExceptionsAsync()
    {
        var resp = await SendAsync(HttpMethod.Get, "/api/rule-exceptions");
        if (!resp.IsSuccessStatusCode)
            return ([], await ReadErrorAsync(resp) ?? $"HTTP {(int)resp.StatusCode}");
        try
        {
            var items = await resp.Content.ReadFromJsonAsync<List<RuleExceptionResponse>>();
            return (items ?? [], null);
        }
        catch (Exception ex)
        {
            return ([], $"Respuesta no valida del servidor: {ex.Message}");
        }
    }

    public async Task<(RuleExceptionResponse? Exception, string? Error)> CreateRuleExceptionAsync(CreateRuleExceptionRequest req)
    {
        var resp = await SendAsync(HttpMethod.Post, "/api/rule-exceptions", req);
        if (!resp.IsSuccessStatusCode) return (null, await ReadErrorAsync(resp));
        try
        {
            return (await resp.Content.ReadFromJsonAsync<RuleExceptionResponse>(), null);
        }
        catch (Exception ex)
        {
            return (null, $"Respuesta no valida del servidor: {ex.Message}");
        }
    }

    public async Task<(bool Ok, string? Error)> DeleteRuleExceptionAsync(Guid id)
    {
        var resp = await SendAsync(HttpMethod.Delete, $"/api/rule-exceptions/{id}");
        if (resp.IsSuccessStatusCode) return (true, null);
        return (false, await ReadErrorAsync(resp));
    }

    // ── Modules ──

    public async Task<List<AiModuleResponse>> GetModulesAsync(string? providerType = null, string? moduleType = null)
    {
        var query = "/api/modules";
        var parts = new List<string>();
        if (providerType is not null) parts.Add($"providerType={providerType}");
        if (moduleType is not null) parts.Add($"moduleType={moduleType}");
        if (parts.Count > 0) query += "?" + string.Join("&", parts);
        var resp = await SendAsync(HttpMethod.Get, query);
        if (!resp.IsSuccessStatusCode) return [];
        return await resp.Content.ReadFromJsonAsync<List<AiModuleResponse>>() ?? [];
    }

    /// <summary>Frase de muestra (mp3) con la voz de texto a voz pedida.</summary>
    public async Task<(byte[]? Audio, string? Error)> PreviewVoiceAsync(VoicePreviewRequest req)
    {
        var resp = await SendAsync(HttpMethod.Post, "/api/voice-preview", req);
        if (!resp.IsSuccessStatusCode) return (null, await ReadErrorAsync(resp));
        return (await resp.Content.ReadAsByteArrayAsync(), null);
    }

    /// <summary>
    /// Voces de ElevenLabs de la API key y, con <paramref name="language"/>, las de
    /// la biblioteca publica en ese idioma (filtradas por acento y uso si vienen),
    /// junto con los acentos y usos que hay para ese idioma.
    /// </summary>
    public async Task<(VoiceListResponse? Voices, string? Error)> GetElevenLabsVoicesAsync(
        Guid apiKeyId, string? language, string? accent = null, string? useCase = null)
    {
        var url = $"/api/elevenlabs/voices?apiKeyId={apiKeyId}";
        if (!string.IsNullOrWhiteSpace(language)) url += "&language=" + Uri.EscapeDataString(language);
        if (!string.IsNullOrWhiteSpace(accent)) url += "&accent=" + Uri.EscapeDataString(accent);
        if (!string.IsNullOrWhiteSpace(useCase)) url += "&useCase=" + Uri.EscapeDataString(useCase);
        var resp = await SendAsync(HttpMethod.Get, url);
        if (resp.IsSuccessStatusCode)
            return (await resp.Content.ReadFromJsonAsync<VoiceListResponse>(), null);
        return (null, await ReadErrorAsync(resp));
    }

    /// <summary>
    /// URL con la que reproducir la muestra de una voz de ElevenLabs. Las de su
    /// almacen en Google Storage pasan por el servidor, que las sirve como audio:
    /// Google las entrega como text/plain y Firefox y Safari no las reproducen.
    /// Cualquier otra se usa tal cual.
    /// </summary>
    /// <summary>
    /// Vista previa real de los subtitulos con esa configuracion: la pinta el
    /// servidor con libass, igual que en el video.
    /// </summary>
    public async Task<(SubtitlePreviewResponse? Preview, string? Error)> GetSubtitlePreviewAsync(
        SubtitlesConfig config, string background)
    {
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        var url = "/api/subtitles/preview"
            + $"?words={config.WordsPerGroup}"
            + "&color=" + Uri.EscapeDataString(config.HighlightColor)
            + "&size=" + config.SizePercent.ToString(inv)
            + "&position=" + config.PositionPercent.ToString(inv)
            + "&uppercase=" + (config.Uppercase ? "true" : "false")
            + "&background=" + Uri.EscapeDataString(background);
        var resp = await SendAsync(HttpMethod.Get, url);
        if (resp.IsSuccessStatusCode)
            return (await resp.Content.ReadFromJsonAsync<SubtitlePreviewResponse>(), null);
        return (null, await ReadErrorAsync(resp));
    }

    public string ElevenLabsSampleUrl(string previewUrl) =>
        previewUrl.StartsWith("https://storage.googleapis.com/eleven-", StringComparison.OrdinalIgnoreCase)
            ? new Uri(_http.BaseAddress!, "/api/elevenlabs/voice-sample?url=" + Uri.EscapeDataString(previewUrl)).ToString()
            : previewUrl;

    public async Task<AiModuleResponse?> GetModuleAsync(Guid id)
    {
        var resp = await SendAsync(HttpMethod.Get, $"/api/modules/{id}");
        if (!resp.IsSuccessStatusCode) return null;
        return await resp.Content.ReadFromJsonAsync<AiModuleResponse>();
    }

    public async Task<(bool Ok, string? Error, Guid? ModuleId)> CreateModuleAsync(CreateAiModuleRequest req)
    {
        var resp = await SendAsync(HttpMethod.Post, "/api/modules", req);
        if (resp.IsSuccessStatusCode)
        {
            var created = await resp.Content.ReadFromJsonAsync<AiModuleResponse>();
            return (true, null, created?.Id);
        }
        return (false, await ReadErrorAsync(resp), null);
    }

    /// <summary>
    /// Duplica un modulo del catalogo. A diferencia de crear uno nuevo con los mismos
    /// datos, la copia hereda el historial de versiones del prompt y las excepciones
    /// de regla del original.
    /// </summary>
    public async Task<(bool Ok, string? Error, Guid? ModuleId)> DuplicateModuleAsync(Guid id, DuplicateAiModuleRequest req)
    {
        var resp = await SendAsync(HttpMethod.Post, $"/api/modules/{id}/duplicate", req);
        if (resp.IsSuccessStatusCode)
        {
            var created = await resp.Content.ReadFromJsonAsync<AiModuleResponse>();
            return (true, null, created?.Id);
        }
        return (false, await ReadErrorAsync(resp), null);
    }

    /// <summary>Guarda de una vez todos los campos editables de un modulo.</summary>
    public async Task<(bool Ok, string? Error)> UpdateModuleAsync(Guid moduleId, AiModuleResponse module)
    {
        var body = new
        {
            module.Name,
            module.Description,
            module.ProviderType,
            module.ModuleType,
            module.ModelName,
            module.ApiKeyId,
            module.Configuration,
            module.IsEnabled
        };
        var resp = await SendAsync(HttpMethod.Put, $"/api/modules/{moduleId}", body);
        if (resp.IsSuccessStatusCode) return (true, null);
        return (false, await ReadErrorAsync(resp));
    }

    public async Task<(bool Ok, string? Error)> UpdateModuleApiKeyAsync(Guid moduleId, AiModuleResponse current, Guid? newApiKeyId)
    {
        var body = new
        {
            current.Name,
            current.Description,
            current.ProviderType,
            current.ModuleType,
            current.ModelName,
            ApiKeyId = newApiKeyId,
            current.Configuration,
            current.IsEnabled
        };
        var resp = await SendAsync(HttpMethod.Put, $"/api/modules/{moduleId}", body);
        if (resp.IsSuccessStatusCode) return (true, null);
        return (false, await ReadErrorAsync(resp));
    }

    public async Task<(bool Ok, string? Error)> UpdateModuleConfigAsync(Guid moduleId, AiModuleResponse current, string? newConfig)
    {
        var body = new
        {
            current.Name,
            current.Description,
            current.ProviderType,
            current.ModuleType,
            current.ModelName,
            current.ApiKeyId,
            Configuration = newConfig,
            current.IsEnabled
        };
        var resp = await SendAsync(HttpMethod.Put, $"/api/modules/{moduleId}", body);
        if (resp.IsSuccessStatusCode) return (true, null);
        return (false, await ReadErrorAsync(resp));
    }

    public async Task<(bool Ok, string? Error)> UpdateModuleModelAsync(Guid moduleId, AiModuleResponse current, string newModelName)
    {
        var body = new
        {
            current.Name,
            current.Description,
            current.ProviderType,
            current.ModuleType,
            ModelName = newModelName,
            current.ApiKeyId,
            current.Configuration,
            current.IsEnabled
        };
        var resp = await SendAsync(HttpMethod.Put, $"/api/modules/{moduleId}", body);
        if (resp.IsSuccessStatusCode) return (true, null);
        return (false, await ReadErrorAsync(resp));
    }

    public async Task DeleteModuleAsync(Guid id)
    {
        await SendAsync(HttpMethod.Delete, $"/api/modules/{id}");
    }

    // Cuenta en cuantos proyectos se usa un modulo de catalogo (opcionalmente excluyendo uno).
    public async Task<ModuleUsageResponse> GetModuleUsageAsync(Guid moduleId, Guid? excludeProjectId = null)
    {
        var query = $"/api/modules/{moduleId}/usage";
        if (excludeProjectId is not null) query += $"?excludeProjectId={excludeProjectId}";
        var resp = await SendAsync(HttpMethod.Get, query);
        if (!resp.IsSuccessStatusCode) return new ModuleUsageResponse(0, []);
        return await resp.Content.ReadFromJsonAsync<ModuleUsageResponse>() ?? new ModuleUsageResponse(0, []);
    }

    // Reapunta un nodo del pipeline a otro modulo de catalogo (mismo tipo).
    public async Task<(bool Ok, string? Error)> ReassignProjectModuleAsync(Guid projectId, Guid projectModuleId, Guid newAiModuleId)
    {
        var resp = await SendAsync(HttpMethod.Put,
            $"/api/projects/{projectId}/modules/{projectModuleId}/reassign",
            new ReassignProjectModuleRequest(newAiModuleId));
        if (resp.IsSuccessStatusCode) return (true, null);
        return (false, await ReadErrorAsync(resp));
    }

    // ── Module Files ──

    public async Task<List<ModuleFileResponse>> UploadModuleFilesAsync(Guid projectModuleId, MultipartFormDataContent content)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, $"/api/project-modules/{projectModuleId}/files");
        request.SetBrowserRequestCredentials(BrowserRequestCredentials.Include);
        request.Content = content;
        var resp = await _http.SendAsync(request);
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException(await ReadErrorAsync(resp) ?? "Error al subir archivos");
        return await resp.Content.ReadFromJsonAsync<List<ModuleFileResponse>>() ?? [];
    }

    public async Task<List<ModuleFileResponse>> GetModuleFilesAsync(Guid projectModuleId)
    {
        var resp = await SendAsync(HttpMethod.Get, $"/api/project-modules/{projectModuleId}/files");
        if (!resp.IsSuccessStatusCode) return [];
        return await resp.Content.ReadFromJsonAsync<List<ModuleFileResponse>>() ?? [];
    }

    public async Task<List<ModuleFileResponse>> GetAllModuleFilesAsync()
    {
        var resp = await SendAsync(HttpMethod.Get, "/api/module-files");
        if (!resp.IsSuccessStatusCode) return [];
        return await resp.Content.ReadFromJsonAsync<List<ModuleFileResponse>>() ?? [];
    }

    /// <summary>
    /// Indice resuelto de un nodo Directorio: lo mismo que recibira el modulo
    /// de destino, con la URL de cada fichero ya montada sobre el dominio
    /// publico, mas los errores de validacion si el indice no es valido.
    /// </summary>
    /// <param name="folder">Carpeta a la que limita el nodo la ejecucion, si la hay:
    /// la vista previa ensena entonces lo mismo que recibira el modulo.</param>
    public async Task<DirectoryIndexPreviewResponse?> GetDirectoryIndexAsync(
        Guid projectModuleId, string? folder = null)
    {
        var query = string.IsNullOrWhiteSpace(folder)
            ? ""
            : $"?folder={Uri.EscapeDataString(folder.Trim())}";
        var resp = await SendAsync(HttpMethod.Get, $"/api/project-modules/{projectModuleId}/directory-index{query}");
        if (!resp.IsSuccessStatusCode) return null;
        return await resp.Content.ReadFromJsonAsync<DirectoryIndexPreviewResponse>();
    }

    public async Task DeleteModuleFileAsync(Guid fileId)
    {
        await SendAsync(HttpMethod.Delete, $"/api/module-files/{fileId}");
    }

    // ── Proyectos (agrupacion de pipelines) ──
    // El "Proyecto" del listado /projects: titulo, descripcion y los pipelines
    // que agrupa. Organizativo: borrarlo no borra ningun pipeline.

    public async Task<List<ProjectGroupResponse>> GetProjectGroupsAsync()
    {
        var resp = await SendAsync(HttpMethod.Get, "/api/project-groups");
        if (!resp.IsSuccessStatusCode) return [];
        return await resp.Content.ReadFromJsonAsync<List<ProjectGroupResponse>>() ?? [];
    }

    public async Task<(bool Ok, string? Error)> CreateProjectGroupAsync(CreateProjectGroupRequest req)
    {
        var resp = await SendAsync(HttpMethod.Post, "/api/project-groups", req);
        if (resp.IsSuccessStatusCode) return (true, null);
        return (false, await ReadErrorAsync(resp));
    }

    public async Task<(bool Ok, string? Error)> UpdateProjectGroupAsync(Guid id, UpdateProjectGroupRequest req)
    {
        var resp = await SendAsync(HttpMethod.Put, $"/api/project-groups/{id}", req);
        if (resp.IsSuccessStatusCode) return (true, null);
        return (false, await ReadErrorAsync(resp));
    }

    /// <summary>Borra la agrupacion; sus pipelines se quedan sin agrupar.</summary>
    public async Task<(bool Ok, string? Error)> DeleteProjectGroupAsync(Guid id)
    {
        var resp = await SendAsync(HttpMethod.Delete, $"/api/project-groups/{id}");
        if (resp.IsSuccessStatusCode) return (true, null);
        return (false, await ReadErrorAsync(resp));
    }

    /// <summary>Anade pipelines existentes al proyecto (los saca del que tuvieran).</summary>
    public async Task<(bool Ok, string? Error)> AddProjectsToGroupAsync(Guid groupId, List<Guid> projectIds)
    {
        var resp = await SendAsync(HttpMethod.Post, $"/api/project-groups/{groupId}/projects",
            new AddProjectsToGroupRequest(projectIds));
        if (resp.IsSuccessStatusCode) return (true, null);
        return (false, await ReadErrorAsync(resp));
    }

    /// <summary>Mueve un pipeline a otro proyecto; null lo deja sin agrupar.</summary>
    public async Task<(bool Ok, string? Error)> SetProjectGroupAsync(Guid projectId, Guid? groupId)
    {
        var resp = await SendAsync(HttpMethod.Put, $"/api/projects/{projectId}/group",
            new SetProjectGroupRequest(groupId));
        if (resp.IsSuccessStatusCode) return (true, null);
        return (false, await ReadErrorAsync(resp));
    }

    // ── Projects ──

    public async Task<List<ProjectResponse>> GetProjectsAsync()
    {
        var resp = await SendAsync(HttpMethod.Get, "/api/projects");
        if (!resp.IsSuccessStatusCode) return [];
        return await resp.Content.ReadFromJsonAsync<List<ProjectResponse>>() ?? [];
    }

    public async Task<(bool Ok, string? Error)> CreateProjectAsync(CreateProjectRequest req)
    {
        var resp = await SendAsync(HttpMethod.Post, "/api/projects", req);
        if (resp.IsSuccessStatusCode) return (true, null);
        return (false, await ReadErrorAsync(resp));
    }

    public async Task<ProjectDetailResponse?> GetProjectDetailAsync(Guid id)
    {
        var resp = await SendAsync(HttpMethod.Get, $"/api/projects/{id}");
        if (!resp.IsSuccessStatusCode) return null;
        return await resp.Content.ReadFromJsonAsync<ProjectDetailResponse>();
    }

    /// <summary>Mueve el pipeline a la papelera; no lo borra.</summary>
    public async Task DeleteProjectAsync(Guid id)
    {
        await SendAsync(HttpMethod.Delete, $"/api/projects/{id}");
    }

    // ── Papelera de pipelines ──
    // Lo borrado se conserva aqui hasta que el usuario lo elimina expresamente.

    public async Task<List<TrashedProjectResponse>> GetTrashedProjectsAsync()
    {
        var resp = await SendAsync(HttpMethod.Get, "/api/projects/trash");
        if (!resp.IsSuccessStatusCode) return [];
        return await resp.Content.ReadFromJsonAsync<List<TrashedProjectResponse>>() ?? [];
    }

    public async Task<(bool Ok, string? Error)> RestoreProjectAsync(Guid id)
    {
        var resp = await SendAsync(HttpMethod.Post, $"/api/projects/{id}/restore");
        if (resp.IsSuccessStatusCode) return (true, null);
        return (false, await ReadErrorAsync(resp));
    }

    /// <summary>Borrado definitivo desde la papelera: no tiene vuelta atras.</summary>
    public async Task<(bool Ok, string? Error)> DeleteProjectPermanentlyAsync(Guid id)
    {
        var resp = await SendAsync(HttpMethod.Delete, $"/api/projects/{id}/permanent");
        if (resp.IsSuccessStatusCode) return (true, null);
        return (false, await ReadErrorAsync(resp));
    }

    public async Task<(bool Ok, string? Error)> UpdateProjectAsync(Guid id, UpdateProjectRequest req)
    {
        var resp = await SendAsync(HttpMethod.Put, $"/api/projects/{id}", req);
        if (resp.IsSuccessStatusCode) return (true, null);
        return (false, await ReadErrorAsync(resp));
    }

    public async Task<(bool Ok, string? Error)> SetProjectPinAsync(Guid id, bool isPinned)
    {
        var resp = await SendAsync(HttpMethod.Put, $"/api/projects/{id}/pin", new SetProjectPinRequest(isPinned));
        if (resp.IsSuccessStatusCode) return (true, null);
        return (false, await ReadErrorAsync(resp));
    }

    public async Task<ProjectResponse?> DuplicateProjectAsync(Guid id)
    {
        var resp = await SendAsync(HttpMethod.Post, $"/api/projects/{id}/duplicate");
        if (!resp.IsSuccessStatusCode) return null;
        return await resp.Content.ReadFromJsonAsync<ProjectResponse>();
    }

    public async Task<(bool Ok, string? Error)> SaveGraphAsync(Guid projectId, SaveGraphRequest req)
    {
        var resp = await SendAsync(HttpMethod.Put, $"/api/projects/{projectId}/graph/save", req);
        if (resp.IsSuccessStatusCode) return (true, null);
        return (false, await ReadErrorAsync(resp));
    }

    // ── ProjectModules (Pipeline) ──

    public async Task<(bool Ok, string? Error)> AddProjectModuleAsync(Guid projectId, AddProjectModuleRequest req)
    {
        var resp = await SendAsync(HttpMethod.Post, $"/api/projects/{projectId}/modules", req);
        if (resp.IsSuccessStatusCode) return (true, null);
        return (false, await ReadErrorAsync(resp));
    }


    public async Task<(bool Ok, string? Error)> UpdateProjectModuleAsync(Guid projectId, Guid id, UpdateProjectModuleRequest req)
    {
        var resp = await SendAsync(HttpMethod.Put, $"/api/projects/{projectId}/modules/{id}", req);
        if (resp.IsSuccessStatusCode) return (true, null);
        return (false, await ReadErrorAsync(resp));
    }

    public async Task<(bool Ok, string? Error)> DeleteProjectModuleAsync(Guid projectId, Guid id)
    {
        var resp = await SendAsync(HttpMethod.Delete, $"/api/projects/{projectId}/modules/{id}");
        if (resp.IsSuccessStatusCode) return (true, null);
        return (false, await ReadErrorAsync(resp));
    }

    // Inserta un proyecto entero como nodo "SubProject" del pipeline actual.
    public async Task<(bool Ok, string? Error)> AddSubProjectAsync(Guid projectId, AddSubProjectRequest req)
    {
        var resp = await SendAsync(HttpMethod.Post, $"/api/projects/{projectId}/subprojects", req);
        if (resp.IsSuccessStatusCode) return (true, null);
        return (false, await ReadErrorAsync(resp));
    }

    // ── Variables del pipeline ──
    // Se declaran en el proyecto ("tematica", "keyword") y su valor se elige en
    // cada ejecucion; el servidor lo sustituye en los prompts de todos los modulos.

    public async Task<List<ProjectVariableResponse>> GetProjectVariablesAsync(Guid projectId)
    {
        var resp = await SendAsync(HttpMethod.Get, $"/api/projects/{projectId}/variables");
        if (!resp.IsSuccessStatusCode) return [];
        return await resp.Content.ReadFromJsonAsync<List<ProjectVariableResponse>>() ?? [];
    }

    /// <summary>Carpetas de las bibliotecas del pipeline, por nodo Directorio. Alimentan
    /// el desplegable de las variables de tipo carpeta.</summary>
    public async Task<List<DirectoryFoldersResponse>> GetProjectDirectoryFoldersAsync(Guid projectId)
    {
        var resp = await SendAsync(HttpMethod.Get, $"/api/projects/{projectId}/directory-folders");
        if (!resp.IsSuccessStatusCode) return [];
        return await resp.Content.ReadFromJsonAsync<List<DirectoryFoldersResponse>>() ?? [];
    }

    public async Task<(bool Ok, string? Error)> CreateProjectVariableAsync(Guid projectId, CreateProjectVariableRequest req)
    {
        var resp = await SendAsync(HttpMethod.Post, $"/api/projects/{projectId}/variables", req);
        if (resp.IsSuccessStatusCode) return (true, null);
        return (false, await ReadErrorAsync(resp));
    }

    public async Task<(bool Ok, string? Error)> UpdateProjectVariableAsync(
        Guid projectId, Guid variableId, UpdateProjectVariableRequest req)
    {
        var resp = await SendAsync(HttpMethod.Put, $"/api/projects/{projectId}/variables/{variableId}", req);
        if (resp.IsSuccessStatusCode) return (true, null);
        return (false, await ReadErrorAsync(resp));
    }

    public async Task<(bool Ok, string? Error)> DeleteProjectVariableAsync(Guid projectId, Guid variableId)
    {
        var resp = await SendAsync(HttpMethod.Delete, $"/api/projects/{projectId}/variables/{variableId}");
        if (resp.IsSuccessStatusCode) return (true, null);
        return (false, await ReadErrorAsync(resp));
    }

    // ── Executions ──

    public async Task<(bool Ok, string? Error)> ExecuteProjectAsync(
        Guid projectId, string? userInput, bool useHistory = true,
        Dictionary<string, string>? variables = null)
    {
        var resp = await SendAsync(HttpMethod.Post, $"/api/projects/{projectId}/execute",
            new ExecuteProjectRequest(userInput, useHistory, variables));
        if (!resp.IsSuccessStatusCode && (int)resp.StatusCode != 202)
        {
            return (false, await ReadErrorAsync(resp));
        }
        return (true, null);
    }

    public async Task<List<ExecutionResponse>> GetExecutionsAsync(Guid projectId)
    {
        var resp = await SendAsync(HttpMethod.Get, $"/api/projects/{projectId}/executions");
        if (!resp.IsSuccessStatusCode) return [];
        return await resp.Content.ReadFromJsonAsync<List<ExecutionResponse>>() ?? [];
    }

    public async Task<List<ExecutionFeedbackResponse>> GetProjectFeedbackAsync(Guid projectId)
    {
        var resp = await SendAsync(HttpMethod.Get, $"/api/projects/{projectId}/feedback");
        if (!resp.IsSuccessStatusCode) return [];
        return await resp.Content.ReadFromJsonAsync<List<ExecutionFeedbackResponse>>() ?? [];
    }

    public async Task<List<AnalystModelOption>> GetAnalystModelsAsync()
    {
        var resp = await SendAsync(HttpMethod.Get, "/api/analyst/models");
        if (!resp.IsSuccessStatusCode) return [];
        return await resp.Content.ReadFromJsonAsync<List<AnalystModelOption>>() ?? [];
    }

    public async Task<LearningConfigResponse?> GetLearningConfigAsync(Guid projectId)
    {
        var resp = await SendAsync(HttpMethod.Get, $"/api/projects/{projectId}/learning-config");
        if (!resp.IsSuccessStatusCode) return null;
        return await resp.Content.ReadFromJsonAsync<LearningConfigResponse>();
    }

    public async Task<LearningConfigResponse?> UpdateLearningConfigAsync(Guid projectId, UpdateLearningConfigRequest req)
    {
        var resp = await SendAsync(HttpMethod.Put, $"/api/projects/{projectId}/learning-config", req);
        if (!resp.IsSuccessStatusCode) return null;
        return await resp.Content.ReadFromJsonAsync<LearningConfigResponse>();
    }

    public async Task<LearningDocResponse?> GetLearningAsync(Guid projectId)
    {
        var resp = await SendAsync(HttpMethod.Get, $"/api/projects/{projectId}/learning");
        if (!resp.IsSuccessStatusCode) return null;
        return await resp.Content.ReadFromJsonAsync<LearningDocResponse>();
    }

    public async Task<bool> ResetLearningAsync(Guid projectId)
    {
        var resp = await SendAsync(HttpMethod.Delete, $"/api/projects/{projectId}/learning");
        return resp.IsSuccessStatusCode;
    }

    public async Task<ExecutionDetailResponse?> GetExecutionDetailAsync(Guid id)
    {
        var resp = await SendAsync(HttpMethod.Get, $"/api/executions/{id}");
        if (!resp.IsSuccessStatusCode) return null;
        return await resp.Content.ReadFromJsonAsync<ExecutionDetailResponse>();
    }

    public async Task<List<ExecutionLogResponse>?> GetExecutionLogsAsync(Guid executionId)
    {
        var resp = await SendAsync(HttpMethod.Get, $"/api/executions/{executionId}/logs");
        if (!resp.IsSuccessStatusCode) return null;
        return await resp.Content.ReadFromJsonAsync<List<ExecutionLogResponse>>();
    }

    public async Task<(bool Ok, string? Error)> RetryFromModuleAsync(
        Guid executionId, Guid projectModuleId, string? comment)
    {
        var resp = await SendAsync(HttpMethod.Post,
            $"/api/executions/{executionId}/retry-from-module",
            new RetryFromModuleRequest(projectModuleId, comment));
        if (!resp.IsSuccessStatusCode && (int)resp.StatusCode != 202)
        {
            return (false, await ReadErrorAsync(resp));
        }
        return (true, null);
    }

    public async Task<(bool Ok, string? Error)> OrchestratorReviewAsync(
        Guid executionId, bool approved, string? comment)
    {
        var resp = await SendAsync(HttpMethod.Post,
            $"/api/executions/{executionId}/orchestrator-review",
            new OrchestratorReviewRequest(approved, comment));
        if (!resp.IsSuccessStatusCode && (int)resp.StatusCode != 202)
        {
            return (false, await ReadErrorAsync(resp));
        }
        return (true, null);
    }

    public async Task<(bool Ok, string? Error)> CheckpointReviewAsync(
        Guid executionId, bool approved)
    {
        var resp = await SendAsync(HttpMethod.Post,
            $"/api/executions/{executionId}/checkpoint-review",
            new CheckpointReviewRequest(approved));
        if (!resp.IsSuccessStatusCode && (int)resp.StatusCode != 202)
        {
            return (false, await ReadErrorAsync(resp));
        }
        return (true, null);
    }

    // ── OrchestratorOutput CRUD ──

    public async Task<(OrchestratorOutputResponse? Output, string? Error)> CreateOrchestratorOutputAsync(
        Guid projectId, Guid moduleId, OrchestratorOutputRequest req)
    {
        var resp = await SendAsync(HttpMethod.Post, $"/api/projects/{projectId}/modules/{moduleId}/orchestrator-outputs", req);
        if (!resp.IsSuccessStatusCode) return (null, await ReadErrorAsync(resp));
        return (await resp.Content.ReadFromJsonAsync<OrchestratorOutputResponse>(), null);
    }

    public async Task<(OrchestratorOutputResponse? Output, string? Error)> UpdateOrchestratorOutputAsync(
        Guid projectId, Guid moduleId, Guid outputId, OrchestratorOutputRequest req)
    {
        var resp = await SendAsync(HttpMethod.Put, $"/api/projects/{projectId}/modules/{moduleId}/orchestrator-outputs/{outputId}", req);
        if (!resp.IsSuccessStatusCode) return (null, await ReadErrorAsync(resp));
        return (await resp.Content.ReadFromJsonAsync<OrchestratorOutputResponse>(), null);
    }

    public async Task<(bool Ok, string? Error)> DeleteOrchestratorOutputAsync(
        Guid projectId, Guid moduleId, Guid outputId)
    {
        var resp = await SendAsync(HttpMethod.Delete, $"/api/projects/{projectId}/modules/{moduleId}/orchestrator-outputs/{outputId}");
        if (!resp.IsSuccessStatusCode) return (false, await ReadErrorAsync(resp));
        return (true, null);
    }

    public async Task<bool> CancelExecutionAsync(Guid projectId)
    {
        var resp = await SendAsync(HttpMethod.Post, $"/api/projects/{projectId}/cancel");
        return resp.IsSuccessStatusCode;
    }

    // ── Build Info ──

    public async Task<BuildInfoResponse?> GetBuildInfoAsync()
    {
        var resp = await SendAsync(HttpMethod.Get, "/api/build-info");
        if (!resp.IsSuccessStatusCode) return null;
        return await resp.Content.ReadFromJsonAsync<BuildInfoResponse>();
    }

    // ── Internal ──

    private const int MaxRetries = 2;

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string url, object? body = null)
    {
        for (int attempt = 0; ; attempt++)
        {
            var request = new HttpRequestMessage(method, url);
            request.SetBrowserRequestCredentials(BrowserRequestCredentials.Include);

            if (body is not null)
            {
                request.Content = JsonContent.Create(body);
            }

            try
            {
                var response = await _http.SendAsync(request);
                if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized &&
                    !url.StartsWith("/api/auth/"))
                {
                    _auth.RequireLogin();
                }
                return response;
            }
            catch (HttpRequestException) when (attempt < MaxRetries)
            {
                await Task.Delay(1000 * (attempt + 1));
            }
            catch (HttpRequestException)
            {
                throw new HttpRequestException(
                    $"No se pudo conectar al servidor ({_http.BaseAddress}). " +
                    "Verifica que el servidor este corriendo en el puerto correcto.");
            }
            catch (Exception ex) when (ex.Message.Contains("NetworkError") || ex.Message.Contains("fetch"))
            {
                if (attempt < MaxRetries)
                {
                    await Task.Delay(1000 * (attempt + 1));
                    continue;
                }
                throw new HttpRequestException(
                    $"Error de red al conectar con {_http.BaseAddress}. " +
                    "Verifica que el servidor este corriendo y que el certificado HTTPS sea valido.");
            }
        }
    }

    // ── Buffer Channels ──

    public async Task<(List<BufferChannelDto>? Channels, string? Error)> GetBufferChannelsAsync(string apiKey)
    {
        var encoded = Uri.EscapeDataString(apiKey);
        var resp = await SendAsync(HttpMethod.Get, $"/api/buffer/channels?apiKey={encoded}");
        if (resp.IsSuccessStatusCode)
        {
            var list = await resp.Content.ReadFromJsonAsync<List<BufferChannelDto>>();
            return (list, null);
        }
        return (null, await ReadErrorAsync(resp));
    }

    // ── Social Connections (Redes sociales) ──

    public async Task<List<SocialConnectionResponse>> GetSocialConnectionsAsync()
    {
        var resp = await SendAsync(HttpMethod.Get, "/api/social-connections");
        if (!resp.IsSuccessStatusCode) return [];
        return await resp.Content.ReadFromJsonAsync<List<SocialConnectionResponse>>() ?? [];
    }

    public async Task<(bool Ok, string? Error)> CreateSocialConnectionAsync(CreateSocialConnectionRequest req)
    {
        var resp = await SendAsync(HttpMethod.Post, "/api/social-connections", req);
        if (resp.IsSuccessStatusCode) return (true, null);
        return (false, await ReadErrorAsync(resp));
    }

    public async Task<(bool Ok, string? Error)> UpdateSocialConnectionAsync(Guid id, UpdateSocialConnectionRequest req)
    {
        var resp = await SendAsync(HttpMethod.Put, $"/api/social-connections/{id}", req);
        if (resp.IsSuccessStatusCode) return (true, null);
        return (false, await ReadErrorAsync(resp));
    }

    public async Task DeleteSocialConnectionAsync(Guid id)
    {
        await SendAsync(HttpMethod.Delete, $"/api/social-connections/{id}");
    }

    // ── Agentes ──

    public async Task<List<AgentSummaryResponse>> GetAgentsAsync()
    {
        var resp = await SendAsync(HttpMethod.Get, "/api/agents");
        if (!resp.IsSuccessStatusCode) return [];
        return await resp.Content.ReadFromJsonAsync<List<AgentSummaryResponse>>() ?? [];
    }

    public async Task<AgentDetailResponse?> GetAgentAsync(Guid id)
    {
        var resp = await SendAsync(HttpMethod.Get, $"/api/agents/{id}");
        if (!resp.IsSuccessStatusCode) return null;
        return await resp.Content.ReadFromJsonAsync<AgentDetailResponse>();
    }

    public Task<(AgentDetailResponse? Agent, string? Error)> CreateAgentAsync(SaveAgentRequest req) =>
        AgentCallAsync(HttpMethod.Post, "/api/agents", req);

    public Task<(AgentDetailResponse? Agent, string? Error)> UpdateAgentAsync(Guid id, SaveAgentRequest req) =>
        AgentCallAsync(HttpMethod.Put, $"/api/agents/{id}", req);

    public async Task<bool> DeleteAgentAsync(Guid id)
    {
        var resp = await SendAsync(HttpMethod.Delete, $"/api/agents/{id}");
        return resp.IsSuccessStatusCode;
    }

    public Task<(AgentDetailResponse? Agent, string? Error)> AddAgentSkillAsync(Guid agentId, AddAgentSkillRequest req) =>
        AgentCallAsync(HttpMethod.Post, $"/api/agents/{agentId}/skills", req);

    public Task<(AgentDetailResponse? Agent, string? Error)> UpdateAgentSkillAsync(Guid agentId, Guid skillId, UpdateAgentSkillRequest req) =>
        AgentCallAsync(HttpMethod.Put, $"/api/agents/{agentId}/skills/{skillId}", req);

    public Task<(AgentDetailResponse? Agent, string? Error)> RemoveAgentSkillAsync(Guid agentId, Guid skillId) =>
        AgentCallAsync(HttpMethod.Delete, $"/api/agents/{agentId}/skills/{skillId}", null);

    private async Task<(AgentDetailResponse? Agent, string? Error)> AgentCallAsync(HttpMethod method, string url, object? body)
    {
        var resp = await SendAsync(method, url, body);
        if (!resp.IsSuccessStatusCode) return (null, await ReadErrorAsync(resp));
        return (await resp.Content.ReadFromJsonAsync<AgentDetailResponse>(), null);
    }

    public async Task<AgentActivityResponse?> GetAgentActivityAsync(Guid id, bool all = false)
    {
        var resp = await SendAsync(HttpMethod.Get, $"/api/agents/{id}/activity{(all ? "?all=true" : "")}");
        if (!resp.IsSuccessStatusCode) return null;
        return await resp.Content.ReadFromJsonAsync<AgentActivityResponse>();
    }

    public Task<(string? Reply, string? Error)> ChatWithAgentAsync(Guid id, string message) =>
        AgentReplyAsync($"/api/agents/{id}/chat", new AgentChatRequest(message));

    public Task<(string? Reply, string? Error)> WakeAgentAsync(Guid id) =>
        AgentReplyAsync($"/api/agents/{id}/wake", null);

    public Task<(string? Reply, string? Error)> ResolveAgentRunAsync(Guid agentId, Guid runId, bool approved) =>
        AgentReplyAsync($"/api/agents/{agentId}/runs/{runId}/approval", new AgentApprovalRequest(approved));

    public Task<(string? Reply, string? Error)> ResolveAgentChangeAsync(Guid agentId, Guid changeId, bool approved) =>
        AgentReplyAsync($"/api/agents/{agentId}/changes/{changeId}/approval", new AgentApprovalRequest(approved));

    private async Task<(string? Reply, string? Error)> AgentReplyAsync(string url, object? body)
    {
        var resp = await SendAsync(HttpMethod.Post, url, body);
        if (!resp.IsSuccessStatusCode) return (null, await ReadErrorAsync(resp));
        return ((await resp.Content.ReadFromJsonAsync<AgentChatResponse>())?.Reply, null);
    }

    public async Task<(SkillDescriptionResponse? Result, string? Error)> GenerateSkillDescriptionAsync(Guid projectId)
    {
        var resp = await SendAsync(HttpMethod.Post, $"/api/projects/{projectId}/skill-description/generate");
        if (!resp.IsSuccessStatusCode) return (null, await ReadErrorAsync(resp));
        return (await resp.Content.ReadFromJsonAsync<SkillDescriptionResponse>(), null);
    }

    public async Task<(SkillDescriptionResponse? Result, string? Error)> UpdateSkillDescriptionAsync(Guid projectId, string? description)
    {
        var resp = await SendAsync(HttpMethod.Put, $"/api/projects/{projectId}/skill-description", new UpdateSkillDescriptionRequest(description));
        if (!resp.IsSuccessStatusCode) return (null, await ReadErrorAsync(resp));
        return (await resp.Content.ReadFromJsonAsync<SkillDescriptionResponse>(), null);
    }

    public async Task<AgentSettingsResponse?> GetAgentSettingsAsync()
    {
        var resp = await SendAsync(HttpMethod.Get, "/api/settings/agents");
        if (!resp.IsSuccessStatusCode) return null;
        return await resp.Content.ReadFromJsonAsync<AgentSettingsResponse>();
    }

    public async Task<(AgentSettingsResponse? Result, string? Error)> SaveAgentSettingsAsync(SaveAgentSettingsRequest req)
    {
        var resp = await SendAsync(HttpMethod.Put, "/api/settings/agents", req);
        if (!resp.IsSuccessStatusCode) return (null, await ReadErrorAsync(resp));
        return (await resp.Content.ReadFromJsonAsync<AgentSettingsResponse>(), null);
    }

    // ── Messaging Connections (Mensajeria) ──

    public async Task<List<MessagingConnectionResponse>> GetMessagingConnectionsAsync()
    {
        var resp = await SendAsync(HttpMethod.Get, "/api/messaging-connections");
        if (!resp.IsSuccessStatusCode) return [];
        return await resp.Content.ReadFromJsonAsync<List<MessagingConnectionResponse>>() ?? [];
    }

    public async Task<(bool Ok, string? Error)> CreateMessagingConnectionAsync(CreateMessagingConnectionRequest req)
    {
        var resp = await SendAsync(HttpMethod.Post, "/api/messaging-connections", req);
        if (resp.IsSuccessStatusCode) return (true, null);
        return (false, await ReadErrorAsync(resp));
    }

    public async Task<(bool Ok, string? Error)> UpdateMessagingConnectionAsync(Guid id, UpdateMessagingConnectionRequest req)
    {
        var resp = await SendAsync(HttpMethod.Put, $"/api/messaging-connections/{id}", req);
        if (resp.IsSuccessStatusCode) return (true, null);
        return (false, await ReadErrorAsync(resp));
    }

    public async Task DeleteMessagingConnectionAsync(Guid id)
    {
        await SendAsync(HttpMethod.Delete, $"/api/messaging-connections/{id}");
    }

    // ── Project ↔ Connections assignment ──

    public async Task<ProjectConnectionsDto?> GetProjectConnectionsAsync(Guid projectId)
    {
        var resp = await SendAsync(HttpMethod.Get, $"/api/projects/{projectId}/connections");
        if (!resp.IsSuccessStatusCode) return null;
        return await resp.Content.ReadFromJsonAsync<ProjectConnectionsDto>();
    }

    public async Task<(bool Ok, string? Error)> SaveProjectConnectionsAsync(Guid projectId, ProjectConnectionsDto dto)
    {
        var resp = await SendAsync(HttpMethod.Put, $"/api/projects/{projectId}/connections", dto);
        if (resp.IsSuccessStatusCode) return (true, null);
        return (false, await ReadErrorAsync(resp));
    }

    // ── Shopify Connections ──

    public async Task<List<ShopifyConnectionResponse>> GetShopifyConnectionsAsync()
    {
        var resp = await SendAsync(HttpMethod.Get, "/api/shopify-connections");
        if (!resp.IsSuccessStatusCode) return [];
        return await resp.Content.ReadFromJsonAsync<List<ShopifyConnectionResponse>>() ?? [];
    }

    public async Task<(bool Ok, string? Error)> CreateShopifyConnectionAsync(CreateShopifyConnectionRequest req)
    {
        var resp = await SendAsync(HttpMethod.Post, "/api/shopify-connections", req);
        if (resp.IsSuccessStatusCode) return (true, null);
        return (false, await ReadErrorAsync(resp));
    }

    public async Task<(bool Ok, string? Error)> UpdateShopifyConnectionAsync(Guid id, UpdateShopifyConnectionRequest req)
    {
        var resp = await SendAsync(HttpMethod.Put, $"/api/shopify-connections/{id}", req);
        if (resp.IsSuccessStatusCode) return (true, null);
        return (false, await ReadErrorAsync(resp));
    }

    public async Task DeleteShopifyConnectionAsync(Guid id)
    {
        await SendAsync(HttpMethod.Delete, $"/api/shopify-connections/{id}");
    }

    public async Task<(List<ShopifyBlogDto>? Blogs, string? Error)> GetProjectShopifyBlogsAsync(Guid projectId)
    {
        var resp = await SendAsync(HttpMethod.Get, $"/api/projects/{projectId}/shopify/blogs");
        if (resp.IsSuccessStatusCode)
            return (await resp.Content.ReadFromJsonAsync<List<ShopifyBlogDto>>(), null);
        return (null, await ReadErrorAsync(resp));
    }

    // ── Google Search Console ──

    public async Task<(List<SearchConsoleSiteDto>? Sites, string? Error)> GetSearchConsoleSitesAsync(Guid apiKeyId)
    {
        var resp = await SendAsync(HttpMethod.Get, $"/api/search-console/sites?apiKeyId={apiKeyId}");
        if (resp.IsSuccessStatusCode)
            return (await resp.Content.ReadFromJsonAsync<List<SearchConsoleSiteDto>>(), null);
        return (null, await ReadErrorAsync(resp));
    }

    // ── Shopify (modulo de tienda) ──

    public async Task<(ShopifyConnectionCheckDto? Check, string? Error)> CheckShopifyConnectionAsync(Guid connectionId)
    {
        var resp = await SendAsync(HttpMethod.Get, $"/api/shopify-connections/{connectionId}/check");
        if (resp.IsSuccessStatusCode)
            return (await resp.Content.ReadFromJsonAsync<ShopifyConnectionCheckDto>(), null);
        return (null, await ReadErrorAsync(resp));
    }

    /// <summary>Acciones del modulo Shopify, instrucciones para la IA y formato de la entrada para las permitidas.</summary>
    public async Task<ShopifyModuleSpecDto?> GetShopifyModuleSpecAsync(IEnumerable<string> allowed)
    {
        var resp = await SendAsync(HttpMethod.Get, $"/api/shopify-module/spec?acciones={Uri.EscapeDataString(string.Join(",", allowed))}");
        return resp.IsSuccessStatusCode ? await resp.Content.ReadFromJsonAsync<ShopifyModuleSpecDto>() : null;
    }

    // ── Amazon Seller (SP-API) ──

    public async Task<(List<AmazonMarketplaceParticipationDto>? Marketplaces, string? Error)> GetAmazonMarketplacesAsync(
        Guid apiKeyId, string region, bool sandbox)
    {
        var resp = await SendAsync(HttpMethod.Get,
            $"/api/amazon-seller/marketplaces?apiKeyId={apiKeyId}&region={Uri.EscapeDataString(region)}&sandbox={(sandbox ? "true" : "false")}");
        if (resp.IsSuccessStatusCode)
            return (await resp.Content.ReadFromJsonAsync<List<AmazonMarketplaceParticipationDto>>(), null);
        return (null, await ReadErrorAsync(resp));
    }

    // ── Tipo de pipeline y trigger ──

    public async Task<List<TriggerTypeResponse>> GetTriggerTypesAsync()
    {
        var resp = await SendAsync(HttpMethod.Get, "/api/trigger-types");
        if (!resp.IsSuccessStatusCode) return [];
        return await resp.Content.ReadFromJsonAsync<List<TriggerTypeResponse>>() ?? [];
    }

    public async Task<ProjectTriggerResponse?> GetProjectTriggerAsync(Guid projectId)
    {
        var resp = await SendAsync(HttpMethod.Get, $"/api/projects/{projectId}/trigger");
        if (!resp.IsSuccessStatusCode) return null;
        return await resp.Content.ReadFromJsonAsync<ProjectTriggerResponse>();
    }

    public async Task<(ProjectTriggerResponse? Trigger, string? Error)> UpdateProjectTriggerAsync(
        Guid projectId, UpdateProjectTriggerRequest req)
    {
        var resp = await SendAsync(HttpMethod.Put, $"/api/projects/{projectId}/trigger", req);
        if (resp.IsSuccessStatusCode)
            return (await resp.Content.ReadFromJsonAsync<ProjectTriggerResponse>(), null);
        return (null, await ReadErrorAsync(resp));
    }

    public async Task<ProjectTriggerResponse?> CheckTriggerNowAsync(Guid projectId)
    {
        var resp = await SendAsync(HttpMethod.Post, $"/api/projects/{projectId}/trigger/check-now");
        if (!resp.IsSuccessStatusCode) return null;
        return await resp.Content.ReadFromJsonAsync<ProjectTriggerResponse>();
    }

    public async Task<(DriveFolderListResponse? List, string? Error)> GetDriveFoldersAsync(Guid apiKeyId, string? parentId)
    {
        var url = $"/api/google-drive/folders?apiKeyId={apiKeyId}" +
                  (string.IsNullOrEmpty(parentId) ? "" : $"&parentId={Uri.EscapeDataString(parentId)}");
        var resp = await SendAsync(HttpMethod.Get, url);
        if (resp.IsSuccessStatusCode)
            return (await resp.Content.ReadFromJsonAsync<DriveFolderListResponse>(), null);
        return (null, await ReadErrorAsync(resp));
    }

    public async Task<(DriveFolderCheckResponse? Folder, string? Error)> CheckDriveFolderAsync(DriveFolderCheckRequest req)
    {
        var resp = await SendAsync(HttpMethod.Post, "/api/google-drive/check-folder", req);
        if (resp.IsSuccessStatusCode)
            return (await resp.Content.ReadFromJsonAsync<DriveFolderCheckResponse>(), null);
        return (null, await ReadErrorAsync(resp));
    }

    // ── Schedule ──

    public async Task<ScheduleResponse?> GetScheduleAsync(Guid projectId)
    {
        var resp = await SendAsync(HttpMethod.Get, $"/api/projects/{projectId}/schedule");
        if (!resp.IsSuccessStatusCode) return null;
        return await resp.Content.ReadFromJsonAsync<ScheduleResponse>();
    }

    public async Task<UpcomingRunsResponse?> GetUpcomingRunsAsync(Guid projectId, int count = 10)
    {
        var resp = await SendAsync(HttpMethod.Get, $"/api/projects/{projectId}/schedule/upcoming?count={count}");
        if (!resp.IsSuccessStatusCode) return null;
        return await resp.Content.ReadFromJsonAsync<UpcomingRunsResponse>();
    }

    public async Task<(bool Ok, ScheduleResponse? Result, string? Error)> CreateScheduleAsync(Guid projectId, CreateScheduleRequest req)
    {
        var resp = await SendAsync(HttpMethod.Post, $"/api/projects/{projectId}/schedule", req);
        if (!resp.IsSuccessStatusCode)
            return (false, null, await ReadErrorAsync(resp));
        var result = await resp.Content.ReadFromJsonAsync<ScheduleResponse>();
        return (true, result, null);
    }

    public async Task<(bool Ok, ScheduleResponse? Result, string? Error)> UpdateScheduleAsync(Guid projectId, UpdateScheduleRequest req)
    {
        var resp = await SendAsync(HttpMethod.Put, $"/api/projects/{projectId}/schedule", req);
        if (!resp.IsSuccessStatusCode)
            return (false, null, await ReadErrorAsync(resp));
        var result = await resp.Content.ReadFromJsonAsync<ScheduleResponse>();
        return (true, result, null);
    }

    public async Task<(bool Ok, string? Error)> DeleteScheduleAsync(Guid projectId)
    {
        var resp = await SendAsync(HttpMethod.Delete, $"/api/projects/{projectId}/schedule");
        if (resp.IsSuccessStatusCode) return (true, null);
        return (false, await ReadErrorAsync(resp));
    }

    // ── Prompt Builder ──

    public async Task<List<PromptBuilderModelOption>> GetPromptBuilderModelsAsync()
    {
        var resp = await SendAsync(HttpMethod.Get, "/api/prompt-builder/models");
        if (!resp.IsSuccessStatusCode) return new();
        return await resp.Content.ReadFromJsonAsync<List<PromptBuilderModelOption>>() ?? new();
    }

    public async Task<(bool Ok, List<string>? Questions, string? Error)> GeneratePromptBuilderQuestionsAsync(
        PromptBuilderQuestionsRequest req)
    {
        var resp = await SendAsync(HttpMethod.Post, "/api/prompt-builder/questions", req);
        if (!resp.IsSuccessStatusCode)
            return (false, null, await ReadErrorAsync(resp));
        var result = await resp.Content.ReadFromJsonAsync<PromptBuilderQuestionsResponse>();
        return (true, result?.Questions ?? new(), null);
    }

    public async Task<(bool Ok, string? Prompt, string? Error)> ComposePromptBuilderAsync(
        PromptBuilderComposeRequest req)
    {
        var resp = await SendAsync(HttpMethod.Post, "/api/prompt-builder/compose", req);
        if (!resp.IsSuccessStatusCode)
            return (false, null, await ReadErrorAsync(resp));
        var result = await resp.Content.ReadFromJsonAsync<PromptBuilderComposeResponse>();
        return (true, result?.Prompt, null);
    }

    public async Task<(bool Ok, string? Prompt, List<string> Warnings, string? Error)> AddPromptBuilderAsync(
        PromptBuilderAddRequest req)
    {
        var resp = await SendAsync(HttpMethod.Post, "/api/prompt-builder/add", req);
        if (!resp.IsSuccessStatusCode)
            return (false, null, new(), await ReadErrorAsync(resp));
        var result = await resp.Content.ReadFromJsonAsync<PromptBuilderAddResponse>();
        return (true, result?.Prompt, result?.Warnings ?? new(), null);
    }

    // ── Historial de versiones de prompts ──

    public async Task<List<PromptVersionResponse>> GetPromptHistoryAsync(Guid moduleId, string? field = null)
    {
        var url = $"/api/modules/{moduleId}/prompt-history";
        if (!string.IsNullOrWhiteSpace(field))
            url += $"?field={Uri.EscapeDataString(field)}";
        var resp = await SendAsync(HttpMethod.Get, url);
        if (!resp.IsSuccessStatusCode) return new();
        return await resp.Content.ReadFromJsonAsync<List<PromptVersionResponse>>() ?? new();
    }

    // ── Planned Prompts ──

    public async Task<List<PlannerModelOption>> GetPlannerModelsAsync()
    {
        var resp = await SendAsync(HttpMethod.Get, "/api/planner/models");
        if (!resp.IsSuccessStatusCode) return new();
        return await resp.Content.ReadFromJsonAsync<List<PlannerModelOption>>() ?? new();
    }

    // ── Motor de tematicas ──

    /// <summary>Motor asignado al pipeline, o null si no tiene.</summary>
    public async Task<ThemeEngineResponse?> GetThemeEngineAsync(Guid projectId)
    {
        var resp = await SendAsync(HttpMethod.Get, $"/api/projects/{projectId}/theme-engine");
        resp.EnsureSuccessStatusCode();
        // Sin motor el servidor responde 200 con el cuerpo vacio o "null".
        var body = await resp.Content.ReadAsStringAsync();
        return string.IsNullOrWhiteSpace(body)
            ? null
            : System.Text.Json.JsonSerializer.Deserialize<ThemeEngineResponse>(body, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
    }

    public async Task<ThemeEnginePreviewResponse?> GetThemeEnginePreviewAsync(Guid projectId, int count, string? brief)
    {
        var resp = await SendAsync(HttpMethod.Get,
            $"/api/projects/{projectId}/theme-engine/preview?count={count}&brief={Uri.EscapeDataString(brief ?? "")}");
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadFromJsonAsync<ThemeEnginePreviewResponse>();
    }

    public async Task<(bool Ok, ThemeEngineResponse? Result, string? Error)> SaveThemeEngineAsync(
        Guid projectId, SaveThemeEngineRequest req)
    {
        var resp = await SendAsync(HttpMethod.Put, $"/api/projects/{projectId}/theme-engine", req);
        if (!resp.IsSuccessStatusCode) return (false, null, await ReadErrorAsync(resp));
        return (true, await resp.Content.ReadFromJsonAsync<ThemeEngineResponse>(), null);
    }

    public async Task<(bool Ok, string? Error)> DeleteThemeEngineAsync(Guid projectId)
    {
        var resp = await SendAsync(HttpMethod.Delete, $"/api/projects/{projectId}/theme-engine");
        return resp.IsSuccessStatusCode ? (true, null) : (false, await ReadErrorAsync(resp));
    }

    /// <summary>Lanza una peticion al motor; el resultado se consulta con GetThemeEngineAsync.</summary>
    public async Task<(bool Ok, string? Error)> RunThemeEngineAsync(Guid projectId)
    {
        var resp = await SendAsync(HttpMethod.Post, $"/api/projects/{projectId}/theme-engine/run");
        return resp.IsSuccessStatusCode ? (true, null) : (false, await ReadErrorAsync(resp));
    }

    public async Task<List<PlannedPromptResponse>> GetPlannedPromptsAsync(Guid projectId)
    {
        var resp = await SendAsync(HttpMethod.Get, $"/api/projects/{projectId}/planned-prompts");
        if (!resp.IsSuccessStatusCode) return new();
        return await resp.Content.ReadFromJsonAsync<List<PlannedPromptResponse>>() ?? new();
    }

    public async Task<(bool Ok, List<PlannedPromptResponse>? Result, string? Error)> GeneratePlannedPromptsAsync(
        Guid projectId, GeneratePlannedPromptsRequest req)
    {
        var resp = await SendAsync(HttpMethod.Post, $"/api/projects/{projectId}/planned-prompts/generate", req);
        if (!resp.IsSuccessStatusCode)
            return (false, null, await ReadErrorAsync(resp));
        var result = await resp.Content.ReadFromJsonAsync<List<PlannedPromptResponse>>();
        return (true, result, null);
    }

    /// <summary>Pide a la IA el borrador de UNA ejecucion (prompt + variables) sin
    /// guardarlo: lo rellena en el formulario para que el usuario lo revise.</summary>
    public async Task<(bool Ok, PlannedPromptDraftResponse? Result, string? Error)> DraftPlannedPromptAsync(
        Guid projectId, DraftPlannedPromptRequest req)
    {
        var resp = await SendAsync(HttpMethod.Post, $"/api/projects/{projectId}/planned-prompts/draft", req);
        if (!resp.IsSuccessStatusCode)
            return (false, null, await ReadErrorAsync(resp));
        var result = await resp.Content.ReadFromJsonAsync<PlannedPromptDraftResponse>();
        return (true, result, null);
    }

    public async Task<(bool Ok, PlannedPromptResponse? Result, string? Error)> CreatePlannedPromptAsync(
        Guid projectId, string content, Dictionary<string, string>? variables = null, string? topic = null)
    {
        var resp = await SendAsync(HttpMethod.Post, $"/api/projects/{projectId}/planned-prompts",
            new CreatePlannedPromptRequest(content, variables, topic));
        if (!resp.IsSuccessStatusCode)
            return (false, null, await ReadErrorAsync(resp));
        var result = await resp.Content.ReadFromJsonAsync<PlannedPromptResponse>();
        return (true, result, null);
    }

    public async Task<(bool Ok, PlannedPromptResponse? Result, string? Error)> UpdatePlannedPromptAsync(
        Guid projectId, Guid promptId, string content, Dictionary<string, string>? variables = null,
        string? topic = null)
    {
        var resp = await SendAsync(HttpMethod.Put, $"/api/projects/{projectId}/planned-prompts/{promptId}",
            new UpdatePlannedPromptRequest(content, variables, topic));
        if (!resp.IsSuccessStatusCode)
            return (false, null, await ReadErrorAsync(resp));
        var result = await resp.Content.ReadFromJsonAsync<PlannedPromptResponse>();
        return (true, result, null);
    }

    public async Task<(bool Ok, string? Error)> DeletePlannedPromptAsync(Guid projectId, Guid promptId)
    {
        var resp = await SendAsync(HttpMethod.Delete, $"/api/projects/{projectId}/planned-prompts/{promptId}");
        if (resp.IsSuccessStatusCode) return (true, null);
        return (false, await ReadErrorAsync(resp));
    }

    public async Task<(bool Ok, List<PlannedPromptResponse>? Result, string? Error)> ReorderPlannedPromptsAsync(
        Guid projectId, List<Guid> orderedIds)
    {
        var resp = await SendAsync(HttpMethod.Post, $"/api/projects/{projectId}/planned-prompts/reorder",
            new ReorderPlannedPromptsRequest(orderedIds));
        if (!resp.IsSuccessStatusCode)
            return (false, null, await ReadErrorAsync(resp));
        var result = await resp.Content.ReadFromJsonAsync<List<PlannedPromptResponse>>();
        return (true, result, null);
    }

    public async Task<(bool Ok, PlannedPromptResponse? Result, string? Error)> ExecutePlannedPromptAsync(
        Guid projectId, Guid promptId)
    {
        var resp = await SendAsync(HttpMethod.Post, $"/api/projects/{projectId}/planned-prompts/{promptId}/execute");
        if (!resp.IsSuccessStatusCode)
            return (false, null, await ReadErrorAsync(resp));
        var result = await resp.Content.ReadFromJsonAsync<PlannedPromptResponse>();
        return (true, result, null);
    }

    private static async Task<string?> ReadErrorAsync(HttpResponseMessage resp)
    {
        try
        {
            var body = await resp.Content.ReadFromJsonAsync<ErrorBody>();
            if (body?.Error is not null) return body.Error;
        }
        catch
        {
            try { return await resp.Content.ReadAsStringAsync(); }
            catch { }
        }
        return resp.ReasonPhrase;
    }

    private record ErrorBody(string? Error);
}
