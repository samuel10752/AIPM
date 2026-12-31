using System.Text;
using System.Text.Json.Nodes;
using AIPM.Core.Entities;

namespace AIPM.Core.Protocol;

/// <summary>
/// Traduz frames SSE de streaming entre os protocolos, mantendo o estado da
/// mensagem em construção.
///
/// Um "frame" é um bloco de linhas separado por uma linha em branco, ex.:
///   event: content_block_delta
///   data: {"type":"content_block_delta",...}
///
/// O gateway cria uma instância por requisição e chama <see cref="TranslateFrame"/>
/// para cada frame recebido do provedor, escrevendo o que voltar ao cliente.
/// Quando origem e destino são o mesmo protocolo o frame passa intacto — é o
/// caminho que preserva os eventos nativos do provedor Anthropic.
/// </summary>
public sealed class SseStreamTranslator
{
    private readonly ProviderProtocol _from;
    private readonly ProviderProtocol _to;

    // Estado OpenAI -> Anthropic.
    private bool _anthropicStarted;
    private bool _anthropicStopped;
    private string _messageId = "msg_aipm";
    private string _model = string.Empty;
    private int _nextBlockIndex;
    private int _textBlockIndex = -1;
    private int? _inputTokens;
    private int? _outputTokens;
    private string _stopReason = "end_turn";
    private readonly Dictionary<int, int> _toolBlockByCallIndex = new();
    private readonly HashSet<int> _closedBlocks = new();

    // Estado Anthropic -> OpenAI.
    private bool _openAiStarted;
    private bool _openAiDone;
    private bool _openAiFinished;
    private readonly Dictionary<int, int> _openAiToolIndexByBlock = new();

    // Estado Anthropic -> OpenAI Responses (é o que o Codex consome: ele só
    // fala Responses, e sempre em streaming).
    private bool _respStarted;
    private bool _respCompleted;
    private int _respSeq;
    private string _respResponseId = "resp_aipm";
    private int _respOutputIndex;
    private int _textOutputIndex = -1;
    private bool _textClosed;
    private string _textItemId = "msg_aipm";
    private readonly StringBuilder _accumulatedText = new();
    private readonly Dictionary<int, ResponseTool> _responseTools = new();

    public SseStreamTranslator(ProviderProtocol from, ProviderProtocol to)
    {
        _from = from;
        _to = to;
    }

    /// <summary>Indica se a tradução é passagem direta (mesmo protocolo).</summary>
    public bool IsPassThrough => _from == _to
        || _from == ProviderProtocol.CustomHttp
        || _to == ProviderProtocol.CustomHttp;

    /// <summary>
    /// Traduz um frame recebido do provedor e devolve os frames a escrever no
    /// cliente (pode ser vazio, um, ou vários — um evento Anthropic pode virar
    /// dois frames, e um chunk OpenAI pode gerar abertura de blocos).
    /// </summary>
    public IReadOnlyList<string> TranslateFrame(string frame)
    {
        if (IsPassThrough) return new[] { frame };

        var (eventName, data) = ParseFrame(frame);
        if (data.Length == 0) return Array.Empty<string>();

        // Cliente é OpenAI Responses (Codex/ChatGPT): todo caminho passa por
        // eventos Anthropic antes de virar Responses, porque é o formato
        // intermediário que a partir daqui o tradutor já sabe produzir.
        if (_to == ProviderProtocol.OpenAiResponses)
        {
            var intermediate = _from == ProviderProtocol.AnthropicMessages
                ? new[] { frame }
                : OpenAiToAnthropic(eventName, data).ToArray();

            if (intermediate.Length == 0) return Array.Empty<string>();

            var translated = new List<string>();
            foreach (var item in intermediate)
            {
                var (innerEvent, innerData) = ParseFrame(item);
                translated.AddRange(AnthropicToResponses(innerEvent, innerData));
            }
            return translated;
        }

        return (_from, _to) switch
        {
            (ProviderProtocol.OpenAiChatCompletions, ProviderProtocol.AnthropicMessages)
                => OpenAiToAnthropic(eventName, data),
            (ProviderProtocol.OpenAiResponses, ProviderProtocol.AnthropicMessages)
                => OpenAiToAnthropic(eventName, data),
            (ProviderProtocol.AnthropicMessages, ProviderProtocol.OpenAiChatCompletions)
                => AnthropicToOpenAi(eventName, data),
            _ => new[] { frame },
        };
    }

