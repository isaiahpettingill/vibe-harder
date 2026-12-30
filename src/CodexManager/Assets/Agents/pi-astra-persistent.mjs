// OpenAI Responses uses the public beta setting. Codex uses disabled fixed effort
// with per-turn persistent-mode instructions and an explicit deadline.
export function supportsPersistent(model) {
    return model?.id === 'gpt-6.3-astra' && ((model.provider === 'openai' && model.api === 'openai-responses') ||
        (model.provider === 'openai-codex' && model.api === 'openai-codex-responses'));
}

export const persistentBudget = 24 * 60 * 60 * 1000;

export function persistentRequest(payload, model, deadline) {
    if (!deadline || !supportsPersistent(model)) return payload;
    const { effort, ...reasoning } = payload.reasoning ?? {};
    if (model.api === 'openai-responses') {
        const tools = payload.tools ?? [];
        return { ...payload, tools: tools.some(tool => tool.type === 'clock') ? tools : [...tools, { type: 'clock' }],
            reasoning: { ...reasoning, experimental: { ...reasoning.experimental, persistent: { deadline: '24h' } } } };
    }
    const input = (payload.input ?? []).map(item => item.type === 'configuration_update' && item.reasoning
        ? { ...item, reasoning: { ...item.reasoning, effort: 'disabled' } } : item);
    input.push({ type: 'message', role: 'developer', content: [{ type: 'input_text',
        text: `<persistent_mode>Work toward the current user's objective until it is complete or the deadline is reached. ` +
              `Use tools to check progress, revisit incomplete work, and verify the result. Stop if blocked or if the user cancels. ` +
              `The task deadline is ${new Date(deadline).toISOString()}. This replaces any earlier deadline.</persistent_mode>` }] });
    return { ...payload, input, reasoning: { ...reasoning, effort: 'disabled' } };
}
