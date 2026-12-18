import boards from "./azure-boards.json" with { type: "json" };

export const { languages } = boards;
export const projectUrl = `${boards.organizationUrl}/${boards.project}`;
const fields = boards.ownershipFields;
const packagePattern = new RegExp(boards.packagePattern);
const scanLimit = 1000;
const partialLimit = 25;
const guid = /^[0-9a-f]{8}-(?:[0-9a-f]{4}-){3}[0-9a-f]{12}$/i;

export class OwnershipError extends Error {
    constructor(code, message) {
        super(message);
        this.code = code;
    }
}

function text(value, label, maxLength) {
    if (value === undefined) return "";
    if (typeof value !== "string" || value.trim().length > maxLength || /[\u0000-\u001f\u007f]/.test(value.trim())) {
        throw new OwnershipError("invalid_input", `${label} must be a single line of at most ${maxLength} characters.`);
    }
    return value.trim();
}

export function readLookup(input) {
    const language = input?.language;
    if (typeof language !== "string" || !Object.hasOwn(languages, language)) {
        throw new OwnershipError("invalid_input", "Select an SDK language.");
    }
    const packageName = text(input.packageName, "Package name", 200);
    if (!packagePattern.test(packageName)) {
        throw new OwnershipError("invalid_input", "Enter one package name using letters, digits, or @/._-.");
    }
    return { language, packageName };
}

function checkItem(item, expectedId) {
    if (item?.id !== expectedId || !Number.isSafeInteger(item.rev) || item.rev < 1 ||
        item.fields?.["System.WorkItemType"] !== boards.workItemType || item.fields["System.TeamProject"] !== boards.project ||
        typeof item.fields["System.Title"] !== "string") {
        throw new OwnershipError("ado_response", "Azure DevOps returned an incomplete Release Plan. Search again.");
    }
    return item;
}

function matches(item, field, packageName) {
    const value = item.fields[field];
    if (typeof value !== "string") {
        throw new OwnershipError("ado_response", "A candidate no longer has a package name. Search again.");
    }
    const tags = item.fields["System.Tags"] ?? "";
    return value.trim().toLowerCase() === packageName.toLowerCase() &&
        !tags.toLowerCase().includes(boards.excludedTag.toLowerCase());
}

function details(item, field) {
    return {
        id: item.id,
        rev: item.rev,
        url: `${projectUrl}/_workitems/edit/${item.id}`,
        title: item.fields["System.Title"],
        packageName: item.fields[field],
        ...Object.fromEntries(Object.entries(fields).map(([key, name]) => [key, item.fields[name] ?? ""])),
    };
}

function patchField(field, value) {
    return { op: "add", path: `/fields/${field}`, value };
}

function ownershipPatch(input, current) {
    const serviceId = text(input.serviceId, "Service Tree ID", 36);
    const productId = text(input.productId, "Product Service Tree ID", 36);
    const icmNote = text(input.icmNote, "Assign IcM to", 255);
    for (const [label, value] of [["Service Tree ID", serviceId], ["Product Service Tree ID", productId]]) {
        if (value && !guid.test(value)) throw new OwnershipError("invalid_input", `${label} must be a GUID.`);
    }
    if (![serviceId || current?.serviceId, productId || current?.productId].some((value) => guid.test(value ?? ""))) {
        throw new OwnershipError("invalid_input", "Provide a Service Tree ID or Product Service Tree ID.");
    }
    const productType = productId ? boards.defaultProductType : "";
    return Object.entries({ serviceId, productId, icmNote, productType })
        .filter(([key, value]) => value && (
            key === "serviceId" || key === "productId"
                ? value.toLowerCase() !== current?.[key]?.toLowerCase()
                : value !== current?.[key]
        ))
        .map(([key, value]) => patchField(fields[key], value));
}

