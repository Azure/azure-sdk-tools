import assert from "node:assert/strict";
import { mkdir, mkdtemp, readFile, rename, rm, writeFile } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join, resolve } from "node:path";
import { test } from "node:test";
import { execFile, isExecError } from "../../../eng/common/scripts/eval/lib/exec.ts";
import { parseSdkDiff, verifySdkDiff } from "../verify-sdk-code-snippet.ts";

const scenarios = [
    "unstaged changes", "staged changes", "mixed changes", "new staged file",
    "deleted file", "CRLF expected diff", "different changes", "extra changes",
    "unchanged package", "untracked file", "empty expected diff", "missing expected diff",
    "invalid package", "outside repository", "missing HEAD",
    "zero context", "changed metadata", "file ordering", "renamed file",
    "empty added file", "extra changed line", "different deleted line",
    "no newline mismatch", "malformed expected diff",
    "split hunks", "missing file", "different mode",
    "different old position", "different new position", "replacement association",
] as const;

const script = resolve("evals", "scripts", "verify-sdk-code-snippet.ts");

for (const scenario of scenarios) {
    test(`verifySdkDiff: ${scenario}`, async () => {
        const workspace = await mkdtemp(join(tmpdir(), "verify-sdk-diff with spaces-"));
        try {
            const repository = join(workspace, "repository");
            const packageRoot = join(repository, "sdk", "widget [test]");
            const source = join(packageRoot, "model.ts");
            const expectedFile = join(workspace, "expected.diff");
            await mkdir(packageRoot, { recursive: true });
            const git = (args: string[]) => execFile("git", args, { cwd: repository });
            await git(["init", "--quiet"]);
            await git(["config", "core.autocrlf", "false"]);
            await git(["config", "core.safecrlf", "false"]);
            await git(["config", "diff.renames", "true"]);
            const original = scenario === "zero context"
                ? "// before\nexport class Employee {}\n// after\n"
                : scenario === "split hunks"
                    ? "// before\nexport class Employee1 {}\n// between\nexport class Employee2 {}\n// after\n"
                    : scenario === "replacement association" ? "A\nmiddle\nB\n"
                    : "export class Employee {}\n";
            await writeFile(source, original);
            await writeFile(join(repository, "unrelated.txt"), "original\n");
            await git(["add", "."]);
            if (scenario !== "missing HEAD") {
                await git([
                    "-c", "user.name=SDK Eval", "-c", "user.email=sdk-eval@example.invalid",
                    "-c", "commit.gpgsign=false", "commit", "--quiet", "-m", "Baseline",
                ]);
            }

            if (scenario === "new staged file") {
                await writeFile(join(packageRoot, "new.ts"), "export class Staff {}\n");
                await git(["add", "--", "sdk"]);
            } else if (scenario === "deleted file") {
                await rm(source);
            } else if (scenario === "renamed file") {
                await rename(source, join(packageRoot, "staff.ts"));
                await git(["add", "--", "sdk"]);
            } else {
                await writeFile(source, original.replaceAll("Employee", "Staff"));
                if (scenario === "staged changes" || scenario === "mixed changes") {
                    await git(["add", "--", "sdk"]);
                }
                if (scenario === "mixed changes") {
                    await writeFile(source, "export class Staff { id = 1; }\n");
                }
            }
            if (scenario === "file ordering" || scenario === "empty added file") {
                await writeFile(join(packageRoot, "another.ts"), scenario === "empty added file" ? "" : "export class Another {}\n");
                await git(["add", "--", "sdk"]);
            }
            if (scenario === "no newline mismatch") {
                await writeFile(source, "export class Staff {}");
            } else if (scenario === "replacement association") {
                await writeFile(source, "X\nmiddle\nY\n");
            }

            let expected = scenario === "missing HEAD" ? "expected diff\n" : (await git([
                "diff", "--no-color", "--no-ext-diff", "--no-textconv", "HEAD",
                ...(["zero context", "split hunks"].includes(scenario) ? ["--unified=0"] : []),
                "--", ":(top,literal)sdk/widget [test]",
            ])).stdout;
            if (scenario === "changed metadata") {
                expected = expected.replace(/^index .*$/m, "index 1111111..2222222 100644")
                    .replace(/^@@.*$/m, "@@ -1 +1 @@ different section heading");
            } else if (scenario === "different old position") {
                expected = expected.replace(/^@@.*$/m, "@@ -100 +1 @@");
            } else if (scenario === "different new position") {
                expected = expected.replace(/^@@.*$/m, "@@ -1 +100 @@");
            } else if (scenario === "file ordering") {
                expected = expected.split(/(?=^diff --git )/m).filter(Boolean).reverse().join("");
            } else if (scenario === "different deleted line") {
                expected = expected.replace("-export class Employee {}", "-export class Wrong {}");
            } else if (scenario === "no newline mismatch") {
                expected = expected.replace("\\ No newline at end of file\n", "");
            } else if (scenario === "malformed expected diff") {
                expected = expected.replace("+export class Staff {}\n", "");
            } else if (scenario === "missing file") {
                expected = expected.replaceAll("model.ts", "missing.ts");
            } else if (scenario === "different mode") {
                expected = expected.replace(/^index /m, "old mode 100644\nnew mode 100755\nindex ");
            }
            await writeFile(expectedFile, scenario === "CRLF expected diff" ? expected.replace(/\n/g, "\r\n") : expected);
            await writeFile(join(repository, "unrelated.txt"), "unrelated change\n");
            await writeFile(join(repository, "untracked-outside.txt"), "outside package\n");

            const failures: Partial<Record<typeof scenarios[number], RegExp>> = {
                "different changes": /does not match.*added line/,
                "extra changes": /does not match.*unexpected file change/,
                "extra changed line": /does not match.*added line/,
                "different deleted line": /does not match.*deleted line/,
                "no newline mismatch": /does not match.*added line/,
                "malformed expected diff": /Invalid expected diff.*incomplete hunk/,
                "missing file": /does not match.*expected file change is missing/,
                "different mode": /does not match.*file mode/,
                "different old position": /does not match.*old\/new lines.*expected 100\/1/,
                "different new position": /does not match.*old\/new lines.*expected 1\/100/,
                "replacement association": /does not match.*type delete, expected change/,
                "unchanged package": /no changes relative to HEAD/,
                "untracked file": /untracked files.*Stage new files/,
                "empty expected diff": /Expected diff file is empty/,
                "missing expected diff": /ENOENT/,
                "invalid package": /not a directory/,
                "outside repository": /not a git repository/i,
                "missing HEAD": /HEAD/,
            };
            if (scenario === "different changes") {
                await writeFile(source, "export class Wrong {}\n");
            } else if (scenario === "replacement association") {
                await writeFile(source, "middle\nX\nY\n");
            } else if (scenario === "extra changed line") {
                await writeFile(source, "export class Staff {}\nexport class Extra {}\n");
            } else if (scenario === "extra changes") {
                await writeFile(join(packageRoot, "extra.ts"), "extra\n");
                await git(["add", "--", "sdk"]);
            } else if (scenario === "unchanged package") {
                await writeFile(source, original);
            } else if (scenario === "untracked file") {
                await writeFile(join(packageRoot, "new.ts"), "new\n");
            } else if (scenario === "empty expected diff") {
                await writeFile(expectedFile, "");
            } else if (scenario === "missing expected diff") {
                await rm(expectedFile);
            }

            const packageArg = scenario === "invalid package" ? source
                : scenario === "outside repository" ? workspace : packageRoot;
            const indexBefore = await readFile(join(repository, ".git", "index"));
            const expectedFailure = failures[scenario];
            if (expectedFailure) {
                await assert.rejects(verifySdkDiff(packageArg, expectedFile), expectedFailure);
                if (scenario === "different changes") {
                    await assert.rejects(
                        execFile(process.execPath, [script, packageArg, expectedFile], { cwd: workspace }),
                        (error: unknown) => isExecError(error) && error.code === 1 && /does not match/.test(error.stderr),
                    );
                }
            } else {
                await verifySdkDiff(packageArg, expectedFile);
                if (scenario === "unstaged changes") {
                    const { stdout } = await execFile(process.execPath, [script, packageArg, expectedFile], { cwd: workspace });
                    assert.match(stdout, /SDK package diff matches/);
                }
            }
            assert.deepEqual(await readFile(join(repository, ".git", "index")), indexBefore);
        } finally {
            await rm(workspace, { recursive: true, force: true });
        }
    });

}

