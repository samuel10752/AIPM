using System.Net.Http;
using AIPM.Core.Contracts;
using AIPM.Core.Entities;
using AIPM.Core.Failover;
using AIPM.Core.Routing;
using AIPM.UnitTests.Fakes;
using Xunit;

namespace AIPM.UnitTests;

public sealed class FailoverEngineTests
{
    private static Provider MakeProvider(string name, int priority = 100, int maxRetries = 2, int cooldown = 60) =>
        new()
        {
            Name = name,
            BaseUrl = "https://example.test",
            Protocol = ProviderProtocol.OpenAiResponses,
            Priority = priority,
            MaxRetries = maxRetries,
            CooldownSeconds = cooldown,
            PrimaryModel = "model-x",
        };

    private static (FailoverEngine engine, InMemoryHealthTracker health, InMemoryLogRepository logs) Setup()
    {
        var health = new InMemoryHealthTracker();
        var logs = new InMemoryLogRepository();
        var engine = new FailoverEngine(health, logs, (d, _) => Task.CompletedTask);
        return (engine, health, logs);
    }

    private static RoutingRule Rule(int maxAttempts = 3) => new() { MaxAttempts = maxAttempts };

    private static ProviderResponse Ok() => new(200, "ok", new Dictionary<string, string>(), 10, 5);

    private static ProviderResponse RateLimited(int retryAfterSeconds) => new(
        429, "limite", new Dictionary<string, string> { ["Retry-After"] = retryAfterSeconds.ToString() }, null, null);

    [Fact]
    public async Task Limite_no_primeiro_provedor_troca_na_hora_sem_esperar_retry_after()
    {
        // "Chegou no limite": com reserva na fila, esperar 60 s seria castigar o usuário.
        var delays = new List<TimeSpan>();
        var health = new InMemoryHealthTracker();
        var logs = new InMemoryLogRepository();
        var engine = new FailoverEngine(health, logs, (d, _) => { delays.Add(d); return Task.CompletedTask; });
        var a = MakeProvider("A");
        var b = MakeProvider("B");

        var result = await engine.ExecuteAsync(new[] { a, b }, (p, _) =>
            Task.FromResult(p.Name == "A" ? RateLimited(60) : Ok()), Rule());

        Assert.Equal(200, result.StatusCode);
        Assert.Empty(delays);
        Assert.Contains(logs.Logs, l => l.FallbackReason == "rate-limited" && l.ProviderName == "A");
    }

    [Fact]
    public async Task Limite_no_ultimo_provedor_espera_o_retry_after_com_teto()
    {
        var delays = new List<TimeSpan>();
        var engine = new FailoverEngine(new InMemoryHealthTracker(), new InMemoryLogRepository(),
            (d, _) => { delays.Add(d); return Task.CompletedTask; });
        var a = MakeProvider("A");

        await engine.ExecuteAsync(new[] { a }, (_, _) => Task.FromResult(RateLimited(600)), Rule());

        var waited = Assert.Single(delays);
        Assert.Equal(TimeSpan.FromSeconds(10), waited); // teto: não prende a sessão
    }

    [Fact]
    public async Task Provedor_offline_cai_para_o_proximo()
    {
        var engine = new FailoverEngine(new InMemoryHealthTracker(), new InMemoryLogRepository(),
            (_, _) => Task.CompletedTask);
        var a = MakeProvider("A");
        var b = MakeProvider("B");

        var result = await engine.ExecuteAsync(new[] { a, b }, (p, _) =>
            p.Name == "A"
                ? throw new HttpRequestException("conexão recusada")
                : Task.FromResult(Ok()), Rule());

        Assert.Equal(200, result.StatusCode);
    }

    [Fact]
    public async Task Requisicao_cancelada_pelo_cliente_fica_registrada()
    {
        // Sem essa linha a tentativa sumia do painel: o usuário via a sessão
        // travada e os Logs sem nada de novo.
        var (engine, _, logs) = Setup();
        var a = MakeProvider("A");
        using var cts = new CancellationTokenSource();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await engine.ExecuteAsync(new[] { a }, (_, _) =>
            {
                cts.Cancel();
                throw new OperationCanceledException(cts.Token);
            }, Rule(), cts.Token, "claude-opus-5-5", new ClientInfo("Claude Code", "VS Code · claude.exe")));

