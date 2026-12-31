using System.Text.Json;
using System.Text.Json.Nodes;
using AIPM.Core.Entities;

namespace AIPM.Core.Protocol;

/// <summary>
/// Traduz requisições e respostas entre os três protocolos de chat:
/// Anthropic Messages (/v1/messages), OpenAI Chat Completions
/// (/v1/chat/completions) e OpenAI Responses (/v1/responses).
///
/// É o que permite o gateway atender Claude Desktop/Claude Code (Anthropic)
/// e VS Code (OpenAI) com qualquer provedor cadastrado, sem exigir que o
/// provedor fale o mesmo protocolo do cliente.
/// </summary>
public static class ProtocolTranslator
{
    /// <summary>Traduz o corpo de uma requisição de um protocolo para outro.</summary>
    /// <param name="model">
    /// Troca o campo <c>model</c> do corpo. Usado quando o provedor não conhece o nome
    /// que o cliente pediu e a requisição é repetida com o modelo do cadastro dele.
    /// </param>
    public static string TranslateRequest(string body, ProviderProtocol from, ProviderProtocol to, string? model = null)
    {
        if (from == to && string.IsNullOrWhiteSpace(model)) return body;
        var root = JsonNode.Parse(body) as JsonObject ?? new JsonObject();
        if (!string.IsNullOrWhiteSpace(model)) root["model"] = model;
        if (from == to) return root.ToJsonString();

        var target = to switch
        {
            ProviderProtocol.AnthropicMessages => ToAnthropic(root),
            ProviderProtocol.OpenAiChatCompletions => ToOpenAiChat(root),
            ProviderProtocol.OpenAiResponses => ToOpenAiResponses(root),
            _ => root,
        };
        return target.ToJsonString();
    }

    /// <summary>Traduz o corpo de uma resposta de um protocolo para outro.</summary>
    public static string TranslateResponse(string body, ProviderProtocol from, ProviderProtocol to)
    {
        if (from == to) return body;
        var root = JsonNode.Parse(body) as JsonObject;
        if (root is null) return body;
        var target = to switch
        {
            ProviderProtocol.AnthropicMessages => ResponseToAnthropic(root),
            ProviderProtocol.OpenAiChatCompletions => ResponseToOpenAiChat(root),
            ProviderProtocol.OpenAiResponses => ResponseToOpenAiResponses(root),
            _ => root,
        };
        return target.ToJsonString();
    }

    // ------------------------------------------------------------------ request

    private static JsonObject ToAnthropic(JsonObject source)
    {
        var target = new JsonObject();
        CopyIfPresent(source, target, "model");
        CopyIfPresent(source, target, "temperature");
        CopyIfPresent(source, target, "top_p");
        CopyIfPresent(source, target, "stream");

        // Mensagens: Anthropic aceita "messages" (Chat) ou "input" (Responses).
        var messages = new JsonArray();
        if (source["messages"] is JsonArray chatMessages)
        {
            foreach (var node in chatMessages)
            {
                if (node is not JsonObject msg) continue;
                var role = msg["role"]?.GetValue<string>() ?? "user";
                if (role == "system")
                {
                    AppendSystem(target, msg["content"]);
                    continue;
                }
                if (role == "assistant")
                {
                    messages.Add(AnthropicMessage("assistant", ContentToAnthropicBlocks(msg["content"], assistant: true)));
                    continue;
                }
                messages.Add(AnthropicMessage("user", ContentToAnthropicBlocks(msg["content"], assistant: false)));
            }
        }
        else if (source["input"] is JsonArray input)
        {
            foreach (var node in input)
            {
                if (node is not JsonObject item) continue;
                var role = item["role"]?.GetValue<string>() ?? "user";
                if (role == "system" || role == "developer")
                {
                    AppendSystem(target, item["content"]);
                    continue;
                }
                messages.Add(AnthropicMessage(role == "assistant" ? "assistant" : "user",
                    ContentToAnthropicBlocks(item["content"], assistant: role == "assistant")));
            }
        }
        else if (source["input"] is JsonValue inputText && inputText.TryGetValue<string>(out var text))
        {
            var blocks = new JsonArray();
            blocks.Add(TextBlock(text));
            messages.Add(AnthropicMessage("user", blocks));
        }
        target["messages"] = messages;

        // Ferramentas: OpenAI {type:function, function:{name, parameters}} -> Anthropic {name, input_schema}.
        if (source["tools"] is JsonArray tools)
        {
            var converted = new JsonArray();
            foreach (var node in tools)
            {
                if (node is not JsonObject tool) continue;
                var name = tool["function"]?["name"]?.GetValue<string>()
                           ?? tool["name"]?.GetValue<string>();
                if (string.IsNullOrEmpty(name)) continue;
                var schema = tool["function"]?["parameters"]?.DeepClone()
                             ?? tool["input_schema"]?.DeepClone()
                             ?? new JsonObject { ["type"] = "object" };
                converted.Add(new JsonObject
                {
                    ["name"] = name,
                    ["description"] = tool["function"]?["description"]?.GetValue<string>()
                                     ?? tool["description"]?.GetValue<string>() ?? string.Empty,
                    ["input_schema"] = schema,
                });
            }
            target["tools"] = converted;
        }

        // Limite de saída: max_tokens (Chat) / max_output_tokens (Responses) -> max_tokens.
        var maxTokens = source["max_tokens"]?.DeepClone()
                        ?? source["max_output_tokens"]?.DeepClone()
                        ?? source["max_completion_tokens"]?.DeepClone();
        if (maxTokens is not null) target["max_tokens"] = maxTokens;
        else target["max_tokens"] = 4096;

        if (source["stop"] is JsonArray stops)
            target["stop_sequences"] = stops.DeepClone();
        else if (source["stop"] is JsonValue stopText && stopText.TryGetValue<string>(out var s))
            target["stop_sequences"] = new JsonArray(s);

        return target;
    }