function patch(body: string, file = "model.ts"): string {
    return `diff --git a/${file} b/${file}\n--- a/${file}\n+++ b/${file}\n${body}`;
}

test("parseSdkDiff extracts additions, deletions, replacements, and repeated lines across hunks", () => {
    const files = parseSdkDiff(patch(
        "@@ -1,3 +1,3 @@\n-old\n+new\n context\n-repeat\n+repeat\n"
        + "@@ -10,0 +11,2 @@\n+repeat\n+\n",
    ));
    assert.deepEqual([...files.values()], [{
        oldPath: "model.ts", newPath: "model.ts", copy: false,
        edits: [
            {
                kind: "change", oldStart: 1, newStart: 1,
                oldLines: [{ text: "old", noNewline: false }],
                newLines: [{ text: "new", noNewline: false }],
            },
            {
                kind: "change", oldStart: 3, newStart: 3,
                oldLines: [{ text: "repeat", noNewline: false }],
                newLines: [{ text: "repeat", noNewline: false }],
            },
            {
                kind: "add", oldStart: 11, newStart: 11,
                oldLines: [],
                newLines: [{ text: "repeat", noNewline: false }, { text: "", noNewline: false }],
            },
        ],
    }]);
});

test("parseSdkDiff treats file-header-like lines inside hunks as changed content", () => {
    const [file] = parseSdkDiff(patch("@@ -1 +1 @@\n--- old text\n+++ new text\n")).values();
    assert.deepEqual(file.edits[0].oldLines, [{ text: "-- old text", noNewline: false }]);
    assert.deepEqual(file.edits[0].newLines, [{ text: "++ new text", noNewline: false }]);
});

