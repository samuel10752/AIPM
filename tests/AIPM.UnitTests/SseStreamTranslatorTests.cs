using System.Text.Json;
using AIPM.Core.Entities;
using AIPM.Core.Protocol;
using Xunit;

namespace AIPM.UnitTests;

/// <summary>
/// A tradução de streaming é o que faz um provedor OpenAI atender o Claude Code
/// e um provedor Anthropic atender o VS Code. Sem ela o cliente recebe eventos
/// que não sabe ler e a sessão cai na primeira resposta.
/// </summary>
public class SseStreamTranslatorTests
{
    [Fact]
    public void Mesmo_protocolo_passa_o_frame_intacto()
    {
        var translator = new SseStreamTranslator(
            ProviderProtocol.AnthropicMessages, ProviderProtocol.AnthropicMessages);

        const string frame = "event: content_block_delta\ndata: {\"type\":\"content_block_delta\"}\n\n";

        Assert.True(translator.IsPassThrough);
        Assert.Equal(new[] { frame }, translator.TranslateFrame(frame));
    }

    [Fact]
    public void OpenAi_para_anthropic_abre_a_mensagem_e_emite_text_delta()
    {
        var translator = new SseStreamTranslator(
            ProviderProtocol.OpenAiChatCompletions, ProviderProtocol.AnthropicMessages);

        var frames = translator.TranslateFrame(
            "data: {\"id\":\"chatcmpl-1\",\"model\":\"claude-sonnet-5-5\",\"choices\":[{\"index\":0,\"delta\":{\"content\":\"Olá\"}}]}\n\n");

        var events = Events(frames);
        Assert.Equal(new[] { "message_start", "content_block_start", "content_block_delta" }, events);

        using var delta = JsonDocument.Parse(DataOf(frames[2]));
        Assert.Equal("Olá", delta.RootElement
            .GetProperty("delta").GetProperty("text").GetString());
        Assert.Equal("text_delta", delta.RootElement
            .GetProperty("delta").GetProperty("type").GetString());
    }

    [Fact]
    public void OpenAi_para_anthropic_traduz_tool_call_em_tool_use()
    {
        var translator = new SseStreamTranslator(
            ProviderProtocol.OpenAiChatCompletions, ProviderProtocol.AnthropicMessages);

        var start = translator.TranslateFrame(
            "data: {\"choices\":[{\"index\":0,\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"call_9\","
            + "\"function\":{\"name\":\"Read\",\"arguments\":\"{\\\"path\\\":\"}}]}}]}\n\n");
        var tail = translator.TranslateFrame(
            "data: {\"choices\":[{\"index\":0,\"delta\":{\"tool_calls\":[{\"index\":0,"
            + "\"function\":{\"arguments\":\"\\\"a.txt\\\"}\"}}]}}]}\n\n");

        var delta = tail.Last(f => f.StartsWith("event: content_block_delta", StringComparison.Ordinal));
        using var doc = JsonDocument.Parse(DataOf(delta));
        Assert.Equal("input_json_delta", doc.RootElement.GetProperty("delta").GetProperty("type").GetString());

        var blockStart = start.First(f => f.StartsWith("event: content_block_start", StringComparison.Ordinal));
        using var block = JsonDocument.Parse(DataOf(blockStart));
        Assert.Equal("tool_use", block.RootElement.GetProperty("content_block").GetProperty("type").GetString());
        Assert.Equal("Read", block.RootElement.GetProperty("content_block").GetProperty("name").GetString());
    }

    [Fact]
    public void OpenAi_para_anthropic_encerra_com_message_delta_e_message_stop()
    {
        var translator = new SseStreamTranslator(
            ProviderProtocol.OpenAiChatCompletions, ProviderProtocol.AnthropicMessages);

        translator.TranslateFrame("data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"oi\"}}]}\n\n");
        var closing = translator.TranslateFrame(
            "data: {\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"stop\"}]}\n\n");

        Assert.Equal(new[] { "content_block_stop", "message_delta", "message_stop" }, Events(closing));

        using var delta = JsonDocument.Parse(DataOf(closing[1]));
        Assert.Equal("end_turn", delta.RootElement.GetProperty("delta").GetProperty("stop_reason").GetString());
    }