        var line = Assert.Single(logs.Logs);
        Assert.Equal(499, line.HttpStatus);
        Assert.Equal("cancelado-pelo-cliente", line.FallbackReason);
        Assert.Equal("Claude Code", line.ClientName);
    }

    [Fact]
    public async Task Primeiro_provedor_ok_nao_chama_os_demais()
    {
        var (engine, _, _) = Setup();
        var a = MakeProvider("A");
        var b = MakeProvider("B");
        var calls = 0;

        var result = await engine.ExecuteAsync(new[] { a, b }, (_, _) =>
        {
            calls++;
            return Task.FromResult(Ok());
        }, Rule());

        Assert.Equal(200, result.StatusCode);
        Assert.Equal(1, calls);
    }

    /// <summary>
    /// O log tem de registrar o modelo que o cliente pediu, não o padrão do
    /// cadastro: com o PrimaryModel o painel dizia "sonnet" enquanto o consumo
    /// do provedor estava todo em Opus.
    /// </summary>
    [Fact]
    public async Task Log_registra_o_modelo_pedido_pelo_cliente()
    {
        var (engine, _, logs) = Setup();
        var a = MakeProvider("A");
        string? sentModel = null;

        await engine.ExecuteAsync(new[] { a }, (_, model) =>
        {
            sentModel = model;
            return Task.FromResult(Ok());
        }, Rule(), default, "claude-opus-5-5");

        Assert.Equal("claude-opus-5-5", sentModel);
        Assert.All(logs.Logs, l => Assert.Equal("claude-opus-5-5", l.Model));
    }

    [Fact]
    public async Task Log_cai_no_PrimaryModel_quando_o_cliente_nao_manda_modelo()
    {
        var (engine, _, logs) = Setup();
        var a = MakeProvider("A");

        await engine.ExecuteAsync(new[] { a }, (_, _) => Task.FromResult(Ok()), Rule());

        Assert.All(logs.Logs, l => Assert.Equal(a.PrimaryModel, l.Model));
    }

    /// <summary>
    /// Trocar a API ativa não pode derrubar a sessão: quando o provedor responde que
    /// o modelo pedido não existe, o gateway repete uma vez com o modelo do cadastro
    /// dele (Beta chama "claude-sonnet-5.5" o que o Claude Code chama de
    /// "claude-opus-5-6").
    /// </summary>
    [Fact]
    public async Task Modelo_desconhecido_repete_com_o_modelo_do_provedor()
    {
        var (engine, _, logs) = Setup();
        var nex = MakeProvider("Provedor Beta");
        nex.PrimaryModel = "claude-sonnet-5.5";
        var sent = new List<string>();

        var response = await engine.ExecuteAsync(new[] { nex }, (_, model) =>
        {
            sent.Add(model);
            return Task.FromResult(sent.Count == 1
                ? new ProviderResponse(404, "model not found", new Dictionary<string, string>(), null, null)
                : Ok());
        }, Rule(), default, "claude-opus-5-6");

        Assert.True(response.IsSuccess);
        Assert.Equal(new[] { "claude-opus-5-6", "claude-sonnet-5.5" }, sent);
        Assert.Contains(logs.Logs, l => l.FallbackReason == "modelo-trocado" && l.Model == "claude-opus-5-6");
        Assert.Contains(logs.Logs, l => l.Success && l.Model == "claude-sonnet-5.5");
    }

    [Fact]
    public async Task Modelo_desconhecido_sem_substituto_nao_repete_e_vai_para_a_reserva()
    {
        var (engine, _, logs) = Setup();
        var semModelo = MakeProvider("Sem cadastro");
        semModelo.PrimaryModel = string.Empty;
        var reserva = MakeProvider("Reserva");
        var calls = 0;

        var response = await engine.ExecuteAsync(new[] { semModelo, reserva }, (provider, _) =>
        {
            calls++;
            return Task.FromResult(provider.Id == semModelo.Id
                ? new ProviderResponse(404, "model not found", new Dictionary<string, string>(), null, null)
                : Ok());
        }, Rule(), default, "claude-opus-5-6");

        Assert.True(response.IsSuccess);
        Assert.Equal(2, calls); // uma no primeiro provedor, uma na reserva
        Assert.Contains(logs.Logs, l => l.FallbackReason == "modelo-indisponivel");
    }

    /// <summary>Modelo inexistente não é provedor fora do ar: o circuit breaker não abre.</summary>
    [Fact]
    public async Task Modelo_desconhecido_nao_conta_como_falha_do_provedor()
    {
        var (engine, health, _) = Setup();
        var semModelo = MakeProvider("Sem cadastro");
        semModelo.PrimaryModel = string.Empty;

        await engine.ExecuteAsync(new[] { semModelo }, (_, _) => Task.FromResult(
            new ProviderResponse(404, "model not found", new Dictionary<string, string>(), null, null)),
            Rule(), default, "claude-opus-5-6");

        Assert.Equal(0, health.Get(semModelo.Id).ConsecutiveFailures);
        Assert.True(health.Get(semModelo.Id).IsAvailable);
    }

    [Fact]
    public void Substituicao_de_modelo_so_quando_muda_alguma_coisa()
    {
        var provider = MakeProvider("Provedor Beta");
        provider.PrimaryModel = "claude-sonnet-5.5";

        Assert.Equal("claude-sonnet-5.5", ModelSubstitution.For(provider, "claude-opus-5-6"));
        Assert.Null(ModelSubstitution.For(provider, "claude-sonnet-5.5"));   // já é o do provedor
        Assert.Null(ModelSubstitution.For(provider, "  CLAUDE-SONNET-5.5  ")); // caixa e espaço não contam
        Assert.Equal("claude-sonnet-5.5", ModelSubstitution.For(provider, null)); // cliente sem modelo

        provider.PrimaryModel = string.Empty;
        Assert.Null(ModelSubstitution.For(provider, "claude-opus-5-6"));
    }

    /// <summary>
    /// Depois de aprendido, o gateway vai direto no nome que o provedor usa. Importa
    /// porque o 404 da Beta leva ~31 s: sem memória, toda mensagem do VS Code pagava
    /// esse atraso antes de acertar.
    /// </summary>
    [Fact]
    public async Task Alias_aprendido_evita_o_404_na_proxima_requisicao()
    {
        var health = new InMemoryHealthTracker();
        var logs = new InMemoryLogRepository();
        var aliases = new InMemoryModelAliasStore();
        var engine = new FailoverEngine(health, logs, (d, _) => Task.CompletedTask, aliases);

        var nex = MakeProvider("Provedor Beta");
        nex.PrimaryModel = "claude-sonnet-5.5";

        // 1ª requisição: 404 com o nome do cliente, 200 com o nome do provedor.
        var sent = new List<string>();
        await engine.ExecuteAsync(new[] { nex }, (_, model) =>
        {
            sent.Add(model);
            return Task.FromResult(model == "claude-sonnet-5.5"
                ? Ok()
                : new ProviderResponse(404, "model not found", new Dictionary<string, string>(), null, null));
        }, Rule(), default, "claude-opus-5-6");

        Assert.Equal(new[] { "claude-opus-5-6", "claude-sonnet-5.5" }, sent);
        Assert.Equal("claude-sonnet-5.5", aliases.Aliases[(nex.Id, "claude-opus-5-6")]);

        // 2ª requisição: já vai direto no nome certo, uma única chamada.
        sent.Clear();
        var response = await engine.ExecuteAsync(new[] { nex }, (_, model) =>
        {
            sent.Add(model);
            return Task.FromResult(Ok());
        }, Rule(), default, "claude-opus-5-6");

        Assert.True(response.IsSuccess);
        Assert.Equal(new[] { "claude-sonnet-5.5" }, sent);
    }

    [Fact]
    public async Task Http429_respeita_cooldown_e_tenta_proximo()
    {
        var (engine, health, _) = Setup();
        var a = MakeProvider("A");
        var b = MakeProvider("B");
        var calls = new List<string>();

        var result = await engine.ExecuteAsync(new[] { a, b }, (p, _) =>
        {
            calls.Add(p.Name);
            return Task.FromResult(p.Name == "A"
                ? new ProviderResponse(429, "rate limited", new Dictionary<string, string> { ["Retry-After"] = "1" }, null, null)
                : Ok());
        }, Rule());

        Assert.Equal(200, result.StatusCode);
        Assert.Equal(new[] { "A", "B" }, calls);
        Assert.True(health.Get(a.Id).CooldownUntil.HasValue);
    }

    [Fact]
    public async Task Http500_retenta_com_backoff_e_depois_faz_fallback()
    {
        var (engine, _, logs) = Setup();
        var a = MakeProvider("A", maxRetries: 1);
        var b = MakeProvider("B");
        var calls = new List<string>();

        var result = await engine.ExecuteAsync(new[] { a, b }, (p, _) =>
        {
            calls.Add(p.Name);
            return Task.FromResult(p.Name == "A"
                ? new ProviderResponse(500, "boom", new Dictionary<string, string>(), null, null)
                : Ok());
        }, Rule());

        Assert.Equal(200, result.StatusCode);
        Assert.Equal(new[] { "A", "A", "B" }, calls); // 1 retry no A, depois fallback
        Assert.Contains(logs.Logs, l => l.ProviderName == "A" && l.HttpStatus == 500);
    }

    [Fact]
    public async Task Http401_nao_retenta_indefinidamente()
    {
        var (engine, _, _) = Setup();
        var a = MakeProvider("A", maxRetries: 5);
        var b = MakeProvider("B");
        var calls = new List<string>();

        var result = await engine.ExecuteAsync(new[] { a, b }, (p, _) =>
        {
            calls.Add(p.Name);
            return Task.FromResult(p.Name == "A"
                ? new ProviderResponse(401, "unauthorized", new Dictionary<string, string>(), null, null)
                : Ok());
        }, Rule());

        Assert.Equal(200, result.StatusCode);
        Assert.Equal(new[] { "A", "B" }, calls); // só 1 tentativa no A
    }

    [Fact]
    public async Task Excecao_de_timeout_tenta_proximo_provedor()
    {
        var (engine, _, _) = Setup();
        var a = MakeProvider("A");
        var b = MakeProvider("B");

        var result = await engine.ExecuteAsync(new[] { a, b }, (p, _) =>
            p.Name == "A"
                ? Task.FromException<ProviderResponse>(new TimeoutException("timeout"))
                : Task.FromResult(Ok()),
            Rule());

        Assert.Equal(200, result.StatusCode);
    }

    [Fact]
    public async Task Sem_provedores_retorna_503()
    {
        var (engine, _, _) = Setup();
        var result = await engine.ExecuteAsync(Array.Empty<Provider>(), (_, _) => Task.FromResult(Ok()), Rule());
        Assert.Equal(503, result.StatusCode);
    }

    [Fact]
    public void ParseRetryAfter_segundos_e_data()
    {
        Assert.Equal(TimeSpan.FromSeconds(30), FailoverEngine.ParseRetryAfter(new Dictionary<string, string> { ["Retry-After"] = "30" }));
        Assert.Null(FailoverEngine.ParseRetryAfter(new Dictionary<string, string>()));
        Assert.Null(FailoverEngine.ParseRetryAfter(new Dictionary<string, string> { ["Retry-After"] = "abc" }));
    }

    [Fact]
    public async Task Respeita_MaxAttempts_da_regra()
    {
        var (engine, _, _) = Setup();
        var providers = Enumerable.Range(1, 4).Select(i => MakeProvider("P" + i)).ToArray();
        var calls = 0;

        await engine.ExecuteAsync(providers, (_, _) =>
        {
            calls++;
            return Task.FromResult(new ProviderResponse(500, "x", new Dictionary<string, string>(), null, null));
        }, Rule(maxAttempts: 2));

        Assert.Equal(2, calls);
    }
}

