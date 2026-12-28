import { readFile, realpath, stat } from "node:fs/promises";
import { isAbsolute, relative, resolve, sep } from "node:path";
import { pathToFileURL } from "node:url";
import { execFile } from "../../eng/common/scripts/eval/lib/exec.ts";

/** A changed source line, excluding its diff prefix and line terminator. */
interface ChangedLine {
    text: string;
    /** Whether Git marks this line with "No newline at end of file". */
    noNewline: boolean;
}

/** A contiguous edit block; a replacement keeps its removed and added lines together. */
interface Edit {
    kind: "add" | "delete" | "change";
    /** One-based position in the original file; additions use the insertion boundary. */
    oldStart: number;
    /** One-based position in the resulting file; deletions use the deletion boundary. */
    newStart: number;
    /** Removed lines, or an empty array for an addition. */
    oldLines: ChangedLine[];
    /** Replacement/added lines, or an empty array for a deletion. */
    newLines: ChangedLine[];
}

/** Parsed changes for one file, including path and file-mode changes. */
interface FileChanges {
    /** Repository-relative original path, or null for a newly added file. */
    oldPath: string | null;
    /** Repository-relative resulting path, or null for a deleted file. */
    newPath: string | null;
    /** Edit blocks in diff order. */
    edits: Edit[];
    /** Original Git file mode from an explicit old/deleted-file mode header; otherwise undefined. */
    oldMode?: string;
    /** Resulting Git file mode from an explicit new/new-file mode header; otherwise undefined. */
    newMode?: string;
    /** Whether the patch explicitly describes a copy rather than a rename or ordinary edit. */
    copy: boolean;
}

/**
 * @param value Git path text, either unquoted or C-quoted with escaped characters/UTF-8 bytes.
 */
