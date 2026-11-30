// Extension: work-board
// Kanban board of the repository's GitHub issues (Epic → Feature → User Story/Task),
// with "blocked by" links and Project status.

import { readFile } from "node:fs/promises";
import { createServer } from "node:http";
import { dirname, join } from "node:path";
import { fileURLToPath } from "node:url";
import { CanvasError, createCanvas, joinSession } from "@microsoft/copilot-sdk/extension";
import { SETTABLE, buildBoard, fetchIssues, fetchProject, inScope, normalize, resolveRepo, setStatus } from "./issues.mjs";

const here = dirname(fileURLToPath(import.meta.url));
const repoRoot = join(here, "..", "..", "..");
const boardHtml = join(here, "board.html");
const DEFAULT_PROJECT = 1;
const CACHE_MS = 15_000;

const servers = new Map(); // instanceId → { server, url, project }
const clients = new Set(); // SSE responses across all instances
const cache = new Map(); // project number → { at, data }
let repoPromise = null;

function repo() {
    repoPromise ??= resolveRepo(repoRoot).catch((error) => {
        repoPromise = null;
        throw error;
    });
    return repoPromise;
}

async function load(projectNumber, force = false) {
    const hit = cache.get(projectNumber);
    if (!force && hit && Date.now() - hit.at < CACHE_MS) return hit.data;
    const r = await repo();
    const [nodes, project] = await Promise.all([fetchIssues(r, repoRoot), fetchProject(r.owner, projectNumber, repoRoot)]);
    const data = { repo: r, project, issues: nodes.map((n) => normalize(n, projectNumber)) };
    cache.set(projectNumber, { at: Date.now(), data });
    return data;
}

async function board(projectNumber, scope, force) {
    const data = await load(projectNumber, force);
    const full = buildBoard(data.issues);
    const cards = new Set(inScope(data.issues, scope ?? null).map((i) => i.number));
    return {
        repo: `${data.repo.owner}/${data.repo.name}`,
        project: { number: projectNumber, title: data.project.title },
        scope: scope ?? null,
        columns: full.columns,
        scopes: full.scopes,
        cards: full.cards.filter((c) => cards.has(c.number)),
    };
}

async function move(projectNumber, number, status) {
    const data = await load(projectNumber, true);
    const issue = data.issues.find((i) => i.number === number);
    if (!issue) {
        const err = new Error(`Issue #${number} was not found.`);
        err.code = "unknown_issue";
        throw err;
    }
    const result = await setStatus({ issue, status, project: data.project, cwd: repoRoot });
    cache.delete(projectNumber);
    for (const res of clients) res.write("event: changed\ndata: {}\n\n");
    return result;
}

function sendJson(res, status, body) {
    res.writeHead(status, { "Content-Type": "application/json; charset=utf-8", "Cache-Control": "no-store" });
    res.end(JSON.stringify(body));
}

async function readBody(req) {
    const chunks = [];
    for await (const chunk of req) chunks.push(chunk);
    return JSON.parse(Buffer.concat(chunks).toString("utf8") || "{}");
}

const errorStatus = { invalid_status: 400, unknown_issue: 404, project_not_found: 404, gh_failed: 502 };

async function handle(entry, req, res) {
    const url = new URL(req.url, "http://127.0.0.1");
    try {
        if (req.method === "GET" && url.pathname === "/") {
            res.writeHead(200, { "Content-Type": "text/html; charset=utf-8", "Cache-Control": "no-store" });
            res.end(await readFile(boardHtml, "utf8"));
        } else if (req.method === "GET" && url.pathname === "/api/board") {
            const scope = url.searchParams.get("scope");
            sendJson(res, 200, await board(entry.project, scope ? Number(scope) : null, url.searchParams.has("force")));
        } else if (req.method === "POST" && url.pathname === "/api/status") {
            const { number, status } = await readBody(req);
            sendJson(res, 200, await move(entry.project, Number(number), status));
        } else if (req.method === "GET" && url.pathname === "/events") {
            res.writeHead(200, { "Content-Type": "text/event-stream", "Cache-Control": "no-store", Connection: "keep-alive" });
            res.write(": connected\n\n");
            clients.add(res);
            req.on("close", () => clients.delete(res));
        } else {
            sendJson(res, 404, { error: "Not found" });
        }
    } catch (error) {
        sendJson(res, errorStatus[error.code] ?? 500, { error: error.message, code: error.code });
    }
}