public sealed class RoutingEngineTests
{
    private static Provider MakeProvider(string name, int priority) => new()
    {
        Name = name,
        BaseUrl = "https://example.test",
        Protocol = ProviderProtocol.OpenAiResponses,
        Priority = priority,
        PrimaryModel = "model-x",
    };

    [Fact]
    public async Task Prioridade_menor_numero_primeiro()
    {
        var repo = new InMemoryProviderRepository();
        var a = MakeProvider("A", 10);
        var b = MakeProvider("B", 1);
        var c = MakeProvider("C", 50);
        repo.Seed(a); repo.Seed(b); repo.Seed(c);
        var engine = new RoutingEngine(repo, new InMemoryHealthTracker());

        var ordered = await engine.OrderProvidersAsync(new RoutingRule { Strategy = RoutingStrategy.Priority });

        Assert.Equal(new[] { "B", "A", "C" }, ordered.Select(p => p.Name));
    }

    [Fact]
    public async Task Modo_manual_sem_troca_automatica_retorna_so_o_provedor_primario()
    {
        var repo = new InMemoryProviderRepository();
        var a = MakeProvider("A", 10);
        var b = MakeProvider("B", 1);
        repo.Seed(a); repo.Seed(b);

        var settings = new InMemorySettings();
        await settings.SetAsync("routing:autoFailover", "false");
        var engine = new RoutingEngine(repo, new InMemoryHealthTracker(), settings);

        var ordered = await engine.OrderProvidersAsync(new RoutingRule { Mode = RoutingMode.Manual, PrimaryProviderId = a.Id });

        Assert.Single(ordered);
        Assert.Equal(a.Id, ordered[0].Id);
    }