test("parseSdkDiff decodes Git quoted UTF-8 paths and no-newline markers", () => {
    const name = '"sdk/\\303\\251\\tfile.ts"';
    const diff = `diff --git "a/sdk/\\303\\251\\tfile.ts" "b/sdk/\\303\\251\\tfile.ts"\n`
        + `--- ${name.replace('"sdk/', '"a/sdk/')}\n+++ ${name.replace('"sdk/', '"b/sdk/')}\n`
        + "@@ -1 +1 @@\n-old\n\\ No newline at end of file\n+new\n\\ No newline at end of file\n";
    const [file] = parseSdkDiff(diff).values();
    assert.equal(file.oldPath, "sdk/\u00e9\tfile.ts");
    assert.equal(file.newPath, "sdk/\u00e9\tfile.ts");
    assert.deepEqual(file.edits[0].oldLines, [{ text: "old", noNewline: true }]);
    assert.deepEqual(file.edits[0].newLines, [{ text: "new", noNewline: true }]);
});

test("parseSdkDiff merges adjacent replacements across hunk boundaries", () => {
    const combined = patch("@@ -1,2 +1,2 @@\n-a\n-b\n+x\n+y\n");
    const split = patch("@@ -1 +1 @@\n-a\n+x\n@@ -2 +2 @@\n-b\n+y\n");
    assert.deepEqual(parseSdkDiff(split), parseSdkDiff(combined));
});

