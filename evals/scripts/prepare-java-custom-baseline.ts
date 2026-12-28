import { copyFile, mkdir, stat, writeFile } from "node:fs/promises";
import { basename, extname, resolve } from "node:path";
import { pathToFileURL } from "node:url";
import { execFile } from "../../eng/common/scripts/eval/lib/exec.ts";
import { generateSdk } from "./generate-sdk.ts";

export async function prepareJavaCustomBaseline(
    customizationFile: string,
    commands = { execFile, generateSdk },
): Promise<void> {
    const workspace = process.cwd();
    const source = resolve(workspace, customizationFile);
    if (extname(source) !== ".java" || !(await stat(source)).isFile()) {
        throw new Error(`Expected a Java customization file: ${source}`);
    }

    const sdkRepo = resolve(workspace, "azure-sdk-for-java");
    const sdkPackagePath = "sdk/widget/azure-resourcemanager-widget";
    const sdkPackage = resolve(sdkRepo, sdkPackagePath);
    const customizationDirectory = resolve(sdkPackage, "customization", "src", "main", "java");
    const git = (args: string[]) => commands.execFile("git", args, { cwd: workspace });

    await git(["remote", "add", "origin", "https://github.com/Azure/azure-rest-api-specs.git"]);
    await git(["add", "--", "specification/widget/resource-manager/Microsoft.Widget/Widget"]);
    await git([
        "-c", "user.name=SDK Eval",
        "-c", "user.email=sdk-eval@example.invalid",
        "-c", "commit.gpgsign=false",
        "commit", "--quiet", "-m", "Add Widget TypeSpec fixture",
    ]);
    const specCommit = (await git(["rev-parse", "HEAD"])).stdout.trim();

    await git([
        "clone", "--depth", "1", "--filter=blob:none", "--sparse",
        "https://github.com/Azure/azure-sdk-for-java.git", sdkRepo,
    ]);
    await git(["-C", sdkRepo, "sparse-checkout", "set", "eng"]);

    await mkdir(customizationDirectory, { recursive: true });
    await copyFile(source, resolve(customizationDirectory, basename(source)));
    await commands.generateSdk("azure-sdk-for-java", false);

    await writeFile(
        resolve(sdkPackage, "tsp-location.yaml"),
        `directory: .\ncommit: ${specCommit}\nrepo: Azure/azure-rest-api-specs\n`,
    );
    await git(["-C", sdkRepo, "add", "--sparse", "-f", "-A", "--", sdkPackagePath]);
    await git([
        "-C", sdkRepo,
        "-c", "user.name=SDK Eval",
        "-c", "user.email=sdk-eval@example.invalid",
        "-c", "commit.gpgsign=false",
        "commit", "--quiet", "-m", "Create Java Widget SDK baseline",
    ]);

    console.log(`Prepared Java Widget SDK baseline with ${basename(source)} at ${sdkPackage}`);
}

// CLI usage (runs only when invoked directly, not when imported):
//   node evals\scripts\prepare-java-custom-baseline.ts <customization-file.java>
//
// Required argument:
//   <customization-file.java> Java customization source to include in the generated SDK baseline.
//
// The script commits the staged TypeSpec fixture, clones and generates the Java Widget SDK with
// the supplied customization, then commits the baseline for later diff verification.
// Failures are printed to stderr and produce exit code 1.
if (process.argv[1] && import.meta.url === pathToFileURL(resolve(process.argv[1])).href) {
    const customizationFile = process.argv[2];
    if (!customizationFile || process.argv.length !== 3) {
        console.error("Usage: node evals/scripts/prepare-java-custom-baseline.ts <customization-file.java>");
        process.exitCode = 1;
    } else {
        prepareJavaCustomBaseline(customizationFile).catch((error: unknown) => {
            console.error(error);
            process.exitCode = 1;
        });
    }
}