    [Fact]
    public async Task Estrategia_Modelo_filtra_por_modelo_suportado()
    {
        var repo = new InMemoryProviderRepository();
        var a = MakeProvider("A", 1);
        var b = MakeProvider("B", 2);
        repo.Seed(a); repo.Seed(b);
        await repo.AddModelAsync(new ProviderModel { ProviderId = a.Id, ModelId = "gpt-5", IsPrimary = true });
        await repo.AddModelAsync(new ProviderModel { ProviderId = b.Id, ModelId = "claude-sonnet", IsPrimary = true });
        var engine = new RoutingEngine(repo, new InMemoryHealthTracker());

        var ordered = await engine.OrderProvidersAsync(
            new RoutingRule { Strategy = RoutingStrategy.Model }, requestedModel: "claude-sonnet");

        Assert.Single(ordered);
        Assert.Equal(b.Id, ordered[0].Id);
    }

    [Fact]
    public async Task Provedores_desabilitados_sao_excluidos()
    {
        var repo = new InMemoryProviderRepository();
        var a = MakeProvider("A", 1);
        var b = MakeProvider("B", 2);
        b.IsEnabled = false;
        repo.Seed(a); repo.Seed(b);
        var engine = new RoutingEngine(repo, new InMemoryHealthTracker());

        var ordered = await engine.OrderProvidersAsync(new RoutingRule());

        Assert.Single(ordered);
        Assert.Equal(a.Id, ordered[0].Id);
    }

