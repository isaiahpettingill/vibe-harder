const { spawn } = require('node:child_process');
const { createHmac, randomBytes } = require('node:crypto');
const fs = require('node:fs');
const http = require('node:http');
const os = require('node:os');
const path = require('node:path');
const { createInterface } = require('node:readline');
const { Readable } = require('node:stream');
const { pipeline } = require('node:stream/promises');

const configId = 'fast-mode';
const command = { name: 'fast', description: 'Set or check OpenAI priority speed: on, off, status' };
const sessionStarts = new Set(['session/new', 'session/load', 'session/resume', 'session/fork']);
const adapter = (process.env.PATH ?? '').split(path.delimiter)
    .filter(bin => path.isAbsolute(bin) && path.basename(bin) === '.bin')
    .map(bin => path.resolve(bin, '../pi-acp/dist/index.js')).find(fs.existsSync);

function launch() {
    if (!adapter) { console.error('Could not find the managed pi-acp package.'); process.exitCode = 1; return; }
    const env = { ...process.env };
    let directory, token;
    try {
        const extension = path.join(__dirname, 'pi-fast-extension.mjs');
        fs.accessSync(extension, fs.constants.R_OK);
        directory = fs.mkdtempSync(path.join(os.tmpdir(), 'vh-pi-fast-'));
        const win = process.platform === 'win32';
        const wrapper = path.join(directory, win ? 'pi.cmd' : 'pi');
        fs.writeFileSync(wrapper, win
            ? '@echo off\r\n"%VIBE_HARDER_REAL_PI%" --extension "%VIBE_HARDER_PI_FAST_EXTENSION%" %*\r\n'
            : '#!/bin/sh\nexec "$VIBE_HARDER_REAL_PI" --extension "$VIBE_HARDER_PI_FAST_EXTENSION" "$@"\n', { mode: 0o700 });
        token = randomBytes(24).toString('base64url');
        env.VIBE_HARDER_REAL_PI = env.PI_ACP_PI_COMMAND || (win ? 'pi.cmd' : 'pi');
        env.PI_ACP_PI_COMMAND = wrapper;
        env.VIBE_HARDER_PI_FAST_EXTENSION = extension;
        env.VIBE_HARDER_PI_FAST_STATE = directory;
        env.VIBE_HARDER_PI_FAST_TOKEN = token;
    } catch (error) {
        console.error('Pi Fast mode unavailable: ' + error.message);
    }
    const child = spawn(process.execPath, [adapter, ...process.argv.slice(2)], {
        env, stdio: token ? ['pipe', 'pipe', 'inherit'] : 'inherit'
    });
    for (const signal of ['SIGINT', 'SIGTERM']) process.on(signal, () => child.kill(signal));
    child.on('error', error => { console.error(error.message); process.exitCode = 1; });
    child.on('close', code => {
        process.exitCode = code ?? 1;
        if (directory) try { fs.rmSync(directory, { recursive: true, force: true }); } catch { /* Best effort. */ }
    });
    if (token) relay(child, directory, token);
}

function control(port, token, args) {
    return new Promise((resolve, reject) => {
        const req = http.request({ host: '127.0.0.1', port, agent: false, method: 'POST', path: '/' + encodeURIComponent(args),
            headers: { authorization: `Bearer ${token}`, 'x-vh-deadline': String(Date.now() + 5000) }, signal: AbortSignal.timeout(5000) }, res => {
            let data = '';
            res.setEncoding('utf8');
            res.on('data', chunk => { data += chunk; });
            res.on('error', reject);
            res.on('end', () => {
                if (res.statusCode !== 200) return reject(new Error('Pi did not accept the speed request.'));
                try { resolve(JSON.parse(data)); } catch (error) { reject(error); }
            });
        });
        req.on('error', reject);
        req.end();
    });
}

