const { createInterface } = require('node:readline');
const { pathToFileURL } = require('node:url');

const codex = { provider: 'openai-codex', api: 'openai-codex-responses' };
const responses = { provider: 'openai', api: 'openai-responses' };
const other = { provider: 'anthropic', api: 'anthropic-messages' };
const state = new Map();
const commands = new Map();
const events = new Map();
let ctx, sessionId;
const thinking = { id: 'thought_level', category: 'thought_level', type: 'select', name: 'Thinking', currentValue: 'xhigh', options: [{ value: 'xhigh', name: 'xhigh' }] };
function options() {
    const currentValue = `${ctx.model.provider}/${ctx.model.id}`;
    return [{ id: 'model', category: 'model', type: 'select', name: 'Model', currentValue, options: [{ value: currentValue, name: 'Fixture' }] }, thinking];
}
async function run() {
    const { default: extension } = await import(pathToFileURL(process.env.VIBE_HARDER_PI_FAST_EXTENSION));
    const model = params => ({ ...(params.eligible === false ? other : (params.useResponses ? responses : codex)),
        id: params.astra ? 'gpt-6.3-astra' : 'fixture' });
    extension({
        getSettings: () => ({}),
        on: (name, handler) => events.set(name, handler),
        registerCommand: (name, command) => commands.set(name, command),
        appendEntry: (customType, data) => state.get(sessionId).push({ type: 'custom', customType, data })
    });
    for await (const line of createInterface({ input: process.stdin })) {
        const { id, method, params } = JSON.parse(line);
        let result;
        switch (method) {
            case 'initialize':
                result = { protocolVersion: 1, agentCapabilities: {}, authMethods: [] };
                break;
            case 'session/new':
            case 'session/load':
                sessionId = params.sessionId ?? 'chat';
                state.set(sessionId, state.get(sessionId) ?? []);
                ctx = { model: model(params),
                    sessionManager: { getBranch: () => state.get(sessionId), getSessionId: () => sessionId }, ui: { notify() {} } };
                await events.get('session_start')({}, ctx);
                console.log(JSON.stringify({ jsonrpc: '2.0', method: 'session/update', params: { sessionId, update: {
                    sessionUpdate: 'available_commands_update', availableCommands: [...commands.keys()].map(name => ({ name }))
                } } }));
                result = { sessionId, configOptions: options() };
                break;
            case 'session/set_model':
                ctx.model = model(params);
                await events.get('model_select')({ model: ctx.model }, ctx);
                console.log(JSON.stringify({ jsonrpc: '2.0', method: 'session/update', params: { sessionId, update: {
                    sessionUpdate: 'config_option_update', configOptions: options()
                } } }));
                result = {};
                break;
            case 'session/set_config_option':
                if (params.configId !== 'thought_level') throw Error('Speed was forwarded to pi-acp');
                thinking.currentValue = params.value;
                result = { configOptions: options() };
                break;
            case 'session/prompt': {
                const text = params.prompt[0].text;
                if (text.startsWith('/')) {
                    const match = /^\/(\S+)\s*(.*)$/.exec(text);
                    await commands.get(match[1]).handler(match[2], ctx);
                    result = { stopReason: 'end_turn' };
                } else {
                    await events.get('before_agent_start')({ messageType: 'user' }, ctx);
                    const payload = { reasoning: { effort: thinking.currentValue }, tools: [], input: [] };
                    result = await events.get('before_provider_request')({ payload }, ctx) ?? payload;
                    await events.get('agent_settled')({}, ctx);
                }
                break;
            }
            default: throw Error('Unexpected method ' + method);
        }
        console.log(JSON.stringify({ jsonrpc: '2.0', id, result }));
    }
}
run().catch(error => { console.error(error); process.exitCode = 1; });