    [Fact]
    public async Task Provedor_vinculado_a_origem_vence_o_modo()
    {
        // VS Code em Gama e o resto na regra geral: é o pedido do usuário —
        // "uso o VS Code e o Claude com provedores diferentes".
        var repo = new InMemoryProviderRepository();
        var infinite = MakeProvider("Provedor Alpha", 1);
        var ghost = MakeProvider("Provedor Gama", 2);
        repo.Seed(infinite); repo.Seed(ghost);

        var settings = new InMemorySettings();
        await settings.SetAsync(ClientOrigin.SettingKey("VS Code"), ghost.Id.ToString());

        var engine = new RoutingEngine(repo, new InMemoryHealthTracker(), settings);
        var rule = new RoutingRule { Mode = RoutingMode.Manual, PrimaryProviderId = infinite.Id };

        var doVsCode = await engine.OrderProvidersAsync(rule, client: new ClientInfo("Claude Code", "VS Code · claude.exe"));
        var doDesktop = await engine.OrderProvidersAsync(rule, client: new ClientInfo("Claude Code", "Claude Desktop · claude.exe"));

        // O primeiro é o vinculado; os outros ficam atrás como reserva.
        Assert.Equal(ghost.Id, doVsCode[0].Id);
        Assert.Equal(infinite.Id, doDesktop[0].Id);
    }

    [Fact]
    public async Task Modo_manual_com_troca_automatica_devolve_o_ativo_e_as_reservas()
    {
        var repo = new InMemoryProviderRepository();
        var ativo = MakeProvider("Ativo", 30);
        var reserva1 = MakeProvider("Reserva 1", 10);
        var reserva2 = MakeProvider("Reserva 2", 20);
        repo.Seed(ativo); repo.Seed(reserva1); repo.Seed(reserva2);

        var engine = new RoutingEngine(repo, new InMemoryHealthTracker(), new InMemorySettings());
        var ordered = await engine.OrderProvidersAsync(
            new RoutingRule { Mode = RoutingMode.Manual, PrimaryProviderId = ativo.Id });

        Assert.Equal(new[] { "Ativo", "Reserva 1", "Reserva 2" }, ordered.Select(p => p.Name));
    }