    private static JsonObject ToOpenAiChat(JsonObject source)
    {
        var target = new JsonObject();
        CopyIfPresent(source, target, "model");
        CopyIfPresent(source, target, "temperature");
        CopyIfPresent(source, target, "top_p");
        CopyIfPresent(source, target, "stream");

        var messages = new JsonArray();
        if (source["messages"] is JsonArray anthropicMessages)
        {
            foreach (var node in anthropicMessages)
            {
                if (node is not JsonObject msg) continue;
                var role = msg["role"]?.GetValue<string>() ?? "user";
                var content = msg["content"];
                if (content is JsonArray blocks)
                {
                    var text = string.Join("\n", blocks.OfType<JsonObject>()
                        .Where(b => b["type"]?.GetValue<string>() == "text")
                        .Select(b => b["text"]?.GetValue<string>() ?? string.Empty));
                    messages.Add(new JsonObject { ["role"] = role, ["content"] = text });
                }
                else if (content is JsonValue textValue && textValue.TryGetValue<string>(out var t))
                {
                    messages.Add(new JsonObject { ["role"] = role, ["content"] = t });
                }
                else
                {
                    messages.Add(new JsonObject { ["role"] = role, ["content"] = string.Empty });
                }
            }
        }
        else if (source["input"] is JsonArray input)
        {
            foreach (var node in input)
            {
                if (node is not JsonObject item) continue;
                var role = item["role"]?.GetValue<string>() ?? "user";
                var content = item["content"];
                if (content is JsonArray parts)
                {
                    var text = string.Join("\n", parts.OfType<JsonObject>()
                        .Select(p => p["text"]?.GetValue<string>() ?? string.Empty));
                    messages.Add(new JsonObject { ["role"] = role, ["content"] = text });
                }
                else if (content is JsonValue tv && tv.TryGetValue<string>(out var t))
                {
                    messages.Add(new JsonObject { ["role"] = role, ["content"] = t });
                }
            }
        }
        else if (source["input"] is JsonValue inputText && inputText.TryGetValue<string>(out var plain))
        {
            messages.Add(new JsonObject { ["role"] = "user", ["content"] = plain });
        }
        target["messages"] = messages;

        if (source["tools"] is JsonArray tools)
        {
            var converted = new JsonArray();
            foreach (var node in tools)
            {
                if (node is not JsonObject tool) continue;
                var name = tool["name"]?.GetValue<string>();
                if (string.IsNullOrEmpty(name)) continue;
                converted.Add(new JsonObject
                {
                    ["type"] = "function",
                    ["function"] = new JsonObject
                    {
                        ["name"] = name,
                        ["description"] = tool["description"]?.GetValue<string>() ?? string.Empty,
                        ["parameters"] = tool["input_schema"]?.DeepClone() ?? new JsonObject { ["type"] = "object" },
                    },
                });
            }
            target["tools"] = converted;
        }

        var maxTokens = source["max_tokens"]?.DeepClone()
                         ?? source["max_output_tokens"]?.DeepClone();
        if (maxTokens is not null) target["max_tokens"] = maxTokens;
        if (source["stop_sequences"] is JsonArray stops)
            target["stop"] = stops.DeepClone();

        return target;
    }

