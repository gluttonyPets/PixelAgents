using Client.Models;

namespace Client.Services;

/// <summary>Estado de las cuentas de los proveedores, compartido por el aviso global y Configuracion.</summary>
public class ProviderAccountsState
{
    private readonly ApiClient _api;

    public ProviderAccountsState(ApiClient api) => _api = api;

    public List<ProviderAccountResponse> Accounts { get; private set; } = [];
    public bool Checking { get; private set; }

    /// <summary>La ultima comprobacion pedida a mano no ha llegado a hacerse.</summary>
    public bool CheckFailed { get; private set; }

    public event Action? OnChange;

    public ProviderAccountResponse? Find(Guid sourceId) => Accounts.FirstOrDefault(a => a.SourceId == sourceId);

    public async Task LoadAsync()
    {
        try
        {
            // Si falla se conserva lo ultimo: un corte de red no debe quitar un aviso.
            if (await _api.GetProviderAccountsAsync() is { } accounts) Accounts = accounts;
        }
        catch { }
        OnChange?.Invoke();
    }

    public async Task CheckAsync()
    {
        if (Checking) return;
        Checking = true;
        CheckFailed = false;
        OnChange?.Invoke();
        try
        {
            var accounts = await _api.CheckProviderAccountsAsync();
            if (accounts is not null) Accounts = accounts;
            else CheckFailed = true;
        }
        catch { CheckFailed = true; }
        Checking = false;
        OnChange?.Invoke();
    }

    public void Clear()
    {
        Accounts = [];
        OnChange?.Invoke();
    }
}
