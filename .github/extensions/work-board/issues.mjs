// GitHub Issues data access for the work board, via the authenticated `gh` CLI.

import { execFile } from "node:child_process";

export const COLUMNS = ["Todo", "Blocked", "In Progress", "Done"];
export const SETTABLE = ["Todo", "In Progress", "Done"];

function gh(args, cwd) {
    return new Promise((resolve, reject) => {
        execFile("gh", args, { cwd, maxBuffer: 32 * 1024 * 1024 }, (error, stdout, stderr) => {
            if (error) {
                const err = new Error((stderr || error.message).trim());
                err.code = "gh_failed";
                reject(err);
            } else {
                resolve(stdout);
            }
        });
    });
}

async function graphql(query, variables, cwd) {
    const args = ["api", "graphql", "-f", `query=${query}`];
    for (const [key, value] of Object.entries(variables)) {
        args.push(typeof value === "number" ? "-F" : "-f", `${key}=${value}`);
    }
    const out = JSON.parse(await gh(args, cwd));
    if (out.errors?.length) {
        const err = new Error(out.errors.map((e) => e.message).join("; "));
        err.code = "gh_failed";
        throw err;
    }
    return out.data;
}

export async function resolveRepo(cwd) {
    const [owner, name] = (await gh(["repo", "view", "--json", "nameWithOwner", "-q", ".nameWithOwner"], cwd)).trim().split("/");
    return { owner, name };
}

const ISSUES_QUERY = `query($owner:String!,$name:String!,$after:String){
  repository(owner:$owner,name:$name){
    issues(first:100,after:$after,orderBy:{field:UPDATED_AT,direction:DESC}){
      pageInfo{hasNextPage endCursor}
      nodes{
        id number title url state closedAt updatedAt
        issueType{name}
        parent{number}
        subIssuesSummary{total completed}
        blockedBy(first:20){nodes{number state}}
        assignees(first:5){nodes{login}}
        projectItems(first:10){nodes{id project{number} fieldValueByName(name:"Status"){... on ProjectV2ItemFieldSingleSelectValue{name}}}}
      }
    }
  }
}`;

export async function fetchIssues(repo, cwd) {
    const nodes = [];
    let after = null;
    do {
        const vars = { owner: repo.owner, name: repo.name };
        if (after) vars.after = after;
        const page = (await graphql(ISSUES_QUERY, vars, cwd)).repository.issues;
        nodes.push(...page.nodes);
        after = page.pageInfo.hasNextPage ? page.pageInfo.endCursor : null;
    } while (after);
    return nodes;
}

export function normalize(node, projectNumber) {
    const item = node.projectItems?.nodes?.find((n) => n.project?.number === projectNumber) ?? null;
    return {
        id: node.id,
        number: node.number,
        title: node.title,
        url: node.url,
        state: node.state,
        closedAt: node.closedAt,
        updatedAt: node.updatedAt,
        type: node.issueType?.name ?? null,
        parent: node.parent?.number ?? null,
        subIssues: node.subIssuesSummary ?? { total: 0, completed: 0 },
        blockedBy: (node.blockedBy?.nodes ?? []).filter((b) => b.state === "OPEN").map((b) => b.number),
        assignees: (node.assignees?.nodes ?? []).map((a) => a.login),
        projectItemId: item?.id ?? null,
        projectStatus: item?.fieldValueByName?.name ?? null,
    };
}

export function columnFor(issue) {
    if (issue.state === "CLOSED") return "Done";
    if (issue.projectStatus === "In Progress") return "In Progress";
    if (issue.blockedBy.length) return "Blocked";
    return "Todo";
}

// Returns the scope issue and every transitive sub-issue, or everything when scope is null.
export function inScope(issues, scope) {
    if (scope == null) return issues;
    const children = new Map();
    for (const issue of issues) {
        if (issue.parent == null) continue;
        if (!children.has(issue.parent)) children.set(issue.parent, []);
        children.get(issue.parent).push(issue.number);
    }
    const keep = new Set([scope]);
    const queue = [scope];
    while (queue.length) {
        for (const child of children.get(queue.shift()) ?? []) {
            if (!keep.has(child)) {
                keep.add(child);
                queue.push(child);
            }
        }
    }
    return issues.filter((issue) => keep.has(issue.number));
}

export function buildBoard(issues) {
    const byNumber = new Map(issues.map((i) => [i.number, i]));
    const cards = issues.map((issue) => ({
        ...issue,
        column: columnFor(issue),
        parentTitle: byNumber.get(issue.parent)?.title ?? null,
    }));
    const scopes = issues
        .filter((i) => i.type === "Epic" || i.type === "Feature")
        .sort((a, b) => (a.type === b.type ? a.number - b.number : a.type === "Epic" ? -1 : 1))
        .map((i) => ({ number: i.number, title: i.title, type: i.type, state: i.state }));
    return { columns: COLUMNS, cards, scopes };
}

const PROJECT_QUERY = `query($owner:String!,$number:Int!){
  repositoryOwner(login:$owner){
    ... on ProjectV2Owner{ projectV2(number:$number){ id title field(name:"Status"){ ... on ProjectV2SingleSelectField{ id options{ id name } } } } }
  }
}`;

export async function fetchProject(owner, number, cwd) {
    const project = (await graphql(PROJECT_QUERY, { owner, number }, cwd)).repositoryOwner?.projectV2;
    if (!project?.field) {
        const err = new Error(`Project ${number} with a Status field was not found for ${owner}.`);
        err.code = "project_not_found";
        throw err;
    }
    return { id: project.id, title: project.title, fieldId: project.field.id, options: project.field.options };
}

export async function setStatus({ issue, status, project, cwd }) {
    if (!SETTABLE.includes(status)) {
        const err = new Error(`Status must be one of ${SETTABLE.join(", ")}; Blocked is derived from open "blocked by" links.`);
        err.code = "invalid_status";
        throw err;
    }
    const option = project.options.find((o) => o.name === status);
    if (!option) {
        const err = new Error(`Project has no "${status}" Status option.`);
        err.code = "invalid_status";
        throw err;
    }
    if (status === "Done" && issue.state === "OPEN") {
        await graphql(`mutation($id:ID!){closeIssue(input:{issueId:$id,stateReason:COMPLETED}){issue{number}}}`, { id: issue.id }, cwd);
    } else if (status !== "Done" && issue.state === "CLOSED") {
        await graphql(`mutation($id:ID!){reopenIssue(input:{issueId:$id}){issue{number}}}`, { id: issue.id }, cwd);
    }
    let itemId = issue.projectItemId;
    if (!itemId) {
        itemId = (await graphql(
            `mutation($p:ID!,$c:ID!){addProjectV2ItemById(input:{projectId:$p,contentId:$c}){item{id}}}`,
            { p: project.id, c: issue.id }, cwd,
        )).addProjectV2ItemById.item.id;
    }
    await graphql(
        `mutation($p:ID!,$i:ID!,$f:ID!,$o:String!){updateProjectV2ItemFieldValue(input:{projectId:$p,itemId:$i,fieldId:$f,value:{singleSelectOptionId:$o}}){projectV2Item{id}}}`,
        { p: project.id, i: itemId, f: project.fieldId, o: option.id }, cwd,
    );
    return { number: issue.number, status };
}