function relay(child, stateDirectory, token) {
    const pending = new Map();
    const sessions = new Map();
    const emit = packet => process.stdout.write(JSON.stringify(packet) + '\n');
    const update = (sessionId, update) => emit({ jsonrpc: '2.0', method: 'session/update', params: { sessionId, update } });
    const reply = (id, result) => emit({ jsonrpc: '2.0', id, result });
    const error = (id, code, message) => emit({ jsonrpc: '2.0', id, error: { code, message } });
    function readState(sessionId) {
        if (typeof sessionId !== 'string' || !/^[\w-]+$/.test(sessionId)) return;
        try {
            const state = JSON.parse(fs.readFileSync(path.join(stateDirectory, sessionId), 'utf8'));
            if (Number.isInteger(state.port) && state.port > 0 && state.port <= 65535) return state;
        } catch { /* A Pi without the extension still works normally. */ }
    }
    function decorate(sessionId, options) {
        if (options.some(option => option.id === configId)) return options;
        const state = readState(sessionId);
        const model = options.find(option => option.category === 'model' || option.id === 'model')?.currentValue;
        if (!state?.supported || !/^(openai-codex|openai)\//.test(model ?? '')) return options;
        return [...options, {
            id: configId, name: 'Speed', category: 'speed', type: 'select', currentValue: state.enabled ? 'on' : 'off',
            options: [{ value: 'off', name: 'Standard' }, { value: 'on', name: 'Fast' }]
        }];
    }
    const selection = options => options?.find(option => option.id === configId)?.currentValue;
    async function incoming(packet) {
        const params = packet?.params;
        const sessionId = params?.sessionId;
        const options = sessions.get(sessionId);
        const blocks = Array.isArray(params?.prompt) ? params.prompt : [];
        const slash = blocks.find(block => block?.type === 'text' && typeof block.text === 'string' && /^\/fast(?:\s|$)/.test(block.text.trim()));
        const state = readState(sessionId);
        if (slash && ['session/prompt', '_session/steering'].includes(packet.method) && (!options || !state)) {
            error(packet.id, -32602, 'Pi Fast mode is unavailable for this session.');
            return false;
        }
        if (sessionStarts.has(packet?.method) || packet?.method === 'session/set_config_option' ||
            packet?.method === 'session/set_model' || packet?.method === 'session/set_mode') pending.set(packet.id, sessionId ?? null);
        if (!options || options.some(option => option.id === configId)) return packet;
        const credential = () => createHmac('sha256', token).update(sessionId).digest('base64url');
        if (packet.method === 'session/set_config_option' && params.configId === configId) {
            if (!['on', 'off'].includes(params.value) || selection(decorate(sessionId, options)) === undefined)
                error(packet.id, -32602, 'Pi Fast mode is unavailable for this session or selection.');
            else {
                try {
                    await control(state.port, credential(), params.value);
                    const configOptions = decorate(sessionId, options);
                    if (selection(configOptions) === params.value) reply(packet.id, { configOptions });
                    else error(packet.id, -32603, 'Pi did not accept the speed selection.');
                } catch { error(packet.id, -32603, 'Unable to change Pi Speed.'); }
            }
            pending.delete(packet.id);
            return false;
        }
        if (state && slash && ['session/prompt', '_session/steering'].includes(packet.method)) {
            if (packet.method !== 'session/prompt' || blocks.length !== 1) {
                error(packet.id, -32602, 'Send /fast on its own, without attachments or steering.');
                return false;
            }
            const args = slash.text.trim().slice('/fast'.length).trim();
            try {
                const before = selection(decorate(sessionId, options));
                const { message } = await control(state.port, credential(), args);
                update(sessionId, { sessionUpdate: 'agent_message_chunk', content: { type: 'text', text: message } });
                const configOptions = decorate(sessionId, options);
                if (selection(configOptions) !== before) update(sessionId, { sessionUpdate: 'config_option_update', configOptions,
                    _meta: { vibeHarderPiSpeed: selection(configOptions) } });
                reply(packet.id, { stopReason: 'end_turn', _meta: { vibeHarderPiSpeedControl: true } });
            } catch { error(packet.id, -32603, 'Unable to change Pi Speed.'); }
            return false;
        }
        return packet;
    }
    function outgoing(packet) {
        if (packet?.method === 'session/update') {
            const { update, sessionId } = packet.params ?? {};
            if (update?.sessionUpdate === 'available_commands_update' && Array.isArray(update.availableCommands) &&
                readState(sessionId) && !sessions.get(sessionId)?.some(option => option.id === configId))
                update.availableCommands = [...update.availableCommands.filter(item => item.name !== 'fast'), command];
            if (typeof sessionId === 'string' && Array.isArray(update?.configOptions)) {
                sessions.set(sessionId, update.configOptions);
                update.configOptions = decorate(sessionId, update.configOptions);
            }
        } else if (packet && !packet.method && pending.has(packet.id)) {
            const sessionId = packet.result?.sessionId ?? pending.get(packet.id);
            pending.delete(packet.id);
            if (typeof sessionId === 'string' && Array.isArray(packet.result?.configOptions)) {
                sessions.set(sessionId, packet.result.configOptions);
                packet.result.configOptions = decorate(sessionId, packet.result.configOptions);
            }
        }
        return packet;
    }
    async function* through(input, transform) {
        for await (const line of createInterface({ input, crlfDelay: Infinity })) {
            let packet;
            try { packet = JSON.parse(line); } catch { yield line + '\n'; continue; }
            const item = await transform(packet);
            if (item !== false) yield JSON.stringify(item) + '\n';
        }
    }
    function fail(error) {
        if (error.code === 'EPIPE' || error.code === 'ERR_STREAM_PREMATURE_CLOSE') return;
        console.error(error.message); child.kill();
    }
    pipeline(Readable.from(through(process.stdin, incoming)), child.stdin).catch(fail);
    pipeline(Readable.from(through(child.stdout, outgoing)), process.stdout).catch(fail);
    child.once('close', () => process.stdin.destroy());
}

launch();