    [Fact]
    public async Task Troca_automatica_desligada_devolve_so_o_ativo()
    {
        var repo = new InMemoryProviderRepository();
        var ativo = MakeProvider("Ativo", 30);
        repo.Seed(ativo); repo.Seed(MakeProvider("Reserva", 10));

        var settings = new InMemorySettings();
        await settings.SetAsync("routing:autoFailover", "false");

        var engine = new RoutingEngine(repo, new InMemoryHealthTracker(), settings);
        var ordered = await engine.OrderProvidersAsync(
            new RoutingRule { Mode = RoutingMode.Manual, PrimaryProviderId = ativo.Id });

        Assert.Equal(ativo.Id, Assert.Single(ordered).Id);
    }

    [Fact]
    public async Task Vinculo_para_provedor_desabilitado_e_ignorado()
    {
        var repo = new InMemoryProviderRepository();
        var a = MakeProvider("A", 1);
        var desligado = MakeProvider("B", 2);
        desligado.IsEnabled = false;
        repo.Seed(a); repo.Seed(desligado);

        var settings = new InMemorySettings();
        await settings.SetAsync(ClientOrigin.SettingKey("VS Code"), desligado.Id.ToString());

        var engine = new RoutingEngine(repo, new InMemoryHealthTracker(), settings);
        var ordered = await engine.OrderProvidersAsync(
            new RoutingRule { Mode = RoutingMode.Manual, PrimaryProviderId = a.Id },
            client: new ClientInfo("Claude Code", "VS Code · claude.exe"));

        Assert.Equal(a.Id, Assert.Single(ordered).Id);
    }

    [Fact]
    public async Task Origem_outros_serve_de_padrao_para_quem_nao_foi_identificado()
    {
        var repo = new InMemoryProviderRepository();
        var a = MakeProvider("A", 1);
        var padrao = MakeProvider("Padrão", 5);
        repo.Seed(a); repo.Seed(padrao);

        var settings = new InMemorySettings();
        await settings.SetAsync(ClientOrigin.SettingKey(ClientOrigin.Other), padrao.Id.ToString());

        var engine = new RoutingEngine(repo, new InMemoryHealthTracker(), settings);
        var ordered = await engine.OrderProvidersAsync(
            new RoutingRule { Mode = RoutingMode.Manual, PrimaryProviderId = a.Id },
            client: new ClientInfo("curl", "curl/8.4.0"));

        // O vínculo continua mandando; a reserva só entra atrás, para o caso de ele falhar.
        Assert.Equal(padrao.Id, ordered[0].Id);
        Assert.Equal(a.Id, ordered[1].Id);
    }
}

/// <summary>A origem é o que separa uma sessão do VS Code de uma do app Claude Desktop.</summary>
public sealed class ClientOriginTests
{
    [Theory]
    [InlineData("VS Code · claude.exe", "VS Code")]
    [InlineData("Claude Desktop · claude.exe", "Claude Desktop")]
    [InlineData("Terminal · codex.exe", "Terminal")]
    [InlineData("curl/8.4.0", "Outros")]
    [InlineData("", "Outros")]
    [InlineData(null, "Outros")]
    public void Classifica_o_detalhe_do_cliente(string? detail, string expected)
        => Assert.Equal(expected, ClientOrigin.Of(detail));

    [Fact]
    public void Log_mostra_de_onde_veio()
    {
        var log = new RequestLog { ClientName = "Claude Code", ClientDetail = "VS Code · claude.exe" };
        Assert.Equal("VS Code · Claude Code", log.Origin);

        var semDetalhe = new RequestLog { ClientName = "Claude Code" };
        Assert.Equal("Claude Code", semDetalhe.Origin);
    }

}

public sealed class ProviderValidationTests
{
    [Fact]
    public void Provedor_valido_sem_erros()
    {
        var p = new Provider { Name = "Provedor Gama", BaseUrl = "https://gama.exemplo.com/v1" };
        Assert.Empty(p.Validate());
    }

    [Fact]
    public void Provedor_sem_nome_e_url_invalida_tem_erros()
    {
        var p = new Provider { Name = "", BaseUrl = "ftp://x" };
        var errors = p.Validate();
        Assert.Contains(errors, e => e.Contains("Nome"));
        Assert.Contains(errors, e => e.Contains("URL"));
    }
}
