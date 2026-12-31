using System.Text.Json;
using AIPM.Core.Entities;
using AIPM.Core.Protocol;
using Xunit;

namespace AIPM.UnitTests;

public class ProtocolTranslatorTests
{
    /// <summary>
    /// Chat Completions → Responses: o consumo do provedor OpenAI vem em
    /// prompt_tokens/completion_tokens. Lendo só os nomes da Anthropic, o
    /// /v1/responses devolvia 0/0 para Beta e Gama — e o Codex usa esse
    /// número para acompanhar o contexto da conversa.
    /// </summary>
    [Fact]
    public void Chat_para_Responses_preserva_o_consumo()
    {
        const string chat = """
            {"id":"chatcmpl-1","object":"chat.completion","model":"claude-opus-5-6",
             "choices":[{"index":0,"message":{"role":"assistant","content":"texto de exemplo"},"finish_reason":"stop"}],
             "usage":{"prompt_tokens":86,"completion_tokens":27,"total_tokens":113}}
            """;

        var traduzido = ProtocolTranslator.TranslateResponse(
            chat, ProviderProtocol.OpenAiChatCompletions, ProviderProtocol.OpenAiResponses);

        using var doc = JsonDocument.Parse(traduzido);
        var usage = doc.RootElement.GetProperty("usage");
        Assert.Equal(86, usage.GetProperty("input_tokens").GetInt32());
        Assert.Equal(27, usage.GetProperty("output_tokens").GetInt32());
        Assert.Equal(113, usage.GetProperty("total_tokens").GetInt32());

        var output = doc.RootElement.GetProperty("output");
        Assert.Equal("texto de exemplo", output[0].GetProperty("content")[0].GetProperty("text").GetString());
    }

    /// <summary>Resposta Anthropic → Responses continua usando input_tokens/output_tokens.</summary>
    [Fact]
    public void Anthropic_para_Responses_preserva_o_consumo()
    {
        const string anthropic = """
            {"id":"msg_1","type":"message","role":"assistant","model":"claude-opus-5-5",
             "content":[{"type":"text","text":"ok"}],"stop_reason":"end_turn",
             "usage":{"input_tokens":86,"output_tokens":271}}
            """;

        var traduzido = ProtocolTranslator.TranslateResponse(
            anthropic, ProviderProtocol.AnthropicMessages, ProviderProtocol.OpenAiResponses);

        using var doc = JsonDocument.Parse(traduzido);
        var usage = doc.RootElement.GetProperty("usage");
        Assert.Equal(86, usage.GetProperty("input_tokens").GetInt32());
        Assert.Equal(271, usage.GetProperty("output_tokens").GetInt32());
        Assert.Equal(357, usage.GetProperty("total_tokens").GetInt32());
    }
}
