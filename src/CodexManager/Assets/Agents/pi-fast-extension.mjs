import { writeFileSync, renameSync, rmSync } from 'node:fs';
import { createServer } from 'node:http';
import { createHmac } from 'node:crypto';
import { join } from 'node:path';

const entryType = 'vibe-harder-pi-fast';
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
    let enabled = false;
    let model, server, statePath, sessionId;
    const { directory, secret } = launch;
    function publish() {
        const address = server?.address();
        if (!statePath || !address) return;
        writeFileSync(statePath + '.tmp', JSON.stringify({ enabled, supported: supportsFast(model), port: address.port }));
        renameSync(statePath + '.tmp', statePath);
    }
    function restore(_event, ctx) {
        sessionId = ctx.sessionManager.getSessionId();
        const entry = ctx.sessionManager.getBranch().findLast(e => e.type === 'custom' && e.customType === entryType && e.data?.sessionId === sessionId);
        enabled = entry?.data?.enabled === true;
        model = ctx.model;
        publish();
    }
    function change(args) {
        const value = args.trim().toLowerCase() || (enabled ? 'off' : 'on');
        if (!['on', 'off', 'status'].includes(value)) return { message: 'Use /fast on, /fast off, or /fast status.', level: 'warning' };
        const supported = supportsFast(model);
        if (value === 'off' || value === 'on' && supported) {
            const next = value === 'on';
            if (next !== enabled) {
                const previous = enabled;
                enabled = next;
                try { publish(); pi.appendEntry(entryType, { sessionId, enabled: next }); }
                catch (error) {
                    enabled = previous;
                    try { publish(); } catch { /* Leave the in-memory tier unchanged. */ }
                    throw error;
                }
            }
        }
        return supported ? { message: enabled ? 'Fast mode on (priority usage).' : 'Fast mode off.', level: 'info' }
            : { message: 'Fast mode is unavailable for this Pi model provider.', level: 'warning' };
    }
    function shutDown() {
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
                const args = decodeURIComponent(request.url.slice(1));
                const result = JSON.stringify(change(args));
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
    pi.on('before_provider_request', ({ payload }, ctx) => {
        if (enabled && supportsFast(ctx.model) && payload && typeof payload === 'object' && !Array.isArray(payload))
            return { ...payload, service_tier: 'priority' };
    });
    if (!directory) {
        pi.registerCommand('fast', {
            description,
            getArgumentCompletions: prefix => ['on', 'off', 'status'].filter(value => value.startsWith(prefix)).map(value => ({ value, label: value })),
            handler: async (args, ctx) => { const { message, level } = change(args); ctx.ui.notify(message, level); }
        });
    }
}
