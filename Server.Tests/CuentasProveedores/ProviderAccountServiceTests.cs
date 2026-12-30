using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Server.Data;
using Server.Models;
using Server.Services;
using Server.Services.ProviderAccounts;
using Xunit;

namespace Server.Tests.CuentasProveedores;

public class ProviderAccountServiceTests : ITenantDbContextFactory
{
    private const string NoCredit = "OpenAI 429: insufficient_quota";

    private readonly string _dbName = Guid.NewGuid().ToString();
    private readonly FakeHttp _http = new(HttpStatusCode.OK, "{}");
    private readonly ProviderAccountService _service;
    private readonly Guid _keyId = Guid.NewGuid();

    public ProviderAccountServiceTests()
    {
        _service = new(this, new ProviderAccountChecker(_http), NullLogger<ProviderAccountService>.Instance);
        using var db = Create("t");
        db.ApiKeys.Add(new ApiKey { Id = _keyId, Name = "Principal", ProviderType = "OpenAI", EncryptedKey = "k" });
        db.ApiKeys.Add(new ApiKey { Id = Guid.NewGuid(), Name = "Drive", ProviderType = "GoogleDrive", EncryptedKey = "{}" });
        db.SaveChanges();
    }

    public UserDbContext Create(string dbName) =>
        new(new DbContextOptionsBuilder<UserDbContext>().UseInMemoryDatabase(_dbName).Options);

    private async Task<ProviderAccountResponse> AccountAsync()
    {
        await using var db = Create("t");
        return Assert.Single(await ProviderAccountService.ListAsync(db));
    }

    [Fact]
    public async Task UnPasoSinSaldo_LevantaElAviso_YAlRecargarSeQuita()
    {
        await _service.ReportFailureAsync("t", _keyId, "OpenAI", NoCredit);
        var account = await AccountAsync();
        Assert.True(account.IsAlert);
        Assert.Equal(ProviderAccountState.Depleted, account.State);

        await _service.CheckAsync("t", onlyDue: false);
        Assert.False((await AccountAsync()).IsAlert);
    }

    [Fact]
    public async Task UnErrorDeLaPeticion_NoAvisa()
    {
        await _service.ReportFailureAsync("t", _keyId, "OpenAI", "OpenAI 400: invalid image size");
        Assert.Null((await AccountAsync()).State);
    }

    [Fact]
    public async Task SiElProveedorNoResponde_ElAvisoSeMantiene()
    {
        await _service.ReportFailureAsync("t", _keyId, "OpenAI", NoCredit);
        _http.Status = HttpStatusCode.ServiceUnavailable;
        await _service.CheckAsync("t", onlyDue: false);
        Assert.True((await AccountAsync()).IsAlert);
    }

    [Fact]
    public async Task RecienComprobada_NoSeVuelveAPreguntar()
    {
        await _service.CheckAsync("t", onlyDue: true);
        await _service.CheckAsync("t", onlyDue: true);
        Assert.Equal(1, _http.Calls);
    }

    [Fact]
    public async Task ConexionesConElMismoToken_SePreguntanUnaVez()
    {
        await using (var db = Create("t"))
        {
            foreach (var platform in new[] { "tiktok", "threads" })
                db.SocialConnections.Add(new SocialConnection
                {
                    Id = Guid.NewGuid(), Name = platform, Platform = platform, ApiKey = "buffer", ChannelId = platform,
                });
            await db.SaveChangesAsync();
        }

        await _service.CheckAsync("t", onlyDue: false);

        Assert.Equal(2, _http.Calls); // OpenAI + Buffer
        await using var check = Create("t");
        Assert.All(await ProviderAccountService.ListAsync(check), a => Assert.Equal("ok", a.State));
    }

    [Fact]
    public async Task AlBorrarLaClave_SeBorraSuEstado()
    {
        await _service.ReportFailureAsync("t", _keyId, "OpenAI", NoCredit);
        await using (var db = Create("t"))
        {
            db.ApiKeys.Remove(await db.ApiKeys.SingleAsync(k => k.Id == _keyId));
            await db.SaveChangesAsync();
        }

        await _service.CheckAsync("t", onlyDue: true);

        await using var after = Create("t");
        Assert.Empty(after.ProviderAccountStatuses);
    }
}
