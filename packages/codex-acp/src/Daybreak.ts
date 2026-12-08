import type * as acp from "@agentclientprotocol/sdk/unstable";
import {RequestError} from "@agentclientprotocol/sdk/unstable";
import type {SessionConfigOption} from "@agentclientprotocol/sdk/unstable";
import type {CyberAccessProgram, Model} from "./app-server/v2";
import {FAST_MODE_OFF, FAST_MODE_ON} from "./FastModeConfig";

export const DAYBREAK_CONFIG_ID = "daybreak";
const DAYBREAK_DESCRIPTION = "Fewer refusals for authorized security work";

/**
 * The access program for a turn. Codex keeps a thread's previous program when the field is
 * omitted, so a disabled choice, or one the current model cannot honor, asks for "standard".
 */
export function daybreakAccessProgram(enabled: boolean | undefined, model: Model | undefined): CyberAccessProgram | undefined {
    if (enabled === undefined) return undefined;
    const program = enabled ? availableDaybreakAccessProgram(model) : undefined;
    if (program !== undefined) return program;
    return model?.availableAccessPrograms?.cyber.includes("standard") ? "standard" : undefined;
}

/** The Daybreak program the account may use with this model, from `model/list`. */
export function availableDaybreakAccessProgram(model: Model | undefined): CyberAccessProgram | undefined {
    const programs = model?.availableAccessPrograms?.cyber ?? [];
    if (programs.includes("daybreakRed")) return "daybreakRed";
    if (programs.includes("daybreakBlue")) return "daybreakBlue";
    return undefined;
}

/** The thread's saved Daybreak choice, else the configured default. */
export function daybreakChoice(saved: boolean | null | undefined, configured: boolean | undefined): {daybreakEnabled?: boolean} {
    const enabled = typeof saved === "boolean" ? saved : configured;
    return enabled === undefined ? {} : {daybreakEnabled: enabled};
}

export function daybreakAvailable(models: Model[]): boolean {
    return models.some(model => availableDaybreakAccessProgram(model) !== undefined);
}

export function daybreakConfigValue(params: acp.InitialSessionConfigOption): boolean {
    if (typeof params.value === "boolean") return params.value;
    if (params.value === FAST_MODE_ON || params.value === FAST_MODE_OFF) return params.value === FAST_MODE_ON;
    throw RequestError.invalidParams();
}

export function createDaybreakConfigOption(enabled: boolean, useBooleanConfigOption = false): SessionConfigOption {
    if (useBooleanConfigOption) {
        return {
            id: DAYBREAK_CONFIG_ID,
            name: "Daybreak",
            description: DAYBREAK_DESCRIPTION,
            type: "boolean",
            currentValue: enabled,
        };
    }
    return {
        id: DAYBREAK_CONFIG_ID,
        name: "Daybreak",
        description: DAYBREAK_DESCRIPTION,
        type: "select",
        currentValue: enabled ? FAST_MODE_ON : FAST_MODE_OFF,
        options: [
            {value: FAST_MODE_OFF, name: "Off", description: "Standard access"},
            {value: FAST_MODE_ON, name: "On", description: DAYBREAK_DESCRIPTION},
        ],
    };
}
