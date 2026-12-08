import {describe, expect, it, vi} from "vitest";
import type {CyberAccessProgram} from "../../app-server/v2";
import {DAYBREAK_CONFIG_ID, daybreakAccessProgram} from "../../Daybreak";
import {createTestModel} from "../acp-test-utils";
import {connectSession, sessionId, turnStarted, turnCompleted, itemStarted, userMessageItem} from "./v2-prompt-harness";

const accessPrograms = (cyber: CyberAccessProgram[]) => ({cyber, daybreakAvailability: "available" as const});
const eligibleModel = createTestModel({id: "gpt-5", availableAccessPrograms: accessPrograms(["standard", "daybreakBlue"])});
const ineligibleModel = createTestModel({id: "gpt-5", availableAccessPrograms: null});
const modelList = (model = eligibleModel) => async () => ({data: [model], nextCursor: null});

describe("Daybreak access-program selection", () => {
    it.each([
        {enabled: undefined, programs: ["standard", "daybreakBlue"], expected: undefined},
        {enabled: false, programs: ["standard", "daybreakBlue"], expected: "standard"},
        {enabled: true, programs: ["standard", "daybreakBlue"], expected: "daybreakBlue"},
        {enabled: true, programs: ["standard", "daybreakBlue", "daybreakRed"], expected: "daybreakRed"},
        // The model cannot honor the choice: the turn asks for standard access instead of failing.
        {enabled: true, programs: ["standard"], expected: "standard"},
        {enabled: true, programs: [], expected: undefined},
    ] as Array<{enabled: boolean | undefined; programs: CyberAccessProgram[]; expected: CyberAccessProgram | undefined}>)(
        "selects $expected with enabled=$enabled and programs=$programs",
        ({enabled, programs, expected}) => {
            expect(daybreakAccessProgram(enabled, createTestModel({availableAccessPrograms: accessPrograms(programs)}))).toBe(expected);
        },
    );
});

type Listed = {availableCommands?: Array<{name: string}>; configOptions?: Array<{id?: string; configId?: string}>};

/** The command names or config option ids (v1 `id`, v2 `configId`) a client saw in responses and updates. */
function advertised(frames: unknown[], field: "availableCommands" | "configOptions"): string[] {
    return frames.flatMap(frame => {
        const message = frame as {result?: Listed; method?: string; params?: {update?: Listed}};
        const listed = message.method === "session/update" ? message.params?.update : message.result;
        if (field === "availableCommands") return (listed?.availableCommands ?? []).map(command => command.name);
        return (listed?.configOptions ?? []).map(option => option.configId ?? option.id ?? "");
    });
}

describe.each([1, 2] as const)("ACP v%s Daybreak", version => {
    it.each([true, false])("offers the command and the option only with Daybreak access (eligible: %s)", async eligible => {
        const h = await connectSession(version, {codexResponses: {"model/list": modelList(eligible ? eligibleModel : ineligibleModel)}});
        try {
            await vi.waitFor(() => expect(advertised(h.wireMessages, "availableCommands")).toContain("plan"));
            expect(advertised(h.wireMessages, "availableCommands").includes("daybreak")).toBe(eligible);
            expect(advertised(h.wireMessages, "configOptions")).toContain("model");
            expect(advertised(h.wireMessages, "configOptions").includes(DAYBREAK_CONFIG_ID)).toBe(eligible);
        } finally {
            h.connection.close();
        }
    });

    it("saves /daybreak toggles on the thread and as the default without starting a turn", async () => {
        const h = await connectSession(version, {codexResponses: {"model/list": modelList()}});
        try {
            const writes: unknown[] = [];
            h.setCodexResponse("thread/metadata/update", async params => {writes.push(params); return {};});
            h.setCodexResponse("config/batchWrite", async params => {writes.push(params); return {};});
            for (const [index, enabled] of [true, false].entries()) {
                await h.sendPrompt([{type: "text", text: "/daybreak"}]);
                await h.promptRunFinished(index);
                expect(h.agent.getSessionState(sessionId).daybreakEnabled).toBe(enabled);
            }
            expect(writes).toEqual([true, false].flatMap(enabled => [
                {threadId: sessionId, daybreakEnabled: enabled},
                {edits: [{keyPath: "daybreak", value: enabled, mergeStrategy: "replace"}], reloadUserConfig: true},
            ]));
            expect(h.turnStartParams).toEqual([]);
        } finally {
            h.connection.close();
        }
    });

    it.each([
        {codexConfig: {daybreak: true}, expected: "daybreakBlue"},
        {codexConfig: {daybreak: false}, expected: "standard"},
        {codexConfig: {}, expected: undefined},
    ])("starts new sessions from the daybreak config key ($codexConfig)", async ({codexConfig, expected}) => {
        const h = await connectSession(version, {codexConfig, codexResponses: {"model/list": modelList()}});
        try {
            const response = h.sendPrompt([{type: "text", text: "Hello"}]);
            await vi.waitFor(() => expect(h.turnStartParams).toHaveLength(1));
            const params = h.turnStartParams[0]!;
            expect(params["cyberAccessProgram"]).toBe(expected);
            h.emit(turnStarted());
            h.emit(itemStarted(userMessageItem(typeof params["clientUserMessageId"] === "string" ? params["clientUserMessageId"] : null)));
            h.emit(turnCompleted());
            await response;
            await h.promptRunFinished();
        } finally {
            h.connection.close();
        }
    });

    it("keeps the previous choice when saving fails", async () => {
        const h = await connectSession(version, {codexResponses: {"model/list": modelList()}});
        try {
            const state = h.agent.getSessionState(sessionId);
            state.daybreakEnabled = true;
            h.setCodexResponse("thread/metadata/update", async () => {throw new Error("Cannot save Daybreak");});
            await expect(h.agent.setSessionConfigOption({sessionId, configId: DAYBREAK_CONFIG_ID, type: "boolean", value: false}))
                .rejects.toThrow("Cannot save Daybreak");
            expect(state.daybreakEnabled).toBe(true);
        } finally {
            h.connection.close();
        }
    });
});