    /// <summary>
    /// Chamado quando o stream termina (fim do corpo ou erro): garante que o
    /// cliente receba o encerramento no formato que ele espera.
    /// </summary>
    public IReadOnlyList<string> Complete()
    {
        if (IsPassThrough) return Array.Empty<string>();

        if (_to == ProviderProtocol.OpenAiResponses && _from != ProviderProtocol.OpenAiResponses)
        {
            if (!_respStarted || _respCompleted) return Array.Empty<string>();
            return CloseResponses();
        }

        if (_to == ProviderProtocol.AnthropicMessages && _from != ProviderProtocol.AnthropicMessages)
        {
            if (!_anthropicStarted) return Array.Empty<string>();
            if (_anthropicStopped) return Array.Empty<string>();
            return CloseAnthropic();
        }

        if (_to == ProviderProtocol.OpenAiChatCompletions && _from == ProviderProtocol.AnthropicMessages)
        {
            if (_openAiDone) return Array.Empty<string>();
            _openAiDone = true;
            var tail = new List<string>();
            if (!_openAiStarted) return tail;
            if (!_openAiFinished)
            {
                _openAiFinished = true;
                tail.Add(OpenAiFinish("stop"));
            }
            tail.Add("data: [DONE]\n\n");
            return tail;
        }

        return Array.Empty<string>();
    }

    // ------------------------------------------------------- OpenAI -> Anthropic

    private List<string> OpenAiToAnthropic(string eventName, string data)
    {
        if (data == "[DONE]") return !_anthropicStopped && _anthropicStarted ? CloseAnthropic().ToList() : new List<string>();

        if (!TryParse(data, out var root)) return new List<string>();

        if (root["model"]?.GetValue<string>() is { Length: > 0 } model) _model = model;
        if (root["id"]?.GetValue<string>() is { Length: > 0 } id) _messageId = id;
        if (root["usage"] is JsonObject usage)
        {
            _inputTokens ??= ReadInt(usage, "prompt_tokens") ?? ReadInt(usage, "input_tokens");
            _outputTokens = ReadInt(usage, "completion_tokens") ?? ReadInt(usage, "output_tokens") ?? _outputTokens;
        }

        var frames = new List<string>();
        EnsureAnthropicStarted(frames);

        // Formato Chat Completions: choices[0].delta. Formato Responses: event=response.output_text.delta.
        if (root["choices"] is JsonArray choices && choices.Count > 0 && choices[0] is JsonObject choice)
        {
            if (choice["delta"] is JsonObject delta)
            {
                if (delta["content"]?.GetValue<string>() is { Length: > 0 } text)
                    AppendText(frames, text);

                if (delta["tool_calls"] is JsonArray toolCalls)
                {
                    foreach (var node in toolCalls.OfType<JsonObject>())
                        AppendToolCall(frames, node);
                }
            }

            if (choice["finish_reason"]?.GetValue<string>() is { Length: > 0 } finish)
            {
                _stopReason = MapFinishToAnthropic(finish);
                CloseAllBlocks(frames);
                frames.AddRange(CloseAnthropic());
            }
            return frames;
        }

        switch (eventName)
        {
            case "response.output_text.delta":
                if (root["delta"]?.GetValue<string>() is { Length: > 0 } outputText) AppendText(frames, outputText);
                break;
            case "response.completed":
            case "response.done":
                CloseAllBlocks(frames);
                frames.AddRange(CloseAnthropic());
                break;
            case "response.output_item.added":
                if (root["item"] is JsonObject item && item["type"]?.GetValue<string>() == "function_call")
                {
                    AppendToolCall(frames, new JsonObject
                    {
                        ["index"] = _nextBlockIndex,
                        ["id"] = item["call_id"]?.GetValue<string>() ?? item["id"]?.GetValue<string>(),
                        ["function"] = new JsonObject { ["name"] = item["name"]?.GetValue<string>() ?? string.Empty },
                    });
                }
                break;
            case "response.function_call_arguments.delta":
                if (root["delta"]?.GetValue<string>() is { Length: > 0 } partial
                    && _toolBlockByCallIndex.Count > 0)
                {
                    var index = _toolBlockByCallIndex[_toolBlockByCallIndex.Keys.Max()];
                    frames.Add(AnthropicFrame("content_block_delta", new JsonObject
                    {
                        ["type"] = "content_block_delta",
                        ["index"] = index,
                        ["delta"] = new JsonObject { ["type"] = "input_json_delta", ["partial_json"] = partial },
                    }));
                }
                break;
        }

        return frames;
    }