async function startServer(project) {
    const entry = { project };
    entry.server = createServer((req, res) => void handle(entry, req, res));
    await new Promise((resolve) => entry.server.listen(0, "127.0.0.1", resolve));
    const address = entry.server.address();
    entry.url = `http://127.0.0.1:${typeof address === "object" && address ? address.port : 0}/`;
    return entry;
}

function projectFor(ctx) {
    return servers.get(ctx.instanceId)?.project ?? DEFAULT_PROJECT;
}

function wrap(fn) {
    return async (ctx) => {
        try {
            return await fn(ctx);
        } catch (error) {
            throw new CanvasError(error.code ?? "failed", error.message);
        }
    };
}

await joinSession({
    canvases: { definitions: [
        createCanvas({
            id: "work-board",
            displayName: "Work board",
            description: "Kanban board of this repository's GitHub issues (Epic/Feature/User Story/Task) with blockers and Project status.",
            inputSchema: {
                type: "object",
                properties: {
                    project: { type: "integer", minimum: 1, description: "Owner Project (v2) number for status. Defaults to 1." },
                    scope: { type: "integer", minimum: 1, description: "Initial Epic/Feature issue number to filter to." },
                },
                additionalProperties: false,
            },
            actions: [
                {
                    name: "get_board",
                    description: "Return issues grouped by column (Todo, Blocked, In Progress, Done), optionally limited to an Epic/Feature and its sub-issues.",
                    inputSchema: {
                        type: "object",
                        properties: {
                            scope: { type: "integer", minimum: 1, description: "Epic/Feature issue number." },
                            includeDone: { type: "boolean", description: "Include closed issues. Default false." },
                        },
                        additionalProperties: false,
                    },
                    handler: wrap(async (ctx) => {
                        const { scope, includeDone } = ctx.input ?? {};
                        const b = await board(projectFor(ctx), scope ?? null, true);
                        const columns = {};
                        for (const card of b.cards) {
                            if (card.column === "Done" && !includeDone) continue;
                            (columns[card.column] ??= []).push({
                                number: card.number, title: card.title, type: card.type, parent: card.parent, blockedBy: card.blockedBy,
                            });
                        }
                        return { repo: b.repo, project: b.project, scope: b.scope, columns };
                    }),
                },
                {
                    name: "set_status",
                    description: "Move an issue: Todo/In Progress set Project status (reopening if closed); Done closes it as completed. Blocked is derived from open blockers and cannot be set.",
                    inputSchema: {
                        type: "object",
                        properties: {
                            number: { type: "integer", minimum: 1 },
                            status: { type: "string", enum: SETTABLE },
                        },
                        required: ["number", "status"],
                        additionalProperties: false,
                    },
                    handler: wrap(async (ctx) => move(projectFor(ctx), ctx.input.number, ctx.input.status)),
                },
            ],
            open: async (ctx) => {
                const project = ctx.input?.project ?? DEFAULT_PROJECT;
                let entry = servers.get(ctx.instanceId);
                if (!entry) {
                    entry = await startServer(project);
                    servers.set(ctx.instanceId, entry);
                }
                entry.project = project;
                const scope = ctx.input?.scope;
                return { title: "Work board", url: scope ? `${entry.url}?scope=${scope}` : entry.url };
            },
            onClose: async (ctx) => {
                const entry = servers.get(ctx.instanceId);
                if (!entry) return;
                servers.delete(ctx.instanceId);
                entry.server.closeAllConnections?.();
                await new Promise((resolve) => entry.server.close(() => resolve()));
            },
        }),
    ] },
});
