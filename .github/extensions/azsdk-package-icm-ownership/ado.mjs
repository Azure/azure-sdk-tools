import { execFile } from "node:child_process";
import { homedir } from "node:os";
import { promisify } from "node:util";
import { OwnershipError, projectUrl } from "./ownership.mjs";

const exec = promisify(execFile);
const args = ["account", "get-access-token", "--resource", "499b84ac-1321-427f-aa17-267ca6975798", "--output", "json", "--only-show-errors"];

function tokenProvider(env) {
    let cached;
    return async () => {
        const override = env.AZSDK_ADO_TOKEN?.trim();
        if (override) {
            const type = env.AZSDK_ADO_TOKEN_TYPE ?? "bearer";
            if (/\s/.test(override) || !["bearer", "pat"].includes(type)) {
                throw new OwnershipError("auth", "Check the Azure DevOps token and its type (bearer or pat).");
            }
            return type === "pat" ? `Basic ${Buffer.from(`:${override}`).toString("base64")}` : `Bearer ${override}`;
        }
        if (cached?.expiresAt > Date.now() + 60_000) return cached.header;
        try {
            const options = { cwd: homedir(), timeout: 15_000, windowsHide: true };
            const { stdout } = process.platform === "win32"
                ? await exec("cmd.exe", ["/d", "/c", "az", ...args], options)
                : await exec("az", args, options);
            const { accessToken, expires_on } = JSON.parse(stdout);
            if (typeof accessToken !== "string" || !accessToken || /\s/.test(accessToken)) {
                throw new Error("Missing Azure CLI access token.");
            }
            cached = { header: `Bearer ${accessToken}`, expiresAt: Number(expires_on) * 1000 };
            return cached.header;
        } catch {
            throw new OwnershipError("auth", "Could not get an Azure DevOps token. Install Azure CLI and run az login with an account that can access the Release project.");
        }
    };
}

export function createAdoRequest({ env = process.env, fetchResponse = fetch } = {}) {
    const authorize = tokenProvider(env);
    return async (path, { method = "GET", body, patch = false } = {}) => {
        const authorization = await authorize();
        let response;
        try {
            response = await fetchResponse(`${projectUrl}/_apis/wit/${path}?api-version=7.1`, {
                method,
                redirect: "manual",
                signal: AbortSignal.timeout(20_000),
                headers: {
                    Authorization: authorization,
                    Accept: "application/json",
                    ...(body && { "Content-Type": patch ? "application/json-patch+json" : "application/json" }),
                    "X-TFS-FedAuthRedirect": "Suppress",
                },
                body: body && JSON.stringify(body),
            });
        } catch {
            throw new OwnershipError("ado_unreachable", patch
                ? "The save could not be confirmed. Search again before retrying."
                : "Could not reach Azure DevOps. Check your connection and search again.");
        }
        if (response.status === 401 || response.status === 403 || (response.status >= 300 && response.status < 400)) {
            throw new OwnershipError("auth", "Azure DevOps denied access. Check your Azure CLI sign-in and permissions for the Release project.");
        }
        if (!response.ok) {
            const error = new OwnershipError("ado_request", patch
                ? `Azure DevOps returned HTTP ${response.status} for the save. Search again before retrying.`
                : `Azure DevOps rejected the lookup (HTTP ${response.status}). Search again.`);
            error.status = response.status;
            throw error;
        }
        try {
            return await response.json();
        } catch {
            throw new OwnershipError("ado_response", patch
                ? "The save returned an unreadable response. Search again before retrying."
                : "Azure DevOps did not return JSON. Check your Azure CLI sign-in and search again.");
        }
    };
}