    private static JsonObject ToOpenAiResponses(JsonObject source)
    {
        var target = new JsonObject();
        CopyIfPresent(source, target, "model");
        CopyIfPresent(source, target, "temperature");
        CopyIfPresent(source, target, "top_p");
        CopyIfPresent(source, target, "stream");

        var input = new JsonArray();
        if (source["messages"] is JsonArray messages)
        {
            foreach (var node in messages)
            {
                if (node is not JsonObject msg) continue;
                var role = msg["role"]?.GetValue<string>() ?? "user";
                var content = msg["content"];
                if (content is JsonArray blocks)
                {
                    var text = string.Join("\n", blocks.OfType<JsonObject>()
                        .Where(b => b["type"]?.GetValue<string>() == "text")
                        .Select(b => b["text"]?.GetValue<string>() ?? string.Empty));
                    input.Add(new JsonObject { ["role"] = role, ["content"] = text });
                }
                else if (content is JsonValue tv && tv.TryGetValue<string>(out var t))
                {
                    input.Add(new JsonObject { ["role"] = role, ["content"] = t });
                }
            }
        }
        else if (source["input"] is JsonArray existing)
        {
            input = existing.DeepClone() as JsonArray ?? new JsonArray();
        }
        else if (source["input"] is JsonValue plain && plain.TryGetValue<string>(out var p))
        {
            input.Add(new JsonObject { ["role"] = "user", ["content"] = p });
        }
        target["input"] = input;

        if (source["tools"] is JsonArray tools)
        {
            var converted = new JsonArray();
            foreach (var node in tools)
            {
                if (node is not JsonObject tool) continue;
                var name = tool["name"]?.GetValue<string>()
                           ?? tool["function"]?["name"]?.GetValue<string>();
                if (string.IsNullOrEmpty(name)) continue;
                converted.Add(new JsonObject
                {
                    ["type"] = "function",
                    ["name"] = name,
                    ["description"] = tool["description"]?.GetValue<string>()
                                      ?? tool["function"]?["description"]?.GetValue<string>() ?? string.Empty,
                    ["parameters"] = tool["input_schema"]?.DeepClone()
                                     ?? tool["function"]?["parameters"]?.DeepClone()
                                     ?? new JsonObject { ["type"] = "object" },
                });
            }
            target["tools"] = converted;
        }

        var maxTokens = source["max_tokens"]?.DeepClone()
                         ?? source["max_output_tokens"]?.DeepClone();
        if (maxTokens is not null) target["max_output_tokens"] = maxTokens;

        return target;
    }

    // ---------------------------------------------------------------- response

    private static JsonObject ResponseToAnthropic(JsonObject source)
    {
        var target = new JsonObject
        {
            ["id"] = source["id"]?.GetValue<string>() ?? "msg_aipm",
            ["type"] = "message",
            ["role"] = "assistant",
            ["model"] = source["model"]?.GetValue<string>() ?? string.Empty,
            ["content"] = new JsonArray(),
            ["stop_reason"] = "end_turn",
            // O provedor OpenAI reporta prompt_tokens/completion_tokens; sem os
            // dois nomes o Claude Code recebia sempre 0 de consumo.
            ["usage"] = new JsonObject
            {
                ["input_tokens"] = UsageValue(source, "input_tokens", "prompt_tokens"),
                ["output_tokens"] = UsageValue(source, "output_tokens", "completion_tokens"),
            },
        };
        var content = target["content"] as JsonArray;
        if (source["choices"] is JsonArray choices && choices.FirstOrDefault() is JsonObject choice)
        {
            var message = choice["message"] as JsonObject;
            var text = message?["content"]?.GetValue<string>();
            if (!string.IsNullOrEmpty(text))
                content?.Add(new JsonObject { ["type"] = "text", ["text"] = text });
            if (message?["tool_calls"] is JsonArray calls)
            {
                foreach (var node in calls.OfType<JsonObject>())
                {
                    var fn = node["function"] as JsonObject;
                    content?.Add(new JsonObject
                    {
                        ["type"] = "tool_use",
                        ["id"] = node["id"]?.GetValue<string>() ?? Guid.NewGuid().ToString("N"),
                        ["name"] = fn?["name"]?.GetValue<string>() ?? string.Empty,
                        ["input"] = ParseJsonObject(fn?["arguments"]?.GetValue<string>() ?? "{}"),
                    });
                }
                target["stop_reason"] = "tool_use";
            }
        }
        else if (source["output"] is JsonArray output)
        {
            foreach (var node in output.OfType<JsonObject>())
            {
                if (node["type"]?.GetValue<string>() == "message"
                    && node["content"] is JsonArray parts)
                {
                    foreach (var part in parts.OfType<JsonObject>())
                    {
                        if (part["type"]?.GetValue<string>() == "output_text"
                            && part["text"]?.GetValue<string>() is { } text)
                            content?.Add(new JsonObject { ["type"] = "text", ["text"] = text });
                    }
                }
            }
        }
        return target;
    }