    [Fact]
    public void Anthropic_para_openai_converte_texto_e_fecha_com_DONE()
    {
        var translator = new SseStreamTranslator(
            ProviderProtocol.AnthropicMessages, ProviderProtocol.OpenAiChatCompletions);

        translator.TranslateFrame(
            "event: message_start\ndata: {\"type\":\"message_start\",\"message\":{\"model\":\"m\"}}\n\n");
        var delta = translator.TranslateFrame(
            "event: content_block_delta\ndata: {\"type\":\"content_block_delta\",\"index\":0,"
            + "\"delta\":{\"type\":\"text_delta\",\"text\":\"Oi\"}}\n\n");
        var stop = translator.TranslateFrame(
            "event: message_stop\ndata: {\"type\":\"message_stop\"}\n\n");

        using var chunk = JsonDocument.Parse(DataOf(delta[0]));
        Assert.Equal("Oi", chunk.RootElement
            .GetProperty("choices")[0].GetProperty("delta").GetProperty("content").GetString());

        Assert.Contains(stop, f => f.StartsWith("data: [DONE]", StringComparison.Ordinal));
        Assert.Contains(stop, f => f.Contains("\"finish_reason\":\"stop\"", StringComparison.Ordinal));
    }

    [Fact]
    public void Anthropic_para_openai_traduz_input_json_delta_em_arguments()
    {
        var translator = new SseStreamTranslator(
            ProviderProtocol.AnthropicMessages, ProviderProtocol.OpenAiChatCompletions);

        translator.TranslateFrame(
            "event: content_block_start\ndata: {\"type\":\"content_block_start\",\"index\":0,"
            + "\"content_block\":{\"type\":\"tool_use\",\"id\":\"toolu_1\",\"name\":\"Read\"}}\n\n");
        var frames = translator.TranslateFrame(
            "event: content_block_delta\ndata: {\"type\":\"content_block_delta\",\"index\":0,"
            + "\"delta\":{\"type\":\"input_json_delta\",\"partial_json\":\"{\\\"a\\\":1}\"}}\n\n");

        using var doc = JsonDocument.Parse(DataOf(frames[0]));
        var call = doc.RootElement.GetProperty("choices")[0].GetProperty("delta").GetProperty("tool_calls")[0];
        Assert.Equal("{\"a\":1}", call.GetProperty("function").GetProperty("arguments").GetString());
    }

    [Fact]
    public void Frame_de_erro_ou_vazio_nao_quebra()
    {
        var translator = new SseStreamTranslator(
            ProviderProtocol.OpenAiChatCompletions, ProviderProtocol.AnthropicMessages);

        Assert.Empty(translator.TranslateFrame("\n"));
        Assert.Empty(translator.Complete()); // nada foi iniciado
    }

    [Fact]
    public void Anthropic_para_responses_emite_os_eventos_que_o_codex_le()
    {
        var translator = new SseStreamTranslator(
            ProviderProtocol.AnthropicMessages, ProviderProtocol.OpenAiResponses);

        var events = new List<string>();
        events.AddRange(Events(translator.TranslateFrame(MessageStartFrame())));
        events.AddRange(Events(translator.TranslateFrame(
            "event: content_block_start\ndata: {\"type\":\"content_block_start\",\"index\":0,\"content_block\":{\"type\":\"text\",\"text\":\"\"}}\n\n")));
        events.AddRange(Events(translator.TranslateFrame(
            "event: content_block_delta\ndata: {\"type\":\"content_block_delta\",\"index\":0,\"delta\":{\"type\":\"text_delta\",\"text\":\"Oi\"}}\n\n")));
        events.AddRange(Events(translator.TranslateFrame(
            "event: content_block_stop\ndata: {\"type\":\"content_block_stop\",\"index\":0}\n\n")));
        events.AddRange(Events(translator.TranslateFrame(
            "event: message_stop\ndata: {\"type\":\"message_stop\"}\n\n")));

        // Ordem que o cliente Responses espera para um texto simples.
        Assert.Equal(new[]
        {
            "response.created",
            "response.in_progress",
            "response.output_item.added",
            "response.content_part.added",
            "response.output_text.delta",
            "response.output_text.done",
            "response.content_part.done",
            "response.output_item.done",
            "response.completed",
        }, events);
    }

    [Fact]
    public void Responses_completa_com_o_texto_inteiro_e_o_status_completed()
    {
        var translator = new SseStreamTranslator(
            ProviderProtocol.AnthropicMessages, ProviderProtocol.OpenAiResponses);

        translator.TranslateFrame(MessageStartFrame());
        TraduzirTexto(translator, "Olá");
        TraduzirTexto(translator, ", mundo");
        var tail = translator.TranslateFrame("event: message_stop\ndata: {\"type\":\"message_stop\"}\n\n");

        var completed = tail.Single(f => f.Contains("response.completed", StringComparison.Ordinal));
        using var doc = JsonDocument.Parse(DataOf(completed));
        var response = doc.RootElement.GetProperty("response");

        Assert.Equal("completed", response.GetProperty("status").GetString());
        Assert.Equal("Olá, mundo", response
            .GetProperty("output")[0]
            .GetProperty("content")[0]
            .GetProperty("text")
            .GetString());
    }

