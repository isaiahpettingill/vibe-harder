import { writeFileSync, renameSync, rmSync } from 'node:fs';
import { createServer } from 'node:http';
import { createHmac } from 'node:crypto';
import { join } from 'node:path';
import { persistentBudget, persistentRequest, supportsPersistent } from './pi-astra-persistent.mjs';

const entryTypes = { fast: 'vibe-harder-pi-fast', persistent: 'vibe-harder-pi-persistent' };
const supportsFast = model => (model?.provider === 'openai-codex' && model.api === 'openai-codex-responses') ||
    (model?.provider === 'openai' && model.api === 'openai-responses');
const description = 'Set or check OpenAI priority speed: on, off, status';
const launchKey = Symbol.for('vibe-harder.pi-fast.launch');
// Retain the configuration within Pi across extension reloads, not in its tool environment.
const launch = globalThis[launchKey] ??= {
    directory: process.env.VIBE_HARDER_PI_FAST_STATE, secret: process.env.VIBE_HARDER_PI_FAST_TOKEN
};
delete process.env.VIBE_HARDER_PI_FAST_STATE;
delete process.env.VIBE_HARDER_PI_FAST_TOKEN;

export default function (pi) {
    // The current extension settings API also guarantees provider request hooks are available.
    if (typeof pi.getSettings !== 'function') return;
    const enabled = { fast: false, persistent: false };
    let model, server, statePath, sessionId, deadline, deadlineTimer;
    const { directory, secret } = launch;
    function publish() {
        const address = server?.address();
        if (!statePath || !address) return;
        writeFileSync(statePath + '.tmp', JSON.stringify({ enabled: enabled.fast, supported: supportsFast(model),
            persistent: enabled.persistent, supportsPersistent: supportsPersistent(model), port: address.port }));
        renameSync(statePath + '.tmp', statePath);
    }
    function restore(_event, ctx) {
        sessionId = ctx.sessionManager.getSessionId();
        const branch = ctx.sessionManager.getBranch();
        for (const key of Object.keys(entryTypes)) {
            const entry = branch.findLast(e => e.type === 'custom' && e.customType === entryTypes[key] && e.data?.sessionId === sessionId);
            enabled[key] = entry?.data?.enabled === true;
        }
        model = ctx.model;
        publish();
    }
    function change(args, key = 'fast') {
        const name = key === 'fast' ? 'Fast mode' : 'Persistent thinking';
        const value = args.trim().toLowerCase() || (enabled[key] ? 'off' : 'on');
        if (!['on', 'off', 'status'].includes(value)) return { message: `Use /${key} on, /${key} off, or /${key} status.`, level: 'warning' };
        const supported = key === 'fast' ? supportsFast(model) : supportsPersistent(model);
        if (value === 'off' || value === 'on' && supported) {
            const next = value === 'on';
            if (next !== enabled[key]) {
                const previous = enabled[key];
                enabled[key] = next;
                try { publish(); pi.appendEntry(entryTypes[key], { sessionId, enabled: next }); }
                catch (error) {
                    enabled[key] = previous;
                    try { publish(); } catch { /* Leave the in-memory tier unchanged. */ }
                    throw error;
                }
            }
        }
        return supported ? { message: `${name} ${enabled[key] ? 'on' : 'off'}.`, level: 'info' }
            : { message: `${name} is unavailable for this model.`, level: 'warning' };
    }
    function clearDeadline() { clearTimeout(deadlineTimer); deadlineTimer = deadline = undefined; }
    function shutDown() {
        clearDeadline();
        server?.close();
        server = undefined;
        if (statePath) rmSync(statePath, { force: true });
        statePath = undefined;
    }
    pi.on('session_start', async (event, ctx) => {
        shutDown();
        restore(event, ctx);
        if (!directory || !secret || !/^[\w-]+$/.test(sessionId)) return;
        const token = createHmac('sha256', secret).update(sessionId).digest('base64url');
        // Only the local ACP launcher has the capability token. Speed changes are not prompts.
        server = createServer((request, response) => {
            if (request.method !== 'POST' || request.headers.authorization !== `Bearer ${token}`) {
                response.writeHead(403).end();
                return;
            }
            const deadline = Number(request.headers['x-vh-deadline']);
            if (!Number.isSafeInteger(deadline) || deadline <= Date.now()) {
                response.writeHead(408).end();
                return;
            }
            try {
                const route = /^\/(fast|persistent)\/(.*)$/.exec(request.url);
                if (!route) { response.writeHead(400).end(); return; }
                const result = JSON.stringify(change(decodeURIComponent(route[2]), route[1]));
                response.writeHead(200, { 'content-type': 'application/json' }).end(result);
            } catch { response.writeHead(500).end(); }
        });
        statePath = join(directory, sessionId);
        try {
            await new Promise((resolve, reject) => {
                server.once('error', reject);
                server.listen(0, '127.0.0.1', resolve);
            });
            server.unref();
            publish();
        } catch { shutDown(); }
    });
    pi.on('session_shutdown', shutDown);
    pi.on('session_tree', restore);
    pi.on('model_select', event => { model = event.model; publish(); });
    pi.on('before_agent_start', (_event, ctx) => {
        if (deadline || !enabled.persistent || !supportsPersistent(ctx.model)) return;
        deadline = Date.now() + persistentBudget;
        deadlineTimer = setTimeout(() => ctx.abort(), persistentBudget);
        deadlineTimer.unref();
    });
    pi.on('agent_settled', clearDeadline);
    pi.on('before_provider_request', ({ payload }, ctx) => {
        if (!payload || typeof payload !== 'object' || Array.isArray(payload)) return;
        const request = persistentRequest(payload, ctx.model, deadline);
        if (enabled.fast && supportsFast(ctx.model)) return { ...request, service_tier: 'priority' };
        if (request !== payload) return request;
    });
    if (!directory) for (const key of Object.keys(entryTypes)) {
        pi.registerCommand(key, {
            description: key === 'fast' ? description : 'Set or check Astra persistent thinking: on, off, status',
            getArgumentCompletions: prefix => ['on', 'off', 'status'].filter(value => value.startsWith(prefix)).map(value => ({ value, label: value })),
            handler: async (args, ctx) => { const { message, level } = change(args, key); ctx.ui.notify(message, level); }
        });
    }
}