    private void EnsureAnthropicStarted(List<string> frames)
    {
        if (_anthropicStarted) return;
        _anthropicStarted = true;
        frames.Add(AnthropicFrame("message_start", new JsonObject
        {
            ["type"] = "message_start",
            ["message"] = new JsonObject
            {
                ["id"] = _messageId,
                ["type"] = "message",
                ["role"] = "assistant",
                ["model"] = _model,
                ["content"] = new JsonArray(),
                ["stop_reason"] = null,
                ["stop_sequence"] = null,
                ["usage"] = new JsonObject { ["input_tokens"] = _inputTokens ?? 0, ["output_tokens"] = 0 },
            },
        }));
    }

    private void AppendText(List<string> frames, string text)
    {
        if (_textBlockIndex < 0)
        {
            _textBlockIndex = _nextBlockIndex++;
            frames.Add(AnthropicFrame("content_block_start", new JsonObject
            {
                ["type"] = "content_block_start",
                ["index"] = _textBlockIndex,
                ["content_block"] = new JsonObject { ["type"] = "text", ["text"] = string.Empty },
            }));
        }
        frames.Add(AnthropicFrame("content_block_delta", new JsonObject
        {
            ["type"] = "content_block_delta",
            ["index"] = _textBlockIndex,
            ["delta"] = new JsonObject { ["type"] = "text_delta", ["text"] = text },
        }));
    }

    private void AppendToolCall(List<string> frames, JsonObject delta)
    {
        var callIndex = ReadInt(delta, "index") ?? _toolBlockByCallIndex.Count;
        var function = delta["function"] as JsonObject;
        var name = function?["name"]?.GetValue<string>();
        var arguments = function?["arguments"]?.GetValue<string>();

        if (!_toolBlockByCallIndex.TryGetValue(callIndex, out var blockIndex))
        {
            // Fecha o bloco de texto em aberto: a mensagem Anthropic não pode
            // intercalar texto e ferramenta no mesmo bloco.
            if (_textBlockIndex >= 0 && _closedBlocks.Add(_textBlockIndex))
                frames.Add(AnthropicFrame("content_block_stop", new JsonObject
                {
                    ["type"] = "content_block_stop",
                    ["index"] = _textBlockIndex,
                }));

            blockIndex = _nextBlockIndex++;
            _toolBlockByCallIndex[callIndex] = blockIndex;
            _stopReason = "tool_use";
            frames.Add(AnthropicFrame("content_block_start", new JsonObject
            {
                ["type"] = "content_block_start",
                ["index"] = blockIndex,
                ["content_block"] = new JsonObject
                {
                    ["type"] = "tool_use",
                    ["id"] = delta["id"]?.GetValue<string>() ?? $"toolu_{blockIndex}",
                    ["name"] = name ?? string.Empty,
                    ["input"] = new JsonObject(),
                },
            }));
        }

        if (!string.IsNullOrEmpty(arguments))
        {
            frames.Add(AnthropicFrame("content_block_delta", new JsonObject
            {
                ["type"] = "content_block_delta",
                ["index"] = blockIndex,
                ["delta"] = new JsonObject { ["type"] = "input_json_delta", ["partial_json"] = arguments },
            }));
        }
    }

    private void CloseAllBlocks(List<string> frames)
    {
        foreach (var index in _toolBlockByCallIndex.Values.Concat(new[] { _textBlockIndex }))
        {
            if (index < 0 || !_closedBlocks.Add(index)) continue;
            frames.Add(AnthropicFrame("content_block_stop", new JsonObject
            {
                ["type"] = "content_block_stop",
                ["index"] = index,
            }));
        }
    }

