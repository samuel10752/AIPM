using AIPM.Core.Contracts;
using AIPM.Core.Entities;

namespace AIPM.Core.Routing;

/// <summary>
/// Lembra que um provedor conhece um modelo pedido por outro nome.
///
/// Um provedor de teste responde **404 em 31 s** quando recebe <c>claude-opus-5-6</c> — e
/// <c>200 em 16 s</c> quando recebe <c>claude-sonnet-5.5</c>, que é o nome dele para o
/// mesmo modelo. Sem memória, toda requisição do VS Code pagava os 31 s do 404 antes de
/// o gateway trocar o nome. Com memória, a troca acontece já na primeira tentativa.
/// </summary>
public interface IModelAliasStore
{
    /// <summary>Nome que o provedor usa, se já foi descoberto antes.</summary>
    Task<string?> GetAsync(Guid providerId, string? requestedModel);

    /// <summary>Guarda que <paramref name="requestedModel"/> atende por <paramref name="providerModel"/>.</summary>
    Task RememberAsync(Guid providerId, string? requestedModel, string providerModel);
}

/// <summary>Aliases guardados nas configurações: <c>modelAlias:&lt;provedor&gt;:&lt;modelo&gt;</c>.</summary>
public sealed class SettingsModelAliasStore : IModelAliasStore
{
    private readonly ISettingsStore _settings;

    public SettingsModelAliasStore(ISettingsStore settings) => _settings = settings;

    public static string Key(Guid providerId, string requestedModel)
        => $"modelAlias:{providerId:N}:{requestedModel.Trim().ToLowerInvariant()}";

    public async Task<string?> GetAsync(Guid providerId, string? requestedModel)
    {
        if (string.IsNullOrWhiteSpace(requestedModel)) return null;
        var value = await _settings.GetAsync(Key(providerId, requestedModel));
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }

    public Task RememberAsync(Guid providerId, string? requestedModel, string providerModel)
    {
        if (string.IsNullOrWhiteSpace(requestedModel)) return Task.CompletedTask;
        return _settings.SetAsync(Key(providerId, requestedModel), providerModel);
    }
}
