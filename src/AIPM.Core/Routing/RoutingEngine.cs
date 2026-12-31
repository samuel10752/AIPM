using AIPM.Core.Contracts;
using AIPM.Core.Entities;

namespace AIPM.Core.Routing;

/// <summary>
/// Ordena provedores pela estratégia da regra ativa:
/// Prioridade (menor número primeiro), Latência (menor média), Disponibilidade
/// (health check OK) ou Modelo (suporta o modelo solicitado).
/// </summary>
public sealed class RoutingEngine : IRoutingEngine
{
    private readonly IProviderRepository _providers;
    private readonly IHealthTracker _health;
    private readonly ISettingsStore? _settings;

    public RoutingEngine(IProviderRepository providers, IHealthTracker health, ISettingsStore? settings = null)
    {
        _providers = providers;
        _health = health;
        _settings = settings;
    }

    public async Task<IReadOnlyList<Provider>> OrderProvidersAsync(
        RoutingRule rule, string? requestedModel = null, CancellationToken ct = default, ClientInfo? client = null)
    {
        var all = (await _providers.GetAllAsync()).Where(p => p.IsEnabled).ToList();
        if (all.Count == 0) return all;

        // Provedor vinculado à origem (VS Code, Claude Desktop, terminal) vence o modo
        // e a estratégia: quem pediu já disse para onde aquele programa deve ir.
        var bound = await ResolveOriginBindingAsync(client, all);
        if (bound is not null)
        {
            // O vínculo decide quem atende, não que os outros deixam de existir: com a
            // troca automática ligada, o programa vinculado também tem reserva.
            if (!await AutoFailoverEnabledAsync()) return new[] { bound };
            var alternatives = all.Where(p => p.Id != bound.Id).OrderBy(p => p.Priority).ToList();
            var chain = new List<Provider> { bound };
            chain.AddRange(alternatives);
            return chain;
        }

        // Modo manual: o provedor ativo primeiro. Com a troca automática ligada, os
        // outros vêm atrás como reserva — é o que faz a sessão continuar de pé quando
        // o provedor cai ou estoura o limite.
        if (rule.Mode == RoutingMode.Manual)
        {
            var manual = rule.PrimaryProviderId.HasValue
                ? all.FirstOrDefault(p => p.Id == rule.PrimaryProviderId.Value)
                : all.OrderBy(p => p.Priority).FirstOrDefault();
            if (manual is null) return Array.Empty<Provider>();

            if (!await AutoFailoverEnabledAsync()) return new[] { manual };

            var reserves = all.Where(p => p.Id != manual.Id).ToList();
            var reserveHealth = new Dictionary<Guid, ProviderHealth>();
            foreach (var p in reserves) reserveHealth[p.Id] = await _health.GetAsync(p.Id);

            bool InCooldown(Provider p)
            {
                var h = reserveHealth[p.Id];
                return (h.CooldownUntil.HasValue && DateTimeOffset.UtcNow < h.CooldownUntil.Value)
                    || (h.CircuitState == CircuitState.Open && h.CircuitOpenedAt.HasValue
                        && DateTimeOffset.UtcNow < h.CircuitOpenedAt.Value.AddSeconds(rule.CircuitBreakerResetSeconds));
            }

            var orderedReserves = reserves
                .OrderBy(InCooldown)
                .ThenBy(p => p.Priority)
                .ToList();
            var result = new List<Provider> { manual };
            result.AddRange(orderedReserves);
            return result;
        }

        // Filtra por modelo quando a estratégia é Modelo e há modelo solicitado.
        if (rule.Strategy == RoutingStrategy.Model && !string.IsNullOrWhiteSpace(requestedModel))
        {
            var withModel = new List<Provider>();
            foreach (var p in all)
            {
                var models = await _providers.GetModelsAsync(p.Id);
                if (models.Any(m => m.IsEnabled && string.Equals(m.ModelId, requestedModel, StringComparison.OrdinalIgnoreCase)))
                    withModel.Add(p);
            }
            if (withModel.Count > 0) all = withModel;
        }

        // Provedores em cooldown ou com circuito aberto vão para o fim.
        var healthById = new Dictionary<Guid, ProviderHealth>();
        foreach (var p in all)
            healthById[p.Id] = await _health.GetAsync(p.Id);

        bool IsCooling(Provider p)
        {
            var h = healthById[p.Id];
            return (h.CooldownUntil.HasValue && DateTimeOffset.UtcNow < h.CooldownUntil.Value)
                || (h.CircuitState == CircuitState.Open && h.CircuitOpenedAt.HasValue
                    && DateTimeOffset.UtcNow < h.CircuitOpenedAt.Value.AddSeconds(rule.CircuitBreakerResetSeconds));
        }

        return rule.Strategy switch
        {
            RoutingStrategy.Latency => all
                .OrderBy(IsCooling)
                .ThenBy(p => healthById[p.Id].AverageLatencyMs ?? double.MaxValue)
                .ThenBy(p => p.Priority)
                .ToList(),
            RoutingStrategy.Availability => all
                .OrderBy(IsCooling)
                .ThenBy(p => healthById[p.Id].IsAvailable ? 0 : 1)
                .ThenBy(p => p.Priority)
                .ToList(),
            _ => all
                .OrderBy(IsCooling)
                .ThenBy(p => p.Priority)
                .ToList(),
        };
    }

    /// <summary>
    /// Troca automática quando o provedor ativo falha ou chega no limite. Vem ligada
    /// por padrão; a chave existe para quem quiser o modo manual "puro".
    /// </summary>
    private async Task<bool> AutoFailoverEnabledAsync()
    {
        if (_settings is null) return true;
        var value = await _settings.GetAsync("routing:autoFailover");
        return string.IsNullOrWhiteSpace(value) || !bool.TryParse(value, out var parsed) || parsed;
    }

    /// <summary>
    /// Provedor vinculado à origem da requisição, se houver. Um vínculo para "Outros"
    /// vale como padrão dos programas não identificados.
    /// </summary>
    private async Task<Provider?> ResolveOriginBindingAsync(ClientInfo? client, IReadOnlyList<Provider> all)
    {
        if (_settings is null) return null;

        var origin = ClientOrigin.Of(client);
        var bound = await FindBindingAsync(origin);
        if (bound is null && origin != ClientOrigin.Other)
            bound = await FindBindingAsync(ClientOrigin.Other);
        return bound;

        async Task<Provider?> FindBindingAsync(string key)
        {
            var value = await _settings.GetAsync(ClientOrigin.SettingKey(key));
            if (!Guid.TryParse(value, out var id)) return null;
            // Provedor desabilitado ou apagado: o vínculo é ignorado e vale a regra geral.
            return all.FirstOrDefault(p => p.Id == id);
        }
    }

    public async Task<Provider?> GetManualProviderAsync(CancellationToken ct = default)
    {
        var all = (await _providers.GetAllAsync()).Where(p => p.IsEnabled).ToList();
        return all.OrderBy(p => p.Priority).FirstOrDefault();
    }
}