    private List<string> CloseAnthropic()
    {
        _anthropicStopped = true;
        return new List<string>
        {
            AnthropicFrame("message_delta", new JsonObject
            {
                ["type"] = "message_delta",
                ["delta"] = new JsonObject { ["stop_reason"] = _stopReason, ["stop_sequence"] = null },
                ["usage"] = new JsonObject { ["input_tokens"] = _inputTokens ?? 0, ["output_tokens"] = _outputTokens ?? 0 },
            }),
            AnthropicFrame("message_stop", new JsonObject { ["type"] = "message_stop" }),
        };
    }

    // ------------------------------------------------------- Anthropic -> OpenAI

    private List<string> AnthropicToOpenAi(string eventName, string data)
    {
        if (!TryParse(data, out var root)) return new List<string>();
        var type = root["type"]?.GetValue<string>() ?? eventName;
        var frames = new List<string>();

        switch (type)
        {
            case "message_start":
                _openAiStarted = true;
                var message = root["message"] as JsonObject;
                _model = message?["model"]?.GetValue<string>() ?? _model;
                frames.Add(OpenAiDelta(new JsonObject { ["role"] = "assistant", ["content"] = string.Empty }));
                break;

            case "content_block_start":
                _openAiStarted = true;
                var blockIndex = ReadInt(root, "index") ?? 0;
                var block = root["content_block"] as JsonObject;
                if (block?["type"]?.GetValue<string>() == "tool_use")
                {
                    var toolIndex = _openAiToolIndexByBlock.Count;
                    _openAiToolIndexByBlock[blockIndex] = toolIndex;
                    frames.Add(OpenAiDelta(new JsonObject
                    {
                        ["tool_calls"] = new JsonArray(new JsonObject
                        {
                            ["index"] = toolIndex,
                            ["id"] = block["id"]?.GetValue<string>() ?? $"call_{toolIndex}",
                            ["type"] = "function",
                            ["function"] = new JsonObject
                            {
                                ["name"] = block["name"]?.GetValue<string>() ?? string.Empty,
                                ["arguments"] = string.Empty,
                            },
                        }),
                    }));
                }
                else if (block?["text"]?.GetValue<string>() is { Length: > 0 } initial)
                {
                    frames.Add(OpenAiDelta(new JsonObject { ["content"] = initial }));
                }
                break;

            case "content_block_delta":
                _openAiStarted = true;
                var deltaIndex = ReadInt(root, "index") ?? 0;
                var delta = root["delta"] as JsonObject;
                if (delta?["type"]?.GetValue<string>() == "input_json_delta")
                {
                    if (_openAiToolIndexByBlock.TryGetValue(deltaIndex, out var toolIndex))
                    {
                        frames.Add(OpenAiDelta(new JsonObject
                        {
                            ["tool_calls"] = new JsonArray(new JsonObject
                            {
                                ["index"] = toolIndex,
                                ["function"] = new JsonObject
                                {
                                    ["arguments"] = delta["partial_json"]?.GetValue<string>() ?? string.Empty,
                                },
                            }),
                        }));
                    }
                }
                else if (delta?["text"]?.GetValue<string>() is { Length: > 0 } text)
                {
                    frames.Add(OpenAiDelta(new JsonObject { ["content"] = text }));
                }
                break;

            case "message_delta":
                var stop = root["delta"]?["stop_reason"]?.GetValue<string>();
                if (!string.IsNullOrEmpty(stop))
                {
                    _openAiFinished = true;
                    frames.Add(OpenAiFinish(MapAnthropicToFinish(stop)));
                }
                break;

            case "message_stop":
                if (!_openAiDone)
                {
                    _openAiDone = true;
                    // Provedor que fecha sem mandar message_delta: o cliente OpenAI
                    // ainda precisa de um chunk com finish_reason antes do [DONE].
                    if (!_openAiFinished)
                    {
                        _openAiFinished = true;
                        frames.Add(OpenAiFinish("stop"));
                    }
                    frames.Add(OpenAiFrame(new JsonObject { ["choices"] = new JsonArray() }));
                    frames.Add("data: [DONE]\n\n");
                }
                break;
        }

        return frames;
    }

    private string OpenAiDelta(JsonObject delta)
    {
        if (!_openAiStarted) _openAiStarted = true;
        return OpenAiFrame(new JsonObject
        {
            ["id"] = _messageId,
            ["object"] = "chat.completion.chunk",
            ["model"] = _model,
            ["choices"] = new JsonArray(new JsonObject
            {
                ["index"] = 0,
                ["delta"] = delta,
                ["finish_reason"] = null,
            }),
        });
    }