export function createOwnershipService(request) {
    const creating = new Set();
    const readItem = async (id) => checkItem(await request(`workitems/${id}`), id);

    async function lookup(input) {
        const { language, packageName } = readLookup(input);
        const field = languages[language].field;
        // CONTAINS also returns longer names; exact matches are selected below.
        const query = boards.lookupQuery.replace("{{field}}", () => field)
            .replace("{{package}}", () => packageName.replaceAll("'", "''"));
        const result = await request("wiql", { method: "POST", body: { query } });
        if (!Array.isArray(result?.workItems) || result.workItems.some((item) => !Number.isSafeInteger(item?.id) || item.id < 1)) {
            throw new OwnershipError("ado_response", "Azure DevOps returned an invalid lookup result. Search again.");
        }
        const ids = result.workItems.map(({ id }) => id);
        const newest = [];
        const partial = new Map();
        let newestDate;
        // Bound partial-name scans; an incomplete scan never counts as a missing plan.
        const scanned = ids.slice(0, scanLimit);
        for (let offset = 0; offset < scanned.length; offset += 200) {
            const batch = scanned.slice(offset, offset + 200);
            const result = await request("workitemsbatch", {
                method: "POST",
                body: {
                    ids: batch,
                    fields: ["System.Title", "System.TeamProject", "System.WorkItemType",
                        "System.Tags", "System.CreatedDate", field, ...Object.values(fields)],
                    errorPolicy: "Fail",
                },
            });
            if (!Array.isArray(result?.value)) {
                throw new OwnershipError("ado_response", "Azure DevOps returned an invalid batch result. Search again.");
            }
            const byId = new Map(result.value.map((item) => [item.id, item]));
            for (const id of batch) {
                const item = checkItem(byId.get(id), id);
                const date = Date.parse(item.fields["System.CreatedDate"]);
                if (!Number.isFinite(date)) {
                    throw new OwnershipError("ado_response", "Azure DevOps returned a plan without a creation date. Search again.");
                }
                if (newest.length && date < newestDate) return found(newest);
                if (matches(item, field, packageName)) {
                    newestDate ??= date;
                    newest.push(details(item, field));
                } else if (!newest.length) {
                    const key = item.fields[field].trim().toLowerCase();
                    if (!partial.has(key) && partial.size < partialLimit) partial.set(key, details(item, field));
                }
            }
        }
        if (newest.length) return found(newest);
        const truncated = ids.length > scanned.length;
        return {
            record: null,
            matches: [...partial.values()],
            ...(truncated ? { truncated } : { suggestedTitle: packageName }),
        };
    }
    function found(newest) {
        return newest.length === 1 ? { record: newest[0] } : { record: null, choices: newest };
    }

    async function prepare(input) {
        const search = readLookup(input);
        const isCreate = input.mode === "create";
        if (!isCreate && (input.mode !== "update" || !Number.isSafeInteger(input.id) || input.id < 1 ||
            !Number.isSafeInteger(input.rev) || input.rev < 1)) {
            throw new OwnershipError("invalid_input", "Search for the package before updating ownership.");
        }
        const result = await lookup(search);
        const record = result.record ?? result.choices?.find(({ id }) => id === input.id);
        if (isCreate ? !result.suggestedTitle : record?.id !== input.id || record?.rev !== input.rev) {
            return { status: "conflict", result };
        }
        const changes = ownershipPatch(input, record);
        if (!isCreate && !changes.length) return { status: "unchanged", record };
        const field = languages[search.language].field;
        const patch = isCreate ? [
            patchField("System.Title", text(input.title, "Release Plan title", 255) || result.suggestedTitle),
            patchField("System.Tags", boards.placeholderTag),
            patchField(field, search.packageName),
            ...changes,
        ] : changes;
        return { status: "review", record, changes: patch.map(({ path, value }) => {
            const name = path.slice("/fields/".length);
            const key = Object.keys(fields).find((key) => fields[key] === name);
            return { key: key ?? (name === field ? "packageName" : name), from: record?.[key] ?? "", to: value };
        }), patch };
    }

    async function preview(input) {
        const { patch, ...review } = await prepare(input);
        return review;
    }

    async function save(input) {
        const search = readLookup(input);
        const field = languages[search.language].field;
        const isCreate = input.mode === "create";
        const key = `${search.language}:${search.packageName.toLowerCase()}`;
        if (isCreate && creating.has(key)) {
            throw new OwnershipError("conflict", "A Release Plan for this package is already being created. Search again.");
        }
        if (isCreate) creating.add(key);
        try {
            const plan = await prepare(input);
            if (plan.status !== "review") return plan;
            const { patch, record } = plan;
            let saved;
            try {
                if (isCreate) {
                    saved = await request(`workitems/$${encodeURIComponent(boards.workItemType)}`, {
                        method: "POST",
                        patch: true,
                        body: patch,
                    });
                } else {
                    saved = await request(`workitems/${record.id}`, {
                        method: "PATCH",
                        patch: true,
                        body: [{ op: "test", path: "/rev", value: record.rev }, ...patch],
                    });
                }
            } catch (error) {
                // Some revision-test failures are returned as HTTP 400 rather than 409/412.
                if (!isCreate && [400, 409, 412].includes(error.status)) {
                    const latest = await lookup(search);
                    const current = latest.record ?? latest.choices?.find(({ id }) => id === record.id);
                    if (current?.id !== record.id || current?.rev !== record.rev) {
                        return { status: "conflict", result: latest };
                    }
                }
                throw error;
            }
            try {
                const id = isCreate ? saved?.id : record.id;
                if (!Number.isSafeInteger(id) || id < 1) throw new Error("Missing work item ID.");
                const item = await readItem(id);
                if (!matches(item, field, search.packageName) ||
                    patch.some(({ path, value }) => {
                        const name = path.slice("/fields/".length);
                        const actual = item.fields[name];
                        if (name === "System.Tags") return !actual?.split(";").some((tag) => tag.trim() === value);
                        if ([fields.serviceId, fields.productId].includes(name)) return actual?.toLowerCase() !== value.toLowerCase();
                        return actual !== value;
                    })) throw new Error("Saved work item fields differ from the requested values.");
                return { status: isCreate ? "created" : "updated", record: details(item, field) };
            } catch {
                throw new OwnershipError("verify_save", "Azure DevOps accepted the save, but the result could not be reloaded. Search again before retrying.");
            }
        } finally {
            if (isCreate) creating.delete(key);
        }
    }

    return { lookup, preview, save };
}
