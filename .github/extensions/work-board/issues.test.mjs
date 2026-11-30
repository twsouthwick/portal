import assert from "node:assert/strict";
import { test } from "node:test";
import { buildBoard, columnFor, inScope, normalize } from "./issues.mjs";

const node = (number, extra = {}) => ({
    id: `I_${number}`, number, title: `Issue ${number}`, url: `https://example/${number}`, state: "OPEN",
    issueType: { name: "Task" }, parent: null, subIssuesSummary: { total: 0, completed: 0 },
    blockedBy: { nodes: [] }, assignees: { nodes: [] }, projectItems: { nodes: [] }, ...extra,
});

test("normalize keeps only open blockers and the requested project's status", () => {
    const issue = normalize(node(5, {
        blockedBy: { nodes: [{ number: 1, state: "OPEN" }, { number: 2, state: "CLOSED" }] },
        projectItems: { nodes: [
            { id: "other", project: { number: 2 }, fieldValueByName: { name: "Done" } },
            { id: "mine", project: { number: 1 }, fieldValueByName: { name: "In Progress" } },
        ] },
    }), 1);
    assert.deepEqual(issue.blockedBy, [1]);
    assert.equal(issue.projectItemId, "mine");
    assert.equal(issue.projectStatus, "In Progress");
});

test("columnFor prefers closed, then In Progress, then open blockers", () => {
    const base = normalize(node(1), 1);
    assert.equal(columnFor(base), "Todo");
    assert.equal(columnFor({ ...base, blockedBy: [2] }), "Blocked");
    assert.equal(columnFor({ ...base, blockedBy: [2], projectStatus: "In Progress" }), "In Progress");
    assert.equal(columnFor({ ...base, state: "CLOSED", projectStatus: "In Progress" }), "Done");
});

test("inScope returns the scope issue and all transitive sub-issues", () => {
    const issues = [
        normalize(node(1, { issueType: { name: "Epic" } }), 1),
        normalize(node(2, { issueType: { name: "Feature" }, parent: { number: 1 } }), 1),
        normalize(node(3, { parent: { number: 2 } }), 1),
        normalize(node(4), 1),
    ];
    assert.deepEqual(inScope(issues, 2).map((i) => i.number), [2, 3]);
    assert.deepEqual(inScope(issues, 1).map((i) => i.number), [1, 2, 3]);
    assert.equal(inScope(issues, null).length, 4);
    const board = buildBoard(issues);
    assert.deepEqual(board.scopes.map((s) => s.number), [1, 2]);
    assert.equal(board.cards.find((c) => c.number === 3).parentTitle, "Issue 2");
});
