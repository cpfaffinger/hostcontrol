using System.Security.Cryptography;
using HostControl.Hub.Data;
using HostControl.Protocol;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace HostControl.Hub.Services;

public interface IHubSigningKey
{
    Task<(ECDsa Key, string KeyId)> ActiveAsync(CancellationToken ct = default);
}

/// <summary>Holds the hub's signing key. It is created on first use and stored encrypted in the database.</summary>
public sealed class HubKeyService(IServiceScopeFactory scopes, IDataProtectionProvider dp) : IHubSigningKey
{
    private readonly IDataProtector _protector = dp.CreateProtector("HostControl.HubKey.v1");
    private readonly SemaphoreSlim _lock = new(1, 1);
    private (ECDsa Key, string KeyId)? _active;
    private IReadOnlyList<string>? _publicKeys;

    public async Task<(ECDsa Key, string KeyId)> ActiveAsync(CancellationToken ct = default)
    {
        if (_active is { } cached) return cached;
        await LoadAsync(ct);
        return _active!.Value;
    }

    /// <summary>All public keys an agent should trust (the active one first).</summary>
    public async Task<IReadOnlyList<string>> PublicKeysAsync(CancellationToken ct = default)
    {
        if (_publicKeys is { } cached) return cached;
        await LoadAsync(ct);
        return _publicKeys!;
    }

    private async Task LoadAsync(CancellationToken ct)
    {
        await _lock.WaitAsync(ct);
        try
        {
            if (_active is not null) return;
            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<HubDbContext>();
            var keys = await db.HubKeys.OrderByDescending(k => k.Active).ThenByDescending(k => k.CreatedAt).ToListAsync(ct);
            if (!keys.Any(k => k.Active))
            {
                using var fresh = Signing.CreateKey();
                var entity = new HubKey
                {
                    PublicKeyPem = Signing.ExportPublicPem(fresh),
                    ProtectedPrivateKey = _protector.Protect(Signing.ExportPrivatePem(fresh)),
                    Active = true,
                };
                db.HubKeys.Add(entity);
                await db.SaveChangesAsync(ct);
                keys.Insert(0, entity);
            }
            var active = keys.First(k => k.Active);
            var key = Signing.ImportPem(_protector.Unprotect(active.ProtectedPrivateKey));
            _active = (key, Signing.KeyId(key));
            _publicKeys = keys.Select(k => k.PublicKeyPem).ToList();
        }
        finally
        {
            _lock.Release();
        }
    }
}
