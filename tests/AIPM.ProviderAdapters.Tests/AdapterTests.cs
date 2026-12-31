using System.Net;
using System.Text;
using AIPM.Core.Entities;
using AIPM.ProviderAdapters;
using Xunit;

namespace AIPM.ProviderAdapters.Tests;

/// <summary>Handler fake que registra a requisição e devolve uma resposta fixa.</summary>
internal sealed class FakeHandler : HttpMessageHandler
{
    private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;
    public HttpRequestMessage? LastRequest { get; private set; }
    public string? LastBody { get; private set; }

    public FakeHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) => _responder = responder;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        LastRequest = request;
        LastBody = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);
        return _responder(request);
    }

    public static HttpResponseMessage Json(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    public static HttpResponseMessage Sse(string payload) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(payload, Encoding.UTF8, "text/event-stream"),
        };
}

public class AdapterTests
{
    private static Provider Provider(string baseUrl, ProviderProtocol protocol, string? primaryModel = null) =>
        new() { Name = "Teste", BaseUrl = baseUrl, Protocol = protocol, PrimaryModel = primaryModel };

    [Fact]
    public async Task Anthropic_envia_x_api_key_e_parseia_usage()
    {
        var handler = new FakeHandler(_ => FakeHandler.Json(HttpStatusCode.OK,
            """{"type":"message","usage":{"input_tokens":42,"output_tokens":7}}"""));
        var adapter = new AnthropicMessagesAdapter(new HttpClient(handler));
        var provider = Provider("https://api.anthropic.com", ProviderProtocol.AnthropicMessages, "claude-sonnet-5-5");

        var response = await adapter.SendAsync(provider, "sk-ant-123", """{"model":"claude-sonnet-5-5","messages":[]}""");

        Assert.True(response.IsSuccess);
        Assert.Equal(42, response.InputTokens);
        Assert.Equal(7, response.OutputTokens);
        Assert.Equal("https://api.anthropic.com/v1/messages", handler.LastRequest!.RequestUri!.ToString());
        Assert.Equal("sk-ant-123", handler.LastRequest.Headers.GetValues("x-api-key").Single());
        Assert.Equal("2023-06-01", handler.LastRequest.Headers.GetValues("anthropic-version").Single());
    }

    [Fact]
    public async Task ChatCompletions_usa_Bearer_e_nao_duplica_v1()
    {
        var handler = new FakeHandler(_ => FakeHandler.Json(HttpStatusCode.OK,
            """{"usage":{"prompt_tokens":10,"completion_tokens":3}}"""));
        var adapter = new OpenAiChatCompletionsAdapter(new HttpClient(handler));
        var provider = Provider("https://gama.exemplo.com/v1", ProviderProtocol.OpenAiChatCompletions);

        var response = await adapter.SendAsync(provider, "sk-gama", "{}");

        Assert.Equal(10, response.InputTokens);
        Assert.Equal(3, response.OutputTokens);
        Assert.Equal("https://gama.exemplo.com/v1/chat/completions", handler.LastRequest!.RequestUri!.ToString());
        Assert.Equal("Bearer sk-gama", handler.LastRequest.Headers.Authorization!.ToString());
    }

    [Fact]
    public async Task Responses_parseia_usage_e_lista_modelos()
    {
        var handler = new FakeHandler(req => req.Method == HttpMethod.Get
            ? FakeHandler.Json(HttpStatusCode.OK, """{"data":[{"id":"gpt-6.3-astra"},{"id":"claude-opus-5-6"}]}""")
            : FakeHandler.Json(HttpStatusCode.OK, """{"usage":{"input_tokens":5,"output_tokens":2}}"""));
        var adapter = new OpenAiResponsesAdapter(new HttpClient(handler));
        var provider = Provider("https://gama.exemplo.com/v1", ProviderProtocol.OpenAiResponses);

        var response = await adapter.SendAsync(provider, "sk-gama", "{}");
        Assert.Equal(5, response.InputTokens);
        Assert.Equal(2, response.OutputTokens);
        Assert.Equal("https://gama.exemplo.com/v1/responses", handler.LastRequest!.RequestUri!.ToString());

        var models = await adapter.ListModelsAsync(provider, "sk-gama");
        Assert.Equal(new[] { "gpt-6.3-astra", "claude-opus-5-6" }, models);
        Assert.Equal("https://gama.exemplo.com/v1/models", handler.LastRequest!.RequestUri!.ToString());
    }

    [Fact]
    public async Task Anthropic_lista_modelos_no_formato_da_API()
    {
        var handler = new FakeHandler(_ => FakeHandler.Json(HttpStatusCode.OK,
            """{"data":[{"type":"model","id":"claude-sonnet-5-5","display_name":"Claude Sonnet 5.5"}],"has_more":false}"""));
        var adapter = new AnthropicMessagesAdapter(new HttpClient(handler));
        var provider = Provider("https://api.exemplo.com", ProviderProtocol.AnthropicMessages);

        var models = await adapter.ListModelsAsync(provider, "sk-im");

        Assert.Equal(new[] { "claude-sonnet-5-5" }, models);
        Assert.Equal("https://api.exemplo.com/v1/models", handler.LastRequest!.RequestUri!.ToString());
        Assert.True(handler.LastRequest.Headers.Contains("x-api-key"));
    }

