using Microsoft.AspNetCore.Identity;
using Server.Models;
using Server.Services;
using Server.Services.ProviderAccounts;

namespace Server.Endpoints
{
    /// <summary>Saldo y estado de las cuentas de los proveedores (docs/SALDO_PROVEEDORES.md).</summary>
    public static class ProviderAccountEndpoints
    {
        public static void Map(WebApplication app)
        {
            var g = app.MapGroup("/api/provider-accounts").RequireAuthorization();

            // Solo lee lo guardado: el cliente lo consulta a menudo.
            g.MapGet("", async (HttpContext ctx, UserManager<ApplicationUser> um, ITenantDbContextFactory f, CancellationToken ct) =>
            {
                var tenant = await AgentEndpoints.TenantAsync(ctx, um);
                if (tenant is null) return Results.Unauthorized();
                await using var db = f.Create(tenant);
                return Results.Ok(await ProviderAccountService.ListAsync(db, ct));
            });

            // Pregunta ahora a los proveedores.
            g.MapPost("/check", async (HttpContext ctx, UserManager<ApplicationUser> um, ITenantDbContextFactory f,
                ProviderAccountService accounts, CancellationToken ct) =>
            {
                var tenant = await AgentEndpoints.TenantAsync(ctx, um);
                if (tenant is null) return Results.Unauthorized();
                await accounts.CheckAsync(tenant, onlyDue: false, ct);
                await using var db = f.Create(tenant);
                return Results.Ok(await ProviderAccountService.ListAsync(db, ct));
            });
        }
    }
}