    [Fact]
    public void Responses_traduz_tool_use_em_function_call()
    {
        var translator = new SseStreamTranslator(
            ProviderProtocol.AnthropicMessages, ProviderProtocol.OpenAiResponses);

        translator.TranslateFrame(MessageStartFrame());
        var start = translator.TranslateFrame(
            "event: content_block_start\ndata: {\"type\":\"content_block_start\",\"index\":0,\"content_block\":{\"type\":\"tool_use\",\"id\":\"toolu_1\",\"name\":\"get_weather\",\"input\":{}}}\n\n");
        var delta = translator.TranslateFrame(
            "event: content_block_delta\ndata: {\"type\":\"content_block_delta\",\"index\":0,\"delta\":{\"type\":\"input_json_delta\",\"partial_json\":\"{\\\"cidade\\\":\\\"SP\\\"}\"}}\n\n");

        Assert.Contains("response.output_item.added", Events(start));
        var added = start.Single(f => f.Contains("response.output_item.added", StringComparison.Ordinal));
        using var addedDoc = JsonDocument.Parse(DataOf(added));
        Assert.Equal("function_call", addedDoc.RootElement.GetProperty("item").GetProperty("type").GetString());
        Assert.Equal("get_weather", addedDoc.RootElement.GetProperty("item").GetProperty("name").GetString());

        var deltaFrame = delta.Single(f => f.Contains("response.function_call_arguments.delta", StringComparison.Ordinal));
        using var deltaDoc = JsonDocument.Parse(DataOf(deltaFrame));
        Assert.Equal("{\"cidade\":\"SP\"}", deltaDoc.RootElement.GetProperty("delta").GetString());
    }

    [Fact]
    public void Responses_fecha_no_Complete_quando_o_provedor_corta_o_stream()
    {
        var translator = new SseStreamTranslator(
            ProviderProtocol.AnthropicMessages, ProviderProtocol.OpenAiResponses);

        translator.TranslateFrame(MessageStartFrame());
        TraduzirTexto(translator, "cortou");

        // Sem message_stop: o código fecha para o cliente não ficar esperando.
        var tail = translator.Complete();

        Assert.Contains("response.completed", Events(tail));
        Assert.Empty(translator.Complete()); // idempotente
    }

    [Fact]
    public void Chat_completions_para_responses_passa_pelo_intermediario_anthropic()
    {
        var translator = new SseStreamTranslator(
            ProviderProtocol.OpenAiChatCompletions, ProviderProtocol.OpenAiResponses);

        var frames = translator.TranslateFrame(
            "data: {\"id\":\"chatcmpl-1\",\"model\":\"claude-sonnet-5-5\",\"choices\":[{\"index\":0,\"delta\":{\"content\":\"Oi\"}}]}\n\n");

        Assert.Contains("response.output_text.delta", Events(frames));
        var delta = frames.Single(f => f.Contains("response.output_text.delta", StringComparison.Ordinal));
        using var doc = JsonDocument.Parse(DataOf(delta));
        Assert.Equal("Oi", doc.RootElement.GetProperty("delta").GetString());
    }

    // ------------------------------------------------------------------ helpers

    private static string MessageStartFrame() =>
        "event: message_start\ndata: {\"type\":\"message_start\",\"message\":{\"id\":\"msg_1\",\"type\":\"message\",\"role\":\"assistant\",\"model\":\"claude-sonnet-5-5\",\"content\":[],\"usage\":{\"input_tokens\":10,\"output_tokens\":1}}}\n\n";

    private static void TraduzirTexto(SseStreamTranslator translator, string text)
    {
        translator.TranslateFrame(
            "event: content_block_start\ndata: {\"type\":\"content_block_start\",\"index\":0,\"content_block\":{\"type\":\"text\",\"text\":\"\"}}\n\n");
        translator.TranslateFrame(
            "event: content_block_delta\ndata: {\"type\":\"content_block_delta\",\"index\":0,\"delta\":{\"type\":\"text_delta\",\"text\":\"" + text + "\"}}\n\n");
    }

    private static string[] Events(IEnumerable<string> frames)
        => frames.Where(f => f.StartsWith("event: ", StringComparison.Ordinal))
                 .Select(f => f[7..f.IndexOf('\n')].Trim())
                 .ToArray();

    private static string DataOf(string frame)
    {
        foreach (var line in frame.Split('\n'))
            if (line.StartsWith("data: ", StringComparison.Ordinal)) return line[6..].Trim();
        return "{}";
    }
}
