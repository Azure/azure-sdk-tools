const $ = (id) => document.getElementById(id);
const language = $("language");
const packageInput = $("package");
const searchButton = $("search");
const status = $("status");
const errorMessage = $("error");
const labels = {
    serviceId: "Service Tree ID",
    productId: "Product Service Tree ID",
    productType: "Product type",
    icmNote: "Assign IcM to",
    packageName: "Package",
    "System.Title": "Release Plan title",
    "System.Tags": "Tag",
};
let search;
let record;
let draft;
let canSave = false;
let busy = false;

function message(value) {
    errorMessage.hidden = true;
    status.textContent = value;
}

let retryAction = null;

function fail(error, retry = null) {
    status.textContent = "";
    const [summary, ...commands] = error.message.split("\n");
    $("error-text").textContent = summary;
    $("error-commands").textContent = commands.join("\n");
    $("error-help").hidden = !commands.length;
    $("copy-commands").hidden = !commands.length;
    retryAction = retry && ["auth", "ado_unreachable", "ado_request", "ado_response"].includes(error.code) ? retry : null;
    $("retry").hidden = !retryAction;
    errorMessage.hidden = false;
}

function setBusy(value) {
    busy = value;
    for (const control of document.querySelectorAll("button, input, select")) control.disabled = value;
    $("save").disabled ||= !canSave;
    $("confirm").disabled ||= !canSave;
}

async function request(route, payload) {
    const response = await fetch(route, payload === undefined ? {} : {
        method: "POST",
        headers: { "Content-Type": "application/json", "X-IcM-Canvas": "1" },
        body: JSON.stringify(payload),
    });
    const result = await response.json();
    if (!response.ok) {
        const error = new Error(result.message || "The canvas request failed. Search again.");
        error.code = result.code;
        throw error;
    }
    return result;
}

function resetResult(hint = "") {
    for (const id of ["matches", "result", "editor", "review"]) $(id).hidden = true;
    record = null;
    draft = null;
    canSave = false;
    message(hint);
}

function showRecord(item) {
    record = item;
    $("editor").hidden = true;
    $("review").hidden = true;
    $("result").hidden = false;
    $("plan-title").textContent = item.title;
    $("plan-link").href = item.url;
    $("plan-link").textContent = `Release Plan #${item.id}`;
    for (const [id, key] of Object.entries({
        "record-package": "packageName", "record-product-type": "productType",
        "record-service": "serviceId", "record-product": "productId", "record-note": "icmNote",
    })) {
        $(id).textContent = item[key] || "Not set";
        $(id).classList.toggle("unset", !item[key]);
    }
}

function showEditor(item, title) {
    $("editor-title").textContent = item ? "Update ownership" : "Add ownership";
    $("editor-package").textContent = item
        ? `${language.selectedOptions[0].textContent} / ${search.packageName}`
        : `Creates a new placeholder Release Plan for ${language.selectedOptions[0].textContent} / ${search.packageName}`;
    $("title-field").hidden = Boolean(item);
    $("title").value = title ?? "";
    $("service").value = item?.serviceId ?? "";
    $("product").value = item?.productId ?? "";
    $("note").value = item?.icmNote ?? "";
    $("preserve").hidden = !item;
    $("save").textContent = item ? "Review changes" : "Review placeholder";
    $("editor").hidden = false;
    $("review").hidden = true;
    canSave = true;
    $("save").disabled = busy;
}

function planButton(item, label, onSelect) {
    const button = document.createElement("button");
    button.type = "button";
    button.className = "choice";
    const name = document.createElement("span");
    name.className = "choice-name";
    name.textContent = label;
    const meta = document.createElement("span");
    meta.className = "choice-meta";
    const owners = [item.serviceId && "Service Tree ID set", item.productId && "Product Service Tree ID set", item.icmNote && `IcM: ${item.icmNote}`]
        .filter(Boolean).join(" \u00b7 ") || "No ownership set";
    meta.textContent = `#${item.id} ${item.title} \u2014 ${owners}`;
    button.append(name, meta);
    button.addEventListener("click", onSelect);
    return button;
}

function showLookup(result, changed = false) {
    if (result.record) {
        showRecord(result.record);
        message(changed ? "The Release Plan changed. Review the current values before updating again." : "Exact match found.");
    } else if (result.choices) {
        $("matches-title").textContent = "Choose a Release Plan";
        $("matches-help").textContent = "These exact matches share the newest creation time.";
        $("choices").replaceChildren(...result.choices.map((item) => planButton(item, item.title, () => {
            showRecord(item);
            message(`Selected Release Plan #${item.id}.`);
            $("edit").focus();
        })));
        $("matches").hidden = false;
        message(changed ? "The lookup changed. Choose a Release Plan before updating again." : "Multiple exact matches found.");
    } else if (changed) {
        message("The Release Plan is no longer the newest exact match. Search again before making changes.");
    } else {
        const partial = result.matches ?? [];
        if (partial.length) {
            $("matches-title").textContent = "Packages containing this name";
            $("matches-help").textContent = result.truncated
                ? `Showing the newest ${partial.length} package names. Refine your search to see others.`
                : "Newest Release Plan for each package, newest first. Choose one to see or update its ownership.";
            $("choices").replaceChildren(...partial.map((item) => planButton(item, item.packageName, () => {
                packageInput.value = item.packageName;
                void lookup();
            })));
            $("matches").hidden = false;
        }
        if (result.suggestedTitle) {
            showEditor(null, result.suggestedTitle);
            message(partial.length
                ? `No Release Plan uses exactly "${search.packageName}". Choose a package below, or use Add ownership to create a new placeholder Release Plan for "${search.packageName}".`
                : "No exact match found. Add ownership by creating a placeholder Release Plan.");
        } else {
            message("Too many Release Plans contain this name to confirm an exact match is missing. Refine your search.");
        }
    }
}

