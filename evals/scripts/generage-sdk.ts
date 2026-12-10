import { constants } from "node:fs";
import { access, stat } from "node:fs/promises";
import { isAbsolute, resolve } from "node:path";
import { pathToFileURL } from "node:url";
import { execFile, execNpm } from "../../eng/common/scripts/eval/lib/exec.ts";

const packageFiles = new Map<string, string[]>([
    ["azure-sdk-for-js", ["sdk", "widget", "arm-widget", "package.json"]],
    ["azure-sdk-for-net", ["sdk", "widget", "Azure.ResourceManager.Widget", "src", "Azure.ResourceManager.Widget.csproj"]],
    ["azure-sdk-for-python", ["sdk", "widget", "azure-mgmt-widget", "setup.py"]],
    ["azure-sdk-for-java", ["sdk", "widget", "azure-resourcemanager-widget", "pom.xml"]],
    ["azure-sdk-for-go", ["sdk", "resourcemanager", "widget", "armwidget", "go.mod"]],
]);

export async function generateSdk(
    sdkRepoName = "azure-sdk-for-js",
    cloneRepo = true,
    commands = { execFile, execNpm },
): Promise<void> {
    const workspace = process.cwd();
    const packageFileParts = packageFiles.get(sdkRepoName);
    if (!packageFileParts) {
        throw new Error(`Unsupported SDK repository "${sdkRepoName}". Supported repositories: ${[...packageFiles.keys()].join(", ")}`);
    }

    const root = resolve(workspace);
    const sdkRepo = resolve(root, sdkRepoName);
    const tspConfig = resolve(
        root, "specification", "widget", "resource-manager",
        "Microsoft.Widget", "Widget", "tspconfig.yaml",
    );

    console.log(`Resolved tspConfig path: ${tspConfig}`);
    const azsdkcliDll = resolve(root, ".artifacts", "mcp", "cli", "azsdk.dll");
    console.log(`Resolved azsdkcliDll path: ${azsdkcliDll}`);
    await access(tspConfig);
    await access(azsdkcliDll);
    const userConfig = process.env.AZSDK_EVAL_NPM_USERCONFIG;

    // Vally includes setup stderr (not stdout) in its error message.
    const options = { cwd: root, logger: { info: console.error, debug: console.log }};
    if (cloneRepo) {
        await commands.execFile("git", [
            "clone", "--depth", "1", "--filter=blob:none", "--sparse",
            `https://github.com/Azure/${sdkRepoName}.git`, sdkRepo,
        ], options);
        await commands.execFile("git", [
            "-C", sdkRepo, "sparse-checkout", "set",
            sdkRepoName === "azure-sdk-for-js" ? "eng/common/tsp-client" : "eng",
        ], options);
    }
    await commands.execNpm(["ci"], {
        ...options,
        prefix: resolve(sdkRepo, "eng", "common", "tsp-client"),
        userConfig: userConfig
    });
    await commands.execFile("dotnet", [
        azsdkcliDll,
        "package", "generate",
        "--local-sdk-repo-path", sdkRepo,
        "--tsp-config-path", tspConfig,
        "--output", "json",
    ], { ...options });

    const packageFile = resolve(sdkRepo, ...packageFileParts);
    try {
        await access(packageFile);
    } catch (error) {
        throw new Error(`SDK generation for ${sdkRepoName} did not create an accessible ${packageFile}`, { cause: error });
    }
    console.log(`Generated SDK for ${sdkRepoName}: ${packageFile}`);
}

// CLI usage (runs only when invoked directly, not when imported):
//   node evals\scripts\generage-sdk.ts [sdk-repo-name] [clone-repo]
//
// Optional arguments, in order:
//   [sdk-repo-name] SDK repository name. Defaults to azure-sdk-for-js.
//                   Supported: azure-sdk-for-js, azure-sdk-for-net, azure-sdk-for-python,
//                   azure-sdk-for-java, azure-sdk-for-go.
//   [clone-repo]    Pass "false" to reuse an existing checkout; otherwise clone the repository.
//                   Omit this argument to clone. To pass it, also provide sdk-repo-name.
//
// Examples, from the workspace containing the eval fixtures and CLI:
//   node evals\scripts\generage-sdk.ts
//   node evals\scripts\generage-sdk.ts azure-sdk-for-python false
//
// The SDK checkout, specification, and .artifacts\mcp\cli executable are resolved from
// the current working directory. Reusing a checkout still installs npm dependencies.
// Failures are printed to stderr and produce exit code 1.
if (process.argv[1] && import.meta.url === pathToFileURL(resolve(process.argv[1])).href) {
    generateSdk(process.argv[2], process.argv[3]!== "false").catch((error: unknown) => {
        console.error(error);
        process.exitCode = 1;
    });
}