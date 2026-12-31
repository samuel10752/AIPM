using AIPM.Core.Contracts;
using AIPM.Core.Entities;
using AIPM.Core.Failover;
using AIPM.Core.Routing;
using AIPM.ProviderAdapters;
using Microsoft.Extensions.DependencyInjection;

namespace AIPM.Gateway;

/// <summary>
/// Monta a aplicação do gateway local (só 127.0.0.1). Os repositórios e o
/// health tracker são injetados pelo chamador (Desktop ou testes).
/// </summary>
public static class GatewayApp
{
    public static WebApplication Create(Action<IServiceCollection>? configureServices = null)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            Args = Array.Empty<string>(),
            ContentRootPath = AppContext.BaseDirectory,
        });
        builder.WebHost.UseUrls("http://127.0.0.1:0");

        var services = builder.Services;
        services.AddSingleton<GatewayKeyProvider>();
        // Resolve o dicionário de adaptadores na hora (configureServices pode
        // registrar um dicionário próprio, ex.: stubs de teste).
        services.AddSingleton<AdapterFactory>(sp =>
        {
            var dict = sp.GetService<IReadOnlyDictionary<ProviderProtocol, IProviderAdapter>>();
            return new AdapterFactory(dict ?? AdapterFactory.CreateDefault());
        });
        services.AddSingleton<ModelCatalogCache>();
        services.AddSingleton<IRoutingEngine, RoutingEngine>();
        services.AddSingleton<IFailoverEngine, FailoverEngine>();

        configureServices?.Invoke(services);

        // Memória de "este provedor chama esse modelo de outro jeito". Fica atrás do
        // ISettingsStore que o chamador registrou.
        services.AddSingleton<IModelAliasStore>(sp =>
            new SettingsModelAliasStore(sp.GetRequiredService<ISettingsStore>()));

        var app = builder.Build();

        // Autenticação local: Bearer ou x-api-key contra a chave gerada pelo AIPM.
        app.Use(async (context, next) =>
        {
            if (context.Request.Path == "/health")
            {
                await next(context);
                return;
            }
            var keyProvider = context.RequestServices.GetRequiredService<GatewayKeyProvider>();
            var expected = await keyProvider.GetOrCreateAsync(context.RequestAborted);
            var presented = context.Request.Headers.Authorization.ToString();
            if (presented.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
                presented = presented[7..];
            if (string.IsNullOrEmpty(presented))
                presented = context.Request.Headers["x-api-key"].ToString();
            if (!string.Equals(presented, expected, StringComparison.Ordinal))
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                await context.Response.WriteAsJsonAsync(new { error = "Chave local inválida." });
                return;
            }
            await next(context);
        });

        app.MapGateway();
        return app;
    }
}