    private string OpenAiFinish(string reason) => OpenAiFrame(new JsonObject
    {
        ["id"] = _messageId,
        ["object"] = "chat.completion.chunk",
        ["model"] = _model,
        ["choices"] = new JsonArray(new JsonObject
        {
            ["index"] = 0,
            ["delta"] = new JsonObject(),
            ["finish_reason"] = reason,
        }),
    });

    // ------------------------------------------------- Anthropic -> Responses

    /// <summary>
    /// Traduz um evento Anthropic para o formato de streaming da API Responses.
    /// O Codex (extensão do ChatGPT) só entende este formato, e só em streaming:
    /// sem ele a extensão conecta, começa a ler e cai com
    /// "stream disconnected before completion".
    /// </summary>
    private List<string> AnthropicToResponses(string eventName, string data)
    {
        if (!TryParse(data, out var root)) return new List<string>();

        var type = root["type"]?.GetValue<string>() ?? eventName;
        var frames = new List<string>();

        switch (type)
        {
            case "message_start":
            {
                var message = root["message"] as JsonObject;
                if (message?["id"]?.GetValue<string>() is { Length: > 0 } id)
                {
                    _respResponseId = "resp_" + id;
                    _textItemId = id;
                }
                if (message?["model"]?.GetValue<string>() is { Length: > 0 } model) _model = model;
                ReadUsage(message?["usage"] as JsonObject);
                EnsureResponsesStarted(frames);
                break;
            }

            case "content_block_start":
            {
                EnsureResponsesStarted(frames);
                var blockIndex = ReadInt(root, "index") ?? 0;
                var block = root["content_block"] as JsonObject;

                if (block?["type"]?.GetValue<string>() == "tool_use")
                {
                    CloseTextItem(frames);

                    var tool = new ResponseTool(
                        block["id"]?.GetValue<string>() ?? $"call_{blockIndex}",
                        block["name"]?.GetValue<string>() ?? string.Empty,
                        _respOutputIndex++);
                    _responseTools[blockIndex] = tool;

                    frames.Add(ResponsesFrame("response.output_item.added", new JsonObject
                    {
                        ["output_index"] = tool.OutputIndex,
                        ["item"] = new JsonObject
                        {
                            ["id"] = tool.CallId,
                            ["type"] = "function_call",
                            ["status"] = "in_progress",
                            ["call_id"] = tool.CallId,
                            ["name"] = tool.Name,
                            ["arguments"] = string.Empty,
                        },
                    }));
                }
                else if (block?["text"]?.GetValue<string>() is { Length: > 0 } initial)
                {
                    AppendResponseText(frames, initial);
                }
                break;
            }

            case "content_block_delta":
            {
                EnsureResponsesStarted(frames);
                var blockIndex = ReadInt(root, "index") ?? 0;
                var delta = root["delta"] as JsonObject;

                if (delta?["type"]?.GetValue<string>() == "input_json_delta"
                    && _responseTools.TryGetValue(blockIndex, out var tool))
                {
                    var partial = delta["partial_json"]?.GetValue<string>() ?? string.Empty;
                    tool.Arguments.Append(partial);
                    frames.Add(ResponsesFrame("response.function_call_arguments.delta", new JsonObject
                    {
                        ["item_id"] = tool.CallId,
                        ["output_index"] = tool.OutputIndex,
                        ["delta"] = partial,
                    }));
                }
                else if (delta?["text"]?.GetValue<string>() is { Length: > 0 } text)
                {
                    AppendResponseText(frames, text);
                }
                break;
            }

            case "content_block_stop":
            {
                var blockIndex = ReadInt(root, "index") ?? 0;
                if (_responseTools.TryGetValue(blockIndex, out var tool))
                {
                    frames.Add(ResponsesFrame("response.function_call_arguments.done", new JsonObject
                    {
                        ["item_id"] = tool.CallId,
                        ["output_index"] = tool.OutputIndex,
                        ["arguments"] = tool.Arguments.ToString(),
                    }));
                    frames.Add(ResponsesFrame("response.output_item.done", new JsonObject
                    {
                        ["output_index"] = tool.OutputIndex,
                        ["item"] = tool.ToItem("completed"),
                    }));
                }
                else if (blockIndex == _textOutputIndex)
                {
                    CloseTextItem(frames);
                }
                break;
            }

            case "message_delta":
                ReadUsage(root["usage"] as JsonObject);
                _stopReason = root["delta"]?["stop_reason"]?.GetValue<string>() ?? _stopReason;
                break;

            case "message_stop":
                frames.AddRange(CloseResponses());
                break;
        }

        return frames;
    }