    private static JsonObject ResponseToOpenAiChat(JsonObject source)
    {
        var target = new JsonObject
        {
            ["id"] = source["id"]?.GetValue<string>() ?? "chatcmpl-aipm",
            ["object"] = "chat.completion",
            ["created"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            ["model"] = source["model"]?.GetValue<string>() ?? string.Empty,
            ["choices"] = new JsonArray(),
            ["usage"] = new JsonObject
            {
                ["prompt_tokens"] = UsageValue(source, "input_tokens"),
                ["completion_tokens"] = UsageValue(source, "output_tokens"),
                ["total_tokens"] = UsageValue(source, "input_tokens") + UsageValue(source, "output_tokens"),
            },
        };
        var choices = target["choices"] as JsonArray;
        var message = new JsonObject { ["role"] = "assistant", ["content"] = string.Empty };
        if (source["content"] is JsonArray blocks)
        {
            var text = string.Join("\n", blocks.OfType<JsonObject>()
                .Where(b => b["type"]?.GetValue<string>() == "text")
                .Select(b => b["text"]?.GetValue<string>() ?? string.Empty));
            message["content"] = text;
            var toolCalls = new JsonArray();
            foreach (var block in blocks.OfType<JsonObject>())
            {
                if (block["type"]?.GetValue<string>() != "tool_use") continue;
                toolCalls.Add(new JsonObject
                {
                    ["id"] = block["id"]?.GetValue<string>() ?? Guid.NewGuid().ToString("N"),
                    ["type"] = "function",
                    ["function"] = new JsonObject
                    {
                        ["name"] = block["name"]?.GetValue<string>() ?? string.Empty,
                        ["arguments"] = block["input"]?.ToJsonString() ?? "{}",
                    },
                });
            }
            if (toolCalls.Count > 0) message["tool_calls"] = toolCalls;
        }
        else if (source["output"] is JsonArray output)
        {
            var text = string.Join("\n", output.OfType<JsonObject>()
                .Where(o => o["type"]?.GetValue<string>() == "message")
                .SelectMany(o => (o["content"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
                .Where(p => p["type"]?.GetValue<string>() == "output_text")
                .Select(p => p["text"]?.GetValue<string>() ?? string.Empty));
            message["content"] = text;
        }
        choices?.Add(new JsonObject
        {
            ["index"] = 0,
            ["message"] = message,
            ["finish_reason"] = "stop",
        });
        return target;
    }

    private static JsonObject ResponseToOpenAiResponses(JsonObject source)
    {
        var target = new JsonObject
        {
            ["id"] = source["id"]?.GetValue<string>() ?? "resp_aipm",
            ["object"] = "response",
            ["model"] = source["model"]?.GetValue<string>() ?? string.Empty,
            ["status"] = "completed",
            ["output"] = new JsonArray(),
            // A origem pode ser uma resposta Anthropic (input_tokens) ou um
            // Chat Completions (prompt_tokens). Lendo só os nomes da Anthropic,
            // o /v1/responses devolvia 0/0 quando o provedor era OpenAI — e o
            // Codex usa esse número para acompanhar o contexto.
            ["usage"] = new JsonObject
            {
                ["input_tokens"] = UsageValue(source, "input_tokens", "prompt_tokens"),
                ["output_tokens"] = UsageValue(source, "output_tokens", "completion_tokens"),
                ["total_tokens"] = UsageValue(source, "input_tokens", "prompt_tokens")
                                + UsageValue(source, "output_tokens", "completion_tokens"),
            },
        };
        var output = target["output"] as JsonArray;
        if (source["content"] is JsonArray blocks)
        {
            var text = string.Join("\n", blocks.OfType<JsonObject>()
                .Where(b => b["type"]?.GetValue<string>() == "text")
                .Select(b => b["text"]?.GetValue<string>() ?? string.Empty));
            if (!string.IsNullOrEmpty(text))
                output?.Add(new JsonObject
                {
                    ["type"] = "message",
                    ["role"] = "assistant",
                    ["content"] = new JsonArray(new JsonObject { ["type"] = "output_text", ["text"] = text }),
                });
        }
        else if (source["choices"] is JsonArray choices && choices.FirstOrDefault() is JsonObject choice)
        {
            var text = choice["message"]?["content"]?.GetValue<string>() ?? string.Empty;
            if (!string.IsNullOrEmpty(text))
                output?.Add(new JsonObject
                {
                    ["type"] = "message",
                    ["role"] = "assistant",
                    ["content"] = new JsonArray(new JsonObject { ["type"] = "output_text", ["text"] = text }),
                });
        }
        return target;
    }

    // ------------------------------------------------------------------ helpers

    private static void CopyIfPresent(JsonObject source, JsonObject target, string key)
    {
        if (source[key] is not null) target[key] = source[key]!.DeepClone();
    }

    private static void AppendSystem(JsonObject target, JsonNode? content)
    {
        var text = content switch
        {
            JsonArray blocks => string.Join("\n", blocks.OfType<JsonObject>()
                .Where(b => b["type"]?.GetValue<string>() == "text")
                .Select(b => b["text"]?.GetValue<string>() ?? string.Empty)),
            JsonValue value when value.TryGetValue<string>(out var t) => t,
            _ => string.Empty,
        };
        if (string.IsNullOrWhiteSpace(text)) return;
        if (target["system"] is JsonArray existing)
            existing.Add(new JsonObject { ["type"] = "text", ["text"] = text });
        else
            target["system"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text });
    }

    private static JsonObject AnthropicMessage(string role, JsonArray blocks) =>
        new() { ["role"] = role, ["content"] = blocks };

    private static JsonArray ContentToAnthropicBlocks(JsonNode? content, bool assistant)
    {
        var blocks = new JsonArray();
        if (content is JsonArray parts)
        {
            foreach (var part in parts.OfType<JsonObject>())
            {
                var type = part["type"]?.GetValue<string>();
                if (type == "text" && part["text"]?.GetValue<string>() is { } blockText)
                    blocks.Add(new JsonObject { ["type"] = "text", ["text"] = blockText });
                else if (type == "input_text" && part["text"]?.GetValue<string>() is { } inputText)
                    blocks.Add(new JsonObject { ["type"] = "text", ["text"] = inputText });
                else if (type == "tool_result")
                    blocks.Add(new JsonObject
                    {
                        ["type"] = "tool_result",
                        ["tool_use_id"] = part["tool_use_id"]?.GetValue<string>() ?? string.Empty,
                        ["content"] = part["content"]?.DeepClone() ?? new JsonArray(),
                    });
            }
            return blocks;
        }
        if (content is JsonValue value && value.TryGetValue<string>(out var text) && !string.IsNullOrEmpty(text))
            blocks.Add(TextBlock(text));
        return blocks;
    }

    private static JsonObject TextBlock(string text) => new() { ["type"] = "text", ["text"] = text };

    private static JsonObject ParseJsonObject(string json)
    {
        try { return JsonNode.Parse(json) as JsonObject ?? new JsonObject(); }
        catch (JsonException) { return new JsonObject(); }
    }

    /// <summary>
    /// Lê o primeiro nome de campo de uso que existir. Cada protocolo usa um
    /// nome diferente para a mesma coisa (input_tokens × prompt_tokens).
    /// </summary>
    private static int UsageValue(JsonObject source, params string[] keys)
    {
        var usage = source["usage"] as JsonObject;
        if (usage is null) return 0;
        foreach (var key in keys)
            if (usage[key] is JsonValue value && value.TryGetValue<int>(out var number)) return number;
        return 0;
    }
}