test("parseSdkDiff tracks positions through additions, deletions, and context", () => {
    const [file] = parseSdkDiff(patch(
        "@@ -1,4 +1,4 @@\n+inserted\n first\n-deleted\n second\n-old\n+new\n",
    )).values();
    assert.deepEqual(file.edits.map(({ kind, oldStart, newStart }) => ({ kind, oldStart, newStart })), [
        { kind: "add", oldStart: 1, newStart: 1 },
        { kind: "delete", oldStart: 2, newStart: 3 },
        { kind: "change", oldStart: 4, newStart: 4 },
    ]);
});

test("parseSdkDiff normalizes zero-length ranges to insertion/deletion boundaries", () => {
    const [added] = parseSdkDiff(patch("@@ -0,0 +1 @@\n+first\n")).values();
    const [deleted] = parseSdkDiff(patch("@@ -1 +0,0 @@\n-first\n")).values();
    assert.equal(added.edits[0].kind, "add");
    assert.equal(deleted.edits[0].kind, "delete");
    assert.deepEqual([added.edits[0].oldStart, added.edits[0].newStart], [1, 1]);
    assert.deepEqual([deleted.edits[0].oldStart, deleted.edits[0].newStart], [1, 1]);
});

test("parseSdkDiff handles empty added/deleted files, mode changes, renames, and copies", () => {
    const files = [...parseSdkDiff(
        "diff --git a/new.ts b/new.ts\nnew file mode 100644\nindex 0000000..e69de29\n"
        + "diff --git a/old.ts b/old.ts\ndeleted file mode 100644\nindex e69de29..0000000\n"
        + "diff --git a/sdk/a b/file.ts b/sdk/a b/file.ts\nold mode 100644\nnew mode 100755\n"
        + "diff --git a/before.ts b/after.ts\nsimilarity index 100%\nrename from before.ts\nrename to after.ts\n"
        + "diff --git a/source.ts b/copy.ts\nsimilarity index 100%\ncopy from source.ts\ncopy to copy.ts\n",
    ).values()];
    assert.equal(files[0].oldPath, null);
    assert.equal(files[0].newMode, "100644");
    assert.equal(files[1].newPath, null);
    assert.equal(files[1].oldMode, "100644");
    assert.equal(files[2].oldPath, "sdk/a b/file.ts");
    assert.equal(files[2].newMode, "100755");
    assert.equal(files[3].oldPath, "before.ts");
    assert.equal(files[3].newPath, "after.ts");
    assert.equal(files[4].copy, true);
});

for (const [name, diff] of [
    ["empty patch", ""],
    ["not a patch", "arbitrary text\n"],
    ["binary patch", "diff --git a/image b/image\nBinary files a/image and b/image differ\n"],
    ["incomplete hunk", patch("@@ -1 +1 @@\n-old\n")],
    ["incorrect counts", patch("@@ -1 +0,0 @@\n+new\n")],
    ["extra hunk lines", patch("@@ -1 +1 @@\n-old\n+new\n+extra\n")],
    ["missing file headers", "diff --git a/file b/file\n@@ -1 +1 @@\n-old\n+new\n"],
    ["duplicate file", patch("@@ -1 +1 @@\n-old\n+new\n").repeat(2)],
    ["misplaced no-newline marker", patch("\\ No newline at end of file\n")],
    ["invalid hunk header", patch("@@ invalid @@\n")],
] as const) {
    test(`parseSdkDiff rejects ${name}`, () => {
        assert.throws(() => parseSdkDiff(diff), /Invalid diff:/);
    });
}

test("verifySdkDiff requires a package path and expected diff file", async () => {
    await assert.rejects(verifySdkDiff("", "expected.diff"), /Usage:/);
    await assert.rejects(verifySdkDiff("sdk", ""), /Usage:/);
    await assert.rejects(
        execFile(process.execPath, [script]),
        (error: unknown) => isExecError(error) && error.code === 1 && /Usage:/.test(error.stderr),
    );
});