    private void ReadUsage(JsonObject? usage)
    {
        if (usage is null) return;
        _inputTokens = ReadInt(usage, "input_tokens") ?? _inputTokens;
        _outputTokens = ReadInt(usage, "output_tokens") ?? _outputTokens;
    }

    private void EnsureResponsesStarted(List<string> frames)
    {
        if (_respStarted) return;
        _respStarted = true;

        frames.Add(ResponsesFrame("response.created", new JsonObject
        {
            ["response"] = ResponseObject("in_progress", null),
        }));
        frames.Add(ResponsesFrame("response.in_progress", new JsonObject
        {
            ["response"] = ResponseObject("in_progress", null),
        }));
    }

    private void AppendResponseText(List<string> frames, string text)
    {
        if (_textOutputIndex < 0)
        {
            _textOutputIndex = _respOutputIndex++;

            frames.Add(ResponsesFrame("response.output_item.added", new JsonObject
            {
                ["output_index"] = _textOutputIndex,
                ["item"] = new JsonObject
                {
                    ["id"] = _textItemId,
                    ["type"] = "message",
                    ["status"] = "in_progress",
                    ["role"] = "assistant",
                    ["content"] = new JsonArray(),
                },
            }));
            frames.Add(ResponsesFrame("response.content_part.added", new JsonObject
            {
                ["item_id"] = _textItemId,
                ["output_index"] = _textOutputIndex,
                ["content_index"] = 0,
                ["part"] = new JsonObject { ["type"] = "output_text", ["text"] = string.Empty, ["annotations"] = new JsonArray() },
            }));
        }

        _accumulatedText.Append(text);
        frames.Add(ResponsesFrame("response.output_text.delta", new JsonObject
        {
            ["item_id"] = _textItemId,
            ["output_index"] = _textOutputIndex,
            ["content_index"] = 0,
            ["delta"] = text,
        }));
    }

    private void CloseTextItem(List<string> frames)
    {
        if (_textOutputIndex < 0 || _textClosed) return;
        _textClosed = true;

        var fullText = _accumulatedText.ToString();
        frames.Add(ResponsesFrame("response.output_text.done", new JsonObject
        {
            ["item_id"] = _textItemId,
            ["output_index"] = _textOutputIndex,
            ["content_index"] = 0,
            ["text"] = fullText,
        }));
        frames.Add(ResponsesFrame("response.content_part.done", new JsonObject
        {
            ["item_id"] = _textItemId,
            ["output_index"] = _textOutputIndex,
            ["content_index"] = 0,
            ["part"] = new JsonObject { ["type"] = "output_text", ["text"] = fullText, ["annotations"] = new JsonArray() },
        }));
        frames.Add(ResponsesFrame("response.output_item.done", new JsonObject
        {
            ["output_index"] = _textOutputIndex,
            ["item"] = TextItem("completed"),
        }));
    }

    /// <summary>Fecha o que estiver aberto e emite `response.completed`.</summary>
    private List<string> CloseResponses()
    {
        var frames = new List<string>();
        if (_respCompleted) return frames;
        _respCompleted = true;

        CloseTextItem(frames);
        foreach (var tool in _responseTools.Values)
        {
            if (tool.Closed) continue;
            tool.Closed = true;
            frames.Add(ResponsesFrame("response.output_item.done", new JsonObject
            {
                ["output_index"] = tool.OutputIndex,
                ["item"] = tool.ToItem("completed"),
            }));
        }

        frames.Add(ResponsesFrame("response.completed", new JsonObject
        {
            ["response"] = ResponseObject("completed", BuildOutput()),
        }));
        return frames;
    }