async function lookup() {
    if (busy) return;
    resetResult("Searching Release Plans...");
    search = { language: language.value, packageName: packageInput.value.trim() };
    setBusy(true);
    try {
        showLookup(await request("lookup", search));
    } catch (error) {
        fail(error, lookup);
    } finally {
        setBusy(false);
    }
}

function showReview(plan, payload) {
    const creating = payload.mode === "create";
    $("review-title").textContent = creating ? "Create this placeholder Release Plan?" : "Save these ownership changes?";
    $("review-target").textContent = creating ? "No existing Release Plan matches this package." : `Release Plan #${plan.record.id}`;
    $("confirm").textContent = creating ? "Create Release Plan" : "Save ownership";
    $("review-changes").replaceChildren(...plan.changes.map(({ key, from, to }) => {
        const row = document.createElement("div");
        const term = document.createElement("dt");
        const definition = document.createElement("dd");
        term.textContent = labels[key];
        if (key === "serviceId" || key === "productId") definition.className = "id";
        if (!creating) {
            const prior = document.createElement("span");
            prior.className = "prior";
            prior.textContent = `${from || "Not set"} \u2192 `;
            definition.append(prior);
        }
        definition.append(to);
        row.append(term, definition);
        return row;
    }));
    draft = { confirmation: plan.confirmation };
    $("editor").hidden = true;
    $("review").hidden = false;
    message("");
}

function formValues() {
    const input = {
        ...search,
        mode: record ? "update" : "create",
        ...(record ? { id: record.id, rev: record.rev } : { title: $("title").value }),
    };
    for (const [id, key] of [["service", "serviceId"], ["product", "productId"], ["note", "icmNote"]]) {
        const value = $(id).value.trim();
        if (value && value !== record?.[key]) input[key] = value;
    }
    return input;
}

$("search-form").addEventListener("submit", (event) => {
    event.preventDefault();
    void lookup();
});
for (const input of [language, packageInput]) {
    input.addEventListener("input", () => resetResult("Search to see the Release Plan for this package."));
}
$("edit").addEventListener("click", () => {
    draft = null;
    showEditor(record);
    message("");
    $("service").focus();
});
$("cancel").addEventListener("click", () => {
    $("editor").hidden = true;
    errorMessage.hidden = true;
    const target = record ? $("edit") : searchButton;
    target.focus();
    if (!record) message("Search again to start a new placeholder.");
});
$("back").addEventListener("click", () => {
    draft = null;
    $("review").hidden = true;
    $("editor").hidden = false;
    $("save").focus();
});
$("ownership-form").addEventListener("submit", async (event) => {
    event.preventDefault();
    if (busy || !canSave) return;
    const payload = formValues();
    setBusy(true);
    message("Checking the proposed changes...");
    try {
        const plan = await request("preview", payload);
        if (plan.status === "conflict") {
            resetResult();
            showLookup(plan.result, true);
        } else if (plan.status === "unchanged") {
            showRecord(plan.record);
            message("No ownership values changed.");
        } else {
            showReview(plan, payload);
        }
    } catch (error) {
        fail(error);
    } finally {
        setBusy(false);
        if (draft) $("back").focus();
    }
});
$("confirm").addEventListener("click", async () => {
    if (busy || !canSave || !draft) return;
    setBusy(true);
    message("Saving and verifying in Azure DevOps...");
    try {
        const saved = await request("save", draft);
        resetResult();
        if (saved.status === "conflict") {
            showLookup(saved.result, true);
        } else {
            showRecord(saved.record);
            message(saved.status === "unchanged" ? "No ownership values changed."
                : `${saved.status === "created" ? "Created the Release Plan" : "Updated ownership"}. The dashboard may take up to 1 hour to refresh.`);
        }
    } catch (error) {
        canSave = false;
        $("review").hidden = true;
        fail(error);
    } finally {
        setBusy(false);
    }
});

$("retry").addEventListener("click", () => {
    const action = retryAction;
    if (busy || !action) return;
    errorMessage.hidden = true;
    void action();
});
$("copy-commands").addEventListener("click", async () => {
    try {
        await navigator.clipboard.writeText($("error-commands").textContent);
        $("copy-commands").textContent = "Copied";
    } catch {
        getSelection().selectAllChildren($("error-commands"));
        $("copy-commands").textContent = "Press Ctrl+C to copy";
    }
    setTimeout(() => { $("copy-commands").textContent = "Copy commands"; }, 2000);
});

async function loadConfig() {
    try {
        const { options, initial } = await request("config");
        language.replaceChildren(...options.map(({ id, label }) => new Option(label, id)));
        language.disabled = false;
        searchButton.disabled = false;
        if (initial) {
            language.value = initial.language;
            packageInput.value = initial.packageName;
            await lookup();
        } else {
            message("Enter a full or partial package name and select its SDK language.");
        }
    } catch (error) {
        fail(error, loadConfig);
    }
}

await loadConfig();
