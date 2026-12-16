import assert from "node:assert/strict";
import { readFile } from "node:fs/promises";
import test from "node:test";
import { createAdoRequest } from "./ado.mjs";
import { createOwnershipService } from "./ownership.mjs";
import { startServer } from "./server.mjs";

const search = { language: "java", packageName: "azure-contoso-widgets" };
const serviceId = "55555555-5555-4555-8555-555555555555";
const productId = "66666666-6666-4666-8666-666666666666";
const packageField = "Custom.JavaPackageName";

function item(id, date, fields = {}) {
    return {
        id,
        rev: 1,
        fields: {
            "System.Title": "Contoso Widgets",
            "System.State": "New",
            "System.CreatedDate": date,
            "System.TeamProject": "Release",
            "System.WorkItemType": "Release Plan",
            [packageField]: search.packageName,
            ...fields,
        },
    };
}

function fixture(initial = []) {
    const calls = [];
    const items = structuredClone(initial);
    const request = async (path, args) => {
        calls.push({ path, ...args });
        if (path === "wiql") return { workItems: items.map(({ id }) => ({ id })) };
        if (path === "workitemsbatch") return { value: [...items].reverse() };
        const id = Number(path.split("/").at(-1));
        if (!args) return items.find((entry) => entry.id === id);
        const saved = args.method === "POST"
            ? item(42, "2026-03-02T00:00:00Z")
            : items.find((entry) => entry.id === id);
        if (args.method === "POST") items.unshift(saved);
        for (const { op, path, value } of args.body) {
            if (op === "test") assert.equal(saved.rev, value);
            else saved.fields[path.slice("/fields/".length)] = value;
        }
        saved.rev++;
        return { id: saved.id };
    };
    return { calls, items, service: createOwnershipService(request) };
}

test("the bundled Azure Boards configuration matches the skill reference", async () => {
    const read = async (path) => JSON.parse(await readFile(new URL(path, import.meta.url), "utf8"));
    assert.deepEqual(await read("./azure-boards.json"),
        await read("../../skills/azsdk-update-package-icm-ownership/references/azure-boards.json"));
});

test("lookup requires a safe exact name and returns only the newest exact matches even when batches are unordered", async () => {
    const { service, calls } = fixture([
        item(9, "2026-03-05T00:00:00Z", { [packageField]: `${search.packageName}-extra` }),
        item(8, "2026-03-04T00:00:00Z", { "System.Tags": "Release Planner App Test" }),
        item(7, "2026-03-03T00:00:00Z"),
        item(6, "2026-03-03T00:00:00Z"),
        item(2, "2026-03-01T00:00:00Z"),
    ]);
    await assert.rejects(service.lookup({ ...search, packageName: "' OR 'x" }), { code: "invalid_input" });
    assert.equal(calls.length, 0);
    const result = await service.lookup({ ...search, packageName: ` ${search.packageName} ` });
    assert.match(calls[0].body.query, /\[Custom\.JavaPackageName\] CONTAINS 'azure-contoso-widgets'.*CreatedDate\] DESC, \[System.Id\] DESC/);
    assert.deepEqual(result.choices.map(({ id }) => id), [7, 6]);
});

test("create reviews without writing, applies only the provided ownership fields, and re-reads the plan", async () => {
    const { service, calls } = fixture();
    const input = { ...search, mode: "create", productId };
    await assert.rejects(service.preview({ ...search, mode: "create" }), { code: "invalid_input" });
    const review = await service.preview(input);
    assert.equal(review.status, "review");
    assert.ok(calls.every(({ path }) => path === "wiql"));
    const saved = await service.save(input);
    assert.equal(saved.status, "created");
    assert.equal(saved.record.title, search.packageName);
    assert.equal(saved.record.productId, productId);
    const mutation = calls.find(({ patch }) => patch);
    assert.equal(mutation.path, "workitems/$Release%20Plan");
    assert.deepEqual(mutation.body.map(({ path, value }) => [path, value]), [
        ["/fields/System.Title", search.packageName],
        ["/fields/System.Tags", "placeholder release plan"],
        [`/fields/${packageField}`, search.packageName],
        ["/fields/Custom.ProductServiceTreeID", productId],
        ["/fields/Custom.ProductType", "Offering"],
    ]);
    assert.equal(calls.at(-1).path, "workitems/42");
    assert.equal((await service.save(input)).status, "conflict");
    assert.equal(calls.filter(({ patch }) => patch).length, 1);
});

test("updates guard the reviewed revision and leave omitted fields in place", async () => {
    const { service, calls } = fixture([
        item(7, "2026-03-03T00:00:00Z", { "Custom.ServiceTreeID": serviceId, "Custom.IcmNote": "Contoso\\Queue" }),
    ]);
    const input = { ...search, mode: "update", id: 7, rev: 1, productId, icmNote: "" };
    const review = await service.preview(input);
    assert.deepEqual(review.changes.map(({ key }) => key), ["productId", "productType"]);
    const result = await service.save(input);
    assert.equal(result.record.icmNote, "Contoso\\Queue");
    assert.equal(result.record.serviceId, serviceId);
    assert.deepEqual(calls.find(({ method }) => method === "PATCH").body[0], { op: "test", path: "/rev", value: 1 });
    const conflict = await service.save(input);
    assert.equal(conflict.status, "conflict");
    assert.equal(conflict.result.record.rev, 2);
    assert.equal(calls.filter(({ method }) => method === "PATCH").length, 1);
});

test("authentication failures never turn into missing plans", async () => {
    const request = createAdoRequest({
        env: { AZSDK_ADO_TOKEN: "synthetic-token" },
        fetchResponse: async () => new Response(null, { status: 403 }),
    });
    await assert.rejects(createOwnershipService(request).lookup(search), { code: "auth" });
});

test("loopback saves require a one-use confirmation bound to the reviewed inputs", async (t) => {
    const { service, calls } = fixture();
    const { server, url } = await startServer(service, search);
    t.after(() => new Promise((resolve) => server.close(resolve)));
    const config = await (await fetch(`${url}config`)).json();
    assert.deepEqual(config.initial, search);
    assert.equal(config.options.length, 7);
    const post = (route, body, origin = new URL(url).origin) => fetch(`${url}${route}`, {
        method: "POST",
        headers: { "Content-Type": "application/json", "X-IcM-Canvas": "1", Origin: origin },
        body: JSON.stringify(body),
    });
    const input = { ...search, mode: "create", serviceId };
    assert.equal((await post("save", input)).status, 400);
    const review = await (await post("preview", input)).json();
    const confirmation = { confirmation: review.confirmation, productId };
    assert.equal((await post("save", confirmation, "https://example.com")).status, 403);
    const saved = await (await post("save", confirmation)).json();
    assert.equal(saved.status, "created");
    assert.equal(saved.record.productId, "");
    assert.equal((await post("save", confirmation)).status, 400);
    assert.equal(calls.filter(({ patch }) => patch).length, 1);
});
