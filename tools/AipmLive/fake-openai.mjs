// Provedor OpenAI Chat Completions falso, para validar a tradução do gateway
// sem gastar crédito. Responde JSON normal e SSE, com tool_call opcional.
import { createServer } from 'node:http';

const PORT = Number(process.argv[2] ?? 8899);

function readBody(req) {
  return new Promise((resolve) => {
    let data = '';
    req.on('data', (c) => (data += c));
    req.on('end', () => resolve(data));
  });
}

const server = createServer(async (req, res) => {
  const url = new URL(req.url, `http://127.0.0.1:${PORT}`);

  if (req.method === 'GET' && url.pathname.endsWith('/v1/models')) {
    res.writeHead(200, { 'content-type': 'application/json' });
    res.end(JSON.stringify({ data: [{ id: 'fake-model', object: 'model' }] }));
    return;
  }

  if (req.method !== 'POST' || !url.pathname.endsWith('/v1/chat/completions')) {
    res.writeHead(404, { 'content-type': 'application/json' });
    res.end('{"error":"rota nao encontrada"}');
    return;
  }

  const raw = await readBody(req);
  let body = {};
  try { body = JSON.parse(raw); } catch { /* ignora */ }

  const auth = req.headers.authorization ?? '';
  if (!auth.toLowerCase().startsWith('bearer ') || auth.length < 10) {
    res.writeHead(401, { 'content-type': 'application/json' });
    res.end('{"error":{"message":"chave ausente"}}');
    return;
  }

  // Prova que a ida foi traduzida: o corpo precisa ser OpenAI, não Anthropic.
  const messages = Array.isArray(body.messages) ? body.messages : [];
  const anthropicShaped = Array.isArray(body.system) || messages.some((m) => Array.isArray(m.content));
  if (anthropicShaped) {
    res.writeHead(400, { 'content-type': 'application/json' });
    res.end(JSON.stringify({
      error: { message: 'corpo nao e OpenAI: system/messages vieram no formato Anthropic', type: 'invalid_request_error' },
    }));
    return;
  }

  const userText = messages.filter((m) => m.role === 'user').map((m) => String(m.content)).join(' | ');
  const wantsTool = /tool/i.test(userText);
  const reply = `eco: ${userText}`;

  if (body.stream) {
    res.writeHead(200, { 'content-type': 'text/event-stream', 'cache-control': 'no-cache' });
    const send = (obj) => res.write(`data: ${JSON.stringify(obj)}\n\n`);
    const base = { id: 'chatcmpl-fake', object: 'chat.completion.chunk', model: body.model ?? 'fake-model' };

    if (wantsTool) {
      send({ ...base, choices: [{ index: 0, delta: { tool_calls: [{ index: 0, id: 'call_fake', type: 'function', function: { name: 'Read', arguments: '' } }] } }] });
      send({ ...base, choices: [{ index: 0, delta: { tool_calls: [{ index: 0, function: { arguments: '{"path":"a.txt"}' } }] } }] });
      send({ ...base, choices: [{ index: 0, delta: {}, finish_reason: 'tool_calls' }] });
    } else {
      for (const piece of ['eco: ', userText]) {
        send({ ...base, choices: [{ index: 0, delta: { content: piece } }] });
      }
      send({ ...base, choices: [{ index: 0, delta: {}, finish_reason: 'stop' }] });
    }
    res.write('data: [DONE]\n\n');
    res.end();
    return;
  }

  const message = wantsTool
    ? { role: 'assistant', content: null, tool_calls: [{ id: 'call_fake', type: 'function', function: { name: 'Read', arguments: '{"path":"a.txt"}' } }] }
    : { role: 'assistant', content: reply };

  res.writeHead(200, { 'content-type': 'application/json' });
  res.end(JSON.stringify({
    id: 'chatcmpl-fake',
    object: 'chat.completion',
    model: body.model ?? 'fake-model',
    choices: [{ index: 0, message, finish_reason: wantsTool ? 'tool_calls' : 'stop' }],
    usage: { prompt_tokens: 11, completion_tokens: 7, total_tokens: 18 },
  }));
});

server.listen(PORT, '127.0.0.1', () => {
  console.log(`fake-openai ouvindo em http://127.0.0.1:${PORT}/v1`);
});
