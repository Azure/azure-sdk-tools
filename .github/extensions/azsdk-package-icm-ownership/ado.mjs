import { execFile } from "node:child_process";
import { homedir } from "node:os";
import { promisify } from "node:util";
import { OwnershipError, projectUrl } from "./ownership.mjs";

const exec = promisify(execFile);
// The azure-sdk organization uses the Microsoft tenant. Requesting it explicitly makes the token independent of the selected subscription.
export const defaultTenant = "72f988bf-86f1-41af-91ab-2d7cd011db47";
const engSysSubscription = "a18897a6-7e44-457d-9260-f2854c0aca42";
const guid = /^[0-9a-f]{8}-(?:[0-9a-f]{4}-){3}[0-9a-f]{12}$/i;

function runAz(cliArgs) {
    const options = { cwd: homedir(), timeout: 15_000, windowsHide: true };
    return process.platform === "win32"
        ? exec("cmd.exe", ["/d", "/c", "az", ...cliArgs], options)
        : exec("az", cliArgs, options);
}

function signIn(tenant) {
    return `az login --tenant ${tenant}\naz account set --subscription ${engSysSubscription}`;
}

function cliError(error, tenant) {
    const output = `${error?.stderr ?? ""}${error?.stdout ?? ""}`;
    if (error?.code === "ENOENT" || /is not recognized|command not found/i.test(output)) {
        return new OwnershipError("auth", "Azure CLI is not installed. Install it from https://aka.ms/installazurecli, then run these commands and select Retry:\n" + signIn(tenant));
    }
    return new OwnershipError("auth", "Azure CLI is not signed in to the Microsoft tenant. Run these commands, then select Retry:\n" + signIn(tenant));
}

function tokenProvider(env, run) {
    let cached;
    const authorize = async () => {
        const override = env.AZSDK_ADO_TOKEN?.trim();
        if (override) {
            const type = env.AZSDK_ADO_TOKEN_TYPE ?? "bearer";
            if (/\s/.test(override) || !["bearer", "pat"].includes(type)) {
                throw new OwnershipError("auth", "Check the Azure DevOps token and its type (bearer or pat).");
            }
            return type === "pat" ? `Basic ${Buffer.from(`:${override}`).toString("base64")}` : `Bearer ${override}`;
        }
        const tenant = env.AZSDK_ADO_TENANT?.trim() || defaultTenant;
        if (!guid.test(tenant)) throw new OwnershipError("auth", "AZSDK_ADO_TENANT must be a tenant GUID.");
        if (cached?.tenant === tenant && cached.expiresAt > Date.now() + 60_000) return cached.header;
        let stdout;
        try {
            ({ stdout } = await run(["account", "get-access-token", "--resource", "499b84ac-1321-427f-aa17-267ca6975798",
                "--tenant", tenant, "--output", "json", "--only-show-errors"]));
        } catch (error) {
            throw cliError(error, tenant);
        }
        let token;
        try {
            token = JSON.parse(stdout);
        } catch {
            token = undefined;
        }
        if (typeof token?.accessToken !== "string" || !token.accessToken || /\s/.test(token.accessToken)) {
            throw cliError(undefined, tenant);
        }
        cached = { tenant, header: `Bearer ${token.accessToken}`, expiresAt: Number(token.expires_on) * 1000 };
        return cached.header;
    };
    authorize.reset = () => { cached = undefined; };
    authorize.signIn = () => signIn(env.AZSDK_ADO_TENANT?.trim() || defaultTenant);
    return authorize;
}

export function createAdoRequest({ env = process.env, fetchResponse = fetch, runCli = runAz } = {}) {
    const authorize = tokenProvider(env, runCli);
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
            authorize.reset();
            throw new OwnershipError("auth", env.AZSDK_ADO_TOKEN?.trim()
                ? "Azure DevOps rejected AZSDK_ADO_TOKEN. Check that it is current and can read the azure-sdk Release project."
                : "Azure CLI is signed in, but that account cannot read the azure-sdk Release project. Sign in with your Microsoft account using these commands, then select Retry:\n" + authorize.signIn());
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
