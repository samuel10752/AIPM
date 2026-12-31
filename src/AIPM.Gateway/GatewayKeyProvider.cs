using System.Security.Cryptography;
using AIPM.Core.Contracts;

namespace AIPM.Gateway;

/// <summary>
/// Chave local do gateway (ANTHROPIC_AUTH_TOKEN do Claude Code). Gerada na
/// primeira inicialização e persistida em app_settings; nunca vai para logs.
/// </summary>
public sealed class GatewayKeyProvider
{
    public const string SettingKey = "gateway:localKey";
    private readonly ISettingsStore _settings;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string? _cached;

    public GatewayKeyProvider(ISettingsStore settings) => _settings = settings;

    public async Task<string> GetOrCreateAsync(CancellationToken ct = default)
    {
        if (_cached is not null) return _cached;
        await _gate.WaitAsync(ct);
        try
        {
            if (_cached is not null) return _cached;
            var existing = await _settings.GetAsync(SettingKey);
            if (!string.IsNullOrWhiteSpace(existing))
            {
                _cached = existing;
                return _cached;
            }
            var key = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
                .TrimEnd('=').Replace('+', '-').Replace('/', '_');
            await _settings.SetAsync(SettingKey, key);
            _cached = key;
            return key;
        }
        finally
        {
            _gate.Release();
        }
    }
}
