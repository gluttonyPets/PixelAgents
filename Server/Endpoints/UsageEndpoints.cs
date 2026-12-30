using Microsoft.AspNetCore.Identity;
using Server.Models;
using Server.Services;
using Server.Services.Usage;

namespace Server.Endpoints
{
    /// <summary>Uso y coste de los proveedores de IA (docs/USO_Y_COSTES.md).</summary>
    public static class UsageEndpoints
    {
        public static void Map(WebApplication app) =>
            app.MapGet("/api/usage", async (HttpContext ctx, UserManager<ApplicationUser> um, ITenantDbContextFactory f,
                CancellationToken ct, int days = 30, int offset = 0, string? provider = null) =>
            {
                var tenant = await AgentEndpoints.TenantAsync(ctx, um);
                if (tenant is null) return Results.Unauthorized();
                await using var db = f.Create(tenant);
                return Results.Ok(await UsageReportService.BuildAsync(db, days, offset, provider, DateTime.UtcNow, ct));
            }).RequireAuthorization();
    }
}