function decodePath(value: string): string {
    if (!value.startsWith('"')) {
        return value;
    }
    if (!/^"(?:[^"\\]|\\(?:[0-7]{3}|["\\abfnrtv]))*"$/.test(value)) {
        throw new Error(`Invalid quoted Git path: ${value}`);
    }
    const escapes: Record<string, string> = {
        a: "\x07", b: "\b", f: "\f", n: "\n", r: "\r", t: "\t", v: "\v", '"': '"', "\\": "\\",
    };
    const parts = value.slice(1, -1).split(/(\\(?:[0-7]{3}|.))/);
    return Buffer.concat(parts.map(part => part.startsWith("\\")
        ? /^[0-7]{3}$/.test(part.slice(1))
            ? Buffer.from([Number.parseInt(part.slice(1), 8)])
            : Buffer.from(escapes[part.slice(1)])
        : Buffer.from(part))).toString("utf8");
}

/**
 * @param line Complete "diff --git" header containing the original and resulting file paths.
 */
function headerPaths(line: string): [string, string] {
    const tokens = line.slice("diff --git ".length);
    const quoted = /^("(?:[^"\\]|\\.)*") (.+)$/.exec(tokens);
    if (quoted) {
        return [decodePath(quoted[1]).replace(/^a\//, ""), decodePath(quoted[2]).replace(/^b\//, "")];
    }
    // Unquoted Git paths can contain spaces, including " b/" inside a filename.
    const separators = [...tokens.matchAll(/ b\//g)];
    for (const match of separators) {
        const oldPath = tokens.slice(0, match.index).replace(/^a\//, "");
        const newPath = tokens.slice(match.index + 1).replace(/^b\//, "");
        if (oldPath === newPath) {
            return [oldPath, newPath];
        }
    }
    const split = /^(a\/.*?) (b\/.*|"(?:[^"\\]|\\.)*")$/.exec(tokens);
    if (!split) {
        throw new Error(`Invalid Git diff header: ${line}`);
    }
    return [split[1].slice(2), decodePath(split[2]).replace(/^b\//, "")];
}

/**
 * @param diff Git unified diff text, potentially containing multiple files and edits per file.
 * @param label Description used in parse errors to distinguish expected and actual diffs.
 */
export function parseSdkDiff(diff: string, label = "diff"): Map<string, FileChanges> {
    const files = new Map<string, FileChanges>();
    let file: FileChanges | undefined;
    let hunk: { old: number; new: number } | undefined;
    let oldLine = 0;
    let newLine = 0;
    let edit: Edit | undefined;
    let lastChange: ChangedLine | undefined;
    let canMarkNewline = false;
    let oldHeader = false;
    let newHeader = false;
    let hasHunk = false;
    function fail(message: string): never {
        throw new Error(`Invalid ${label}: ${message}`);
    }
    const finishFile = () => {
        if (!file) {
            return;
        }
        if (hunk && (hunk.old !== 0 || hunk.new !== 0)) {
            fail(`incomplete hunk for ${file.newPath ?? file.oldPath}`);
        }
        if (oldHeader !== newHeader || (hasHunk && !oldHeader)) {
            fail("each text patch must have both --- and +++ file headers");
        }
        if (!hasHunk && !file.oldMode && !file.newMode && file.oldPath === file.newPath) {
            fail(`no changes found for ${file.newPath}`);
        }
        const key = JSON.stringify([file.oldPath, file.newPath]);
        if (files.has(key)) {
            fail(`duplicate file patch for ${file.newPath ?? file.oldPath}`);
        }
        files.set(key, file);
    };

    const lines = diff.replace(/\r\n/g, "\n").split("\n");
    if (lines.at(-1) === "") {
        lines.pop();
    }
    for (const line of lines) {
        if (line === "\\ No newline at end of file") {
            if (!canMarkNewline) {
                fail("misplaced no-newline marker");
            }
            if (lastChange) {
                lastChange.noNewline = true;
            }
            canMarkNewline = false;
            continue;
        }
        canMarkNewline = false;
        lastChange = undefined;
        if (hunk && (hunk.old > 0 || hunk.new > 0)) {
            if (!file || ![" ", "+", "-"].includes(line[0])) {
                fail(`invalid or incomplete hunk near ${JSON.stringify(line)}`);
            }
            const prefix = line[0];
            hunk.old -= prefix === "+" ? 0 : 1;
            hunk.new -= prefix === "-" ? 0 : 1;
            if (hunk.old < 0 || hunk.new < 0) {
                fail("hunk line counts do not match its header");
            }
            if (prefix !== " ") {
                if (!edit) {
                    edit = {
                        kind: prefix === "+" ? "add" : "delete",
                        oldStart: oldLine,
                        newStart: newLine,
                        oldLines: [],
                        newLines: [],
                    };
                    file.edits.push(edit);
                }
                lastChange = { text: line.slice(1), noNewline: false };
                (prefix === "+" ? edit.newLines : edit.oldLines).push(lastChange);
                if (edit.oldLines.length && edit.newLines.length) {
                    edit.kind = "change";
                }
            } else {
                edit = undefined;
            }
            oldLine += prefix === "+" ? 0 : 1;
            newLine += prefix === "-" ? 0 : 1;
            canMarkNewline = true;
            continue;
        }
        hunk = undefined;
        if (line.startsWith("diff --git ")) {
            finishFile();
            const [oldPath, newPath] = headerPaths(line);
            file = { oldPath, newPath, edits: [], copy: false };
            edit = undefined;
            oldLine = 0;
            newLine = 0;
            oldHeader = false;
            newHeader = false;
            hasHunk = false;
            continue;
        }
        if (!file) {
            fail(`expected a diff --git header, got ${JSON.stringify(line)}`);
        }
        if (line.startsWith("--- ") || line.startsWith("+++ ")) {
            const old = line.startsWith("--- ");
            if (hasHunk || (old ? oldHeader : newHeader)) {
                fail("duplicate or misplaced file header");
            }
            const value = line.slice(4).split("\t")[0];
            const filename = value === "/dev/null" ? null : decodePath(value).replace(old ? /^a\// : /^b\//, "");
            if (old) {
                file.oldPath = filename;
                oldHeader = true;
            } else {
                file.newPath = filename;
                newHeader = true;
            }
        } else if (line.startsWith("@@")) {
            const match = /^@@ -(\d+)(?:,(\d+))? \+(\d+)(?:,(\d+))? @@(?:.*)$/.exec(line);
            if (!match || !oldHeader || !newHeader) {
                fail(`invalid hunk header: ${line}`);
            }
            hunk = { old: Number(match[2] ?? 1), new: Number(match[4] ?? 1) };
            if (hunk.old === 0 && hunk.new === 0) {
                fail("empty hunk");
            }
            // A zero-length range names the line before the insertion/deletion boundary.
            const oldStart = Number(match[1]) + (hunk.old === 0 ? 1 : 0);
            const newStart = Number(match[3]) + (hunk.new === 0 ? 1 : 0);
            if (oldStart !== oldLine || newStart !== newLine) {
                edit = undefined;
            }
            oldLine = oldStart;
            newLine = newStart;
            hasHunk = true;
        } else if (/^(?:new file|deleted file|old|new) mode \d{6}$/.test(line)) {
            const mode = line.slice(-6);
            if (line.startsWith("new file")) {
                file.oldPath = null;
                file.newMode = mode;
            } else if (line.startsWith("deleted file")) {
                file.newPath = null;
                file.oldMode = mode;
            } else if (line.startsWith("old")) {
                file.oldMode = mode;
            } else {
                file.newMode = mode;
            }
        } else if (/^(?:rename|copy) (?:from|to) /.test(line)) {
            const match = /^(rename|copy) (from|to) (.+)$/.exec(line);
            if (!match) {
                fail(`invalid rename/copy header: ${line}`);
            }
            file.copy = match[1] === "copy";
            if (match[2] === "from") {
                file.oldPath = decodePath(match[3]);
            } else {
                file.newPath = decodePath(match[3]);
            }
        } else if (!/^(?:index [0-9a-f]+\.\.[0-9a-f]+(?: \d{6})?|(?:dis)?similarity index \d+%)$/.test(line)) {
            fail(`unsupported patch content: ${line}`);
        }
    }
    finishFile();
    if (files.size === 0) {
        fail("no file patches found");
    }
    return files;
}

/**
 * @param packagePath SDK package directory whose staged/unstaged changes are checked against HEAD.
 * @param expectedDiffFile File containing the expected Git unified diff from the same HEAD baseline.
 * Both paths may be absolute or relative to the current working directory.
 */
export async function verifySdkDiff(packagePath: string, expectedDiffFile: string): Promise<void> {
    if (!packagePath || !expectedDiffFile) {
        throw new Error("Usage: verify-sdk-code-snippet.ts <package-path> <expected-diff-file>");
    }

    const packageRoot = await realpath(resolve(packagePath));
    if (!(await stat(packageRoot)).isDirectory()) {
        throw new Error(`SDK package path is not a directory: ${packageRoot}`);
    }
    const expected = (await readFile(resolve(expectedDiffFile), "utf8")).replace(/\r\n/g, "\n");
    if (!expected.trim()) {
        throw new Error(`Expected diff file is empty: ${expectedDiffFile}`);
    }

    const { stdout: rootOutput } = await execFile("git", ["rev-parse", "--show-toplevel"], { cwd: packageRoot });
    const repositoryRoot = await realpath(rootOutput.trim());
    const packageRelative = relative(repositoryRoot, packageRoot);
    if (isAbsolute(packageRelative) || packageRelative === ".." || packageRelative.startsWith(`..${sep}`)) {
        throw new Error(`SDK package is outside the Git repository: ${packageRoot}`);
    }
    const pathspec = packageRelative ? `:(top,literal)${packageRelative.split(sep).join("/")}` : ".";
    const options = { cwd: repositoryRoot };
    const { stdout: untracked } = await execFile("git", [
        "ls-files", "--others", "--exclude-standard", "-z", "--", pathspec,
    ], options);
    if (untracked) {
        throw new Error(`SDK package has untracked files. Stage new files with git add before verifying: ${untracked.split("\0").filter(Boolean).join(", ")}`);
    }

    const { stdout } = await execFile("git", [
        "--no-optional-locks", "-c", "diff.autoRefreshIndex=false",
        "diff", "--no-color", "--no-ext-diff", "--no-textconv", "HEAD", "--", pathspec,
    ], options);
    const actual = stdout.replace(/\r\n/g, "\n");
    console.log(`Actual SDK diff:\n${actual}`);
    if (!actual) {
        throw new Error(`SDK package has no changes relative to HEAD: ${packageRoot}`);
    }
    const expectedFiles = parseSdkDiff(expected, `expected diff ${expectedDiffFile}`);
    const actualFiles = parseSdkDiff(actual, "actual SDK diff");
    for (const [key, expectedFile] of expectedFiles) {
        const actualFile = actualFiles.get(key);
        const filename = expectedFile.newPath ?? expectedFile.oldPath;
        function mismatch(detail: string): never {
            throw new Error(`SDK package diff does not match ${expectedDiffFile} for ${filename}: ${detail}`);
        }
        if (!actualFile) {
            mismatch("expected file change is missing");
        }
        if (actualFile.oldMode !== expectedFile.oldMode || actualFile.newMode !== expectedFile.newMode
            || actualFile.copy !== expectedFile.copy) {
            mismatch("file mode or copy operation differs");
        }
        for (let index = 0; index < Math.max(expectedFile.edits.length, actualFile.edits.length); index++) {
            const expectedEdit = expectedFile.edits[index];
            const actualEdit = actualFile.edits[index];
            if (!expectedEdit || !actualEdit) {
                mismatch(`edit ${index + 1} is ${expectedEdit ? "missing" : "unexpected"}`);
            }
            if (actualEdit.kind !== expectedEdit.kind) {
                mismatch(`edit ${index + 1} has type ${actualEdit.kind}, expected ${expectedEdit.kind}`);
            }
            if (actualEdit.oldStart !== expectedEdit.oldStart || actualEdit.newStart !== expectedEdit.newStart) {
                mismatch(`edit ${index + 1} is at old/new lines ${actualEdit.oldStart}/${actualEdit.newStart}, `
                    + `expected ${expectedEdit.oldStart}/${expectedEdit.newStart}`);
            }
            for (const [side, kind] of [["oldLines", "deleted"], ["newLines", "added"]] as const) {
                const expectedLines = expectedEdit[side];
                const actualLines = actualEdit[side];
                for (let line = 0; line < Math.max(expectedLines.length, actualLines.length); line++) {
                    const expectedLine = expectedLines[line];
                    const actualLine = actualLines[line];
                    if (expectedLine?.text !== actualLine?.text || expectedLine?.noNewline !== actualLine?.noNewline) {
                        mismatch(`edit ${index + 1}, ${kind} line ${line + 1} differs.\n`
                            + `Expected: ${JSON.stringify(expectedLine ?? "<missing>")}\n`
                            + `Actual: ${JSON.stringify(actualLine ?? "<missing>")}`);
                    }
                }
            }
        }
    }
    for (const [key, file] of actualFiles) {
        if (!expectedFiles.has(key)) {
            throw new Error(`SDK package diff does not match ${expectedDiffFile}: unexpected file change ${file.newPath ?? file.oldPath}`);
        }
    }
    console.log(`SDK package diff matches ${expectedDiffFile}: ${packageRoot}`);
}

// CLI usage (runs only when invoked directly, not when imported):
//   node evals\scripts\verify-sdk-code-snippet.ts <package-path> <expected-diff-file>
//
// Required arguments, in order:
//   <package-path>       SDK package directory to check for changes against HEAD.
//   <expected-diff-file> Git diff file describing the expected changes from the same HEAD.
//
// Example, from the repository root:
//   node evals\scripts\verify-sdk-code-snippet.ts "C:\repos\azure-sdk-for-js\sdk\widget\arm-widget" "C:\evals\expected.diff"
//
// Paths may be absolute or relative to the current working directory. Quote paths containing spaces.
// Verification failures are printed to stderr and produce exit code 1.
if (process.argv[1] && import.meta.url === pathToFileURL(resolve(process.argv[1])).href) {
    verifySdkDiff(process.argv[2], process.argv[3]).catch((error: unknown) => {
        console.error(error);
        process.exitCode = 1;
    });
}