    [Fact]
    public async Task ChatCompletions_le_a_listagem_no_formato_do_Gama()
    {
        // O Gama devolve { object, models: [{ slug, model, ... }] }, e não
        // { data: [{ id }] }. Antes disso a listagem dele vinha vazia.
        var handler = new FakeHandler(_ => FakeHandler.Json(HttpStatusCode.OK,
            """{"object":"list","models":[{"slug":"claude-opus-5-6","model":"claude-opus-5-6"},{"slug":"claude-sonnet-5-5","model":"claude-sonnet-5-5"}]}"""));
        var adapter = new OpenAiChatCompletionsAdapter(new HttpClient(handler));
        var provider = Provider("https://gama.exemplo.com/v1", ProviderProtocol.OpenAiChatCompletions);

        var models = await adapter.ListModelsAsync(provider, "gcli_chave");

        Assert.Equal(new[] { "claude-opus-5-6", "claude-sonnet-5-5" }, models);
    }

    [Fact]
    public async Task CustomHttp_post_na_base_sem_sufixo()
    {
        var handler = new FakeHandler(_ => FakeHandler.Json(HttpStatusCode.OK, "{}"));
        var adapter = new CustomHttpAdapter(new HttpClient(handler));
        var provider = Provider("https://meu-servidor.local:9000/gerar", ProviderProtocol.CustomHttp);

        await adapter.SendAsync(provider, "chave", "{}");

        Assert.Equal("https://meu-servidor.local:9000/gerar", handler.LastRequest!.RequestUri!.ToString());
        Assert.Equal("Bearer chave", handler.LastRequest.Headers.Authorization!.ToString());
    }

    [Theory]
    [InlineData("https://api.exemplo.com", true)]
    [InlineData("http://127.0.0.1:8765", true)]
    [InlineData("ftp://api.exemplo.com", false)]
    [InlineData("https://user:pass@api.exemplo.com", false)]
    [InlineData("", false)]
    public void ValidateEndpoint_aceita_e_rejeita(string url, bool esperado)
    {
        var adapter = new OpenAiChatCompletionsAdapter();
        Assert.Equal(esperado, adapter.ValidateEndpoint(url, out _));
    }

    [Fact]
    public void CustomHttp_bloqueia_privado_por_padrao_e_libera_com_flag()
    {
        var adapter = new CustomHttpAdapter();
        Assert.False(adapter.ValidateEndpoint("http://127.0.0.1:9000/gerar", out var erro));
        Assert.Contains("SSRF", erro);

        adapter.AllowPrivateHosts = true;
        Assert.True(adapter.ValidateEndpoint("http://127.0.0.1:9000/gerar", out _));
    }

    [Fact]
    public async Task Streaming_entrega_frames_completos_preservando_event_e_DONE()
    {
        var handler = new FakeHandler(_ => FakeHandler.Sse(
            "event: content_block_delta\ndata: {\"delta\":\"ola\"}\n\n"
            + "event: content_block_delta\ndata: {\"delta\":\" mundo\"}\n\n"
            + "data: [DONE]\n\n"));
        var adapter = new OpenAiChatCompletionsAdapter(new HttpClient(handler));
        var provider = Provider("https://gama.exemplo.com/v1", ProviderProtocol.OpenAiChatCompletions);

        var frames = new List<string>();
        await adapter.SendStreamingAsync(provider, "sk-gama", "{}", (frame, _) =>
        {
            frames.Add(frame);
            return Task.CompletedTask;
        });

        // O adaptador repassa o frame inteiro: sem as linhas "event:" o cliente
        // Anthropic não sabe o tipo do evento e o streaming quebra.
        Assert.Equal(3, frames.Count);
        Assert.StartsWith("event: content_block_delta\ndata: {\"delta\":\"ola\"}", frames[0]);
        Assert.StartsWith("event: content_block_delta\ndata: {\"delta\":\" mundo\"}", frames[1]);
        Assert.StartsWith("data: [DONE]", frames[2]);
    }

    [Fact]
    public async Task TestConnection_429_e_classificado_como_rate_limited()
    {
        var handler = new FakeHandler(_ => FakeHandler.Json(HttpStatusCode.TooManyRequests, "{}"));
        var adapter = new AnthropicMessagesAdapter(new HttpClient(handler));
        var provider = Provider("https://api.anthropic.com", ProviderProtocol.AnthropicMessages, "claude-sonnet-5-5");

        var response = await adapter.TestConnectionAsync(provider, "sk-ant-123");

        Assert.True(response.IsRateLimited);
        Assert.False(response.IsSuccess);
    }
}