    private JsonArray BuildOutput()
    {
        var items = new List<(int Index, JsonObject Item)>();
        if (_textOutputIndex >= 0) items.Add((_textOutputIndex, TextItem("completed")));
        foreach (var tool in _responseTools.Values) items.Add((tool.OutputIndex, tool.ToItem("completed")));
        return new JsonArray(items.OrderBy(i => i.Index).Select(i => (JsonNode)i.Item).ToArray());
    }

    private JsonObject TextItem(string status) => new()
    {
        ["id"] = _textItemId,
        ["type"] = "message",
        ["status"] = status,
        ["role"] = "assistant",
        ["content"] = new JsonArray(new JsonObject
        {
            ["type"] = "output_text",
            ["text"] = _accumulatedText.ToString(),
            ["annotations"] = new JsonArray(),
        }),
    };

    private JsonObject ResponseObject(string status, JsonArray? output) => new()
    {
        ["id"] = _respResponseId,
        ["object"] = "response",
        ["created_at"] = 0,
        ["status"] = status,
        ["model"] = _model,
        ["output"] = output ?? new JsonArray(),
        ["usage"] = status == "completed"
            ? new JsonObject
            {
                ["input_tokens"] = _inputTokens ?? 0,
                ["input_tokens_details"] = new JsonObject { ["cached_tokens"] = 0 },
                ["output_tokens"] = _outputTokens ?? 0,
                ["output_tokens_details"] = new JsonObject { ["reasoning_tokens"] = 0 },
                ["total_tokens"] = (_inputTokens ?? 0) + (_outputTokens ?? 0),
            }
            : null,
    };

    private string ResponsesFrame(string eventName, JsonObject payload)
    {
        payload["type"] = eventName;
        payload["sequence_number"] = _respSeq++;
        return $"event: {eventName}\ndata: {payload.ToJsonString()}\n\n";
    }

    /// <summary>Chamada de ferramenta em construção (Anthropic tool_use → function_call).</summary>
    private sealed class ResponseTool
    {
        public ResponseTool(string callId, string name, int outputIndex)
        {
            CallId = callId;
            Name = name;
            OutputIndex = outputIndex;
        }

        public string CallId { get; }
        public string Name { get; }
        public int OutputIndex { get; }
        public StringBuilder Arguments { get; } = new();
        public bool Closed { get; set; }

        public JsonObject ToItem(string status) => new()
        {
            ["id"] = CallId,
            ["type"] = "function_call",
            ["status"] = status,
            ["call_id"] = CallId,
            ["name"] = Name,
            ["arguments"] = Arguments.ToString(),
        };
    }

    private static string OpenAiFrame(JsonObject payload) => $"data: {payload.ToJsonString()}\n\n";

    private static string AnthropicFrame(string eventName, JsonObject payload)
        => $"event: {eventName}\ndata: {payload.ToJsonString()}\n\n";

    // ------------------------------------------------------------------ helpers

    private static string MapFinishToAnthropic(string finish) => finish switch
    {
        "length" => "max_tokens",
        "tool_calls" => "tool_use",
        "function_call" => "tool_use",
        "content_filter" => "end_turn",
        _ => "end_turn",
    };

    private static string MapAnthropicToFinish(string stop) => stop switch
    {
        "max_tokens" => "length",
        "tool_use" => "tool_calls",
        _ => "stop",
    };

    private static (string Event, string Data) ParseFrame(string frame)
    {
        string eventName = string.Empty;
        var data = new StringBuilder();
        foreach (var rawLine in frame.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r');
            if (line.StartsWith("event:", StringComparison.Ordinal))
                eventName = line[6..].Trim();
            else if (line.StartsWith("data:", StringComparison.Ordinal))
            {
                if (data.Length > 0) data.Append('\n');
                data.Append(line[5..].Trim());
            }
        }
        return (eventName, data.ToString());
    }

    private static bool TryParse(string data, out JsonObject root)
    {
        root = new JsonObject();
        if (string.IsNullOrWhiteSpace(data) || data == "[DONE]") return false;
        try
        {
            if (JsonNode.Parse(data) is JsonObject obj) { root = obj; return true; }
        }
        catch { /* frame parcial: ignora */ }
        return false;
    }

    private static int? ReadInt(JsonObject node, string key)
        => node[key] is JsonValue value && value.TryGetValue<int>(out var number) ? number : null;
}
