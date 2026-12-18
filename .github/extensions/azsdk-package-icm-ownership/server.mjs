import { randomBytes } from "node:crypto";
import { readFile } from "node:fs/promises";
import { createServer } from "node:http";
import { languages, OwnershipError } from "./ownership.mjs";

const assets = new Map([
    ["", ["index.html", "text/html"]],
    ["ui.css", ["ui.css", "text/css"]],
    ["ui.mjs", ["ui.mjs", "text/javascript"]],
]);
const jsonType = "application/json; charset=utf-8";

async function readJson(req) {
    const bytes = [];
    let length = 0;
    for await (const chunk of req) {
        length += chunk.length;
        if (length <= 4096) bytes.push(chunk);
    }
    if (length > 4096) throw new OwnershipError("invalid_input", "The form is too large.");
    let body;
    try {
        body = JSON.parse(Buffer.concat(bytes).toString("utf8"));
    } catch {
        throw new OwnershipError("invalid_input", "The form could not be read.");
    }
    if (!body || typeof body !== "object" || Array.isArray(body)) {
        throw new OwnershipError("invalid_input", "The form could not be read.");
    }
    return body;
}

export async function startServer(service, initial) {
    const routes = new Map(await Promise.all([...assets].map(async ([route, [file, type]]) =>
        [route, [await readFile(new URL(file, import.meta.url)), `${type}; charset=utf-8`]])));
    const prefix = `/${randomBytes(24).toString("hex")}/`;
    let pending;
    let host;
    const server = createServer(async (req, res) => {
        res.setHeader("Cache-Control", "no-store");
        res.setHeader("Referrer-Policy", "no-referrer");
        res.setHeader("X-Content-Type-Options", "nosniff");
        res.setHeader("Content-Security-Policy", "default-src 'none'; script-src 'self'; style-src 'self' 'unsafe-inline'; connect-src 'self'; base-uri 'none'; form-action 'none'");
        if (req.headers.host !== host || !req.url?.startsWith(prefix)) {
            res.writeHead(404).end();
            return;
        }
        const route = req.url.slice(prefix.length);
        if (req.method === "GET" && routes.has(route)) {
            const [file, type] = routes.get(route);
            res.writeHead(200, { "Content-Type": type }).end(file);
            return;
        }
        if (req.method === "GET" && route === "config") {
            const options = Object.entries(languages).map(([id, { label }]) => ({ id, label }));
            res.writeHead(200, { "Content-Type": jsonType }).end(JSON.stringify({ options, initial }));
            return;
        }
        if (req.method !== "POST" || !["lookup", "preview", "save"].includes(route)) {
            res.writeHead(404).end();
            return;
        }
        // The unguessable path and non-simple header keep other sites from driving the loopback API.
        if (req.headers["x-icm-canvas"] !== "1" || req.headers["content-type"] !== "application/json" ||
            (req.headers.origin && req.headers.origin !== `http://${host}`)) {
            res.writeHead(403).end();
            return;
        }
        try {
            const input = await readJson(req);
            let result;
            if (route === "preview") {
                pending = undefined;
                result = await service.preview(input);
                if (result.status === "review") {
                    pending = { confirmation: randomBytes(24).toString("hex"), input };
                    result = { ...result, confirmation: pending.confirmation };
                }
            } else if (route === "save") {
                if (!pending || input.confirmation !== pending.confirmation) {
                    throw new OwnershipError("invalid_input", "Review the proposed changes before confirming the save.");
                }
                const confirmed = pending.input;
                pending = undefined;
                result = await service.save(confirmed);
            } else {
                pending = undefined;
                result = await service.lookup(input);
            }
            res.writeHead(200, { "Content-Type": jsonType }).end(JSON.stringify(result));
        } catch (error) {
            const known = error instanceof OwnershipError;
            const code = known ? error.code : "unexpected";
            const message = known ? error.message : "The request failed unexpectedly. Search again before retrying.";
            const status = code === "invalid_input" ? 400 : code === "conflict" ? 409 : known ? 502 : 500;
            res.writeHead(status, { "Content-Type": jsonType }).end(JSON.stringify({ code, message }));
        }
    });
    await new Promise((resolve, reject) => {
        server.once("error", reject);
        server.listen(0, "127.0.0.1", resolve);
    });
    host = `127.0.0.1:${server.address().port}`;
    return { server, url: `http://${host}${prefix}` };
}
