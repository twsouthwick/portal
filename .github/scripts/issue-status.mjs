// Sets an issue's Status in the Digital Fortress GitHub Project, adding the
// issue to the project first if needed. Agents run this when they start work.
//   node .github/scripts/issue-status.mjs <issue-number> "In Progress"
import { execFileSync } from 'node:child_process';
import { pathToFileURL } from 'node:url';

export const PROJECT = { owner: 'twsouthwick', number: 1 };
export const STATUSES = ['Todo', 'In Progress', 'Done'];

export function ghGraphql(query, variables) {
  const args = ['api', 'graphql', '-f', `query=${query}`];
  for (const [key, value] of Object.entries(variables)) {
    args.push(typeof value === 'number' ? '-F' : '-f', `${key}=${value}`);
  }
  const out = JSON.parse(execFileSync('gh', args, { encoding: 'utf8' }));
  if (out.errors?.length) throw new Error(out.errors.map(e => e.message).join('; '));
  return out.data;
}

const LOOKUP = `query($owner:String!,$repo:String!,$issue:Int!,$project:Int!){
  repositoryOwner(login:$owner){... on ProjectV2Owner{projectV2(number:$project){
    id field(name:"Status"){... on ProjectV2SingleSelectField{id options{id name}}}}}}
  repository(owner:$owner,name:$repo){issue(number:$issue){
    id projectItems(first:20){nodes{id project{id}}}}}
}`;

export function setIssueStatus({ issue, status, repo, graphql = ghGraphql }) {
  if (!STATUSES.includes(status)) throw new Error(`Status must be one of: ${STATUSES.join(', ')}`);
  const data = graphql(LOOKUP, { owner: PROJECT.owner, repo, issue, project: PROJECT.number });
  const project = data.repositoryOwner?.projectV2;
  const target = data.repository?.issue;
  if (!project?.field) throw new Error(`Project ${PROJECT.number} with a Status field was not found.`);
  if (!target) throw new Error(`Issue #${issue} was not found in ${PROJECT.owner}/${repo}.`);
  const option = project.field.options.find(o => o.name === status);
  if (!option) throw new Error(`Project has no "${status}" Status option.`);

  let itemId = target.projectItems.nodes.find(n => n.project.id === project.id)?.id;
  if (!itemId) {
    itemId = graphql(
      'mutation($p:ID!,$c:ID!){addProjectV2ItemById(input:{projectId:$p,contentId:$c}){item{id}}}',
      { p: project.id, c: target.id },
    ).addProjectV2ItemById.item.id;
  }
  graphql(
    'mutation($p:ID!,$i:ID!,$f:ID!,$o:String!){updateProjectV2ItemFieldValue(input:{projectId:$p,itemId:$i,fieldId:$f,value:{singleSelectOptionId:$o}}){projectV2Item{id}}}',
    { p: project.id, i: itemId, f: project.field.id, o: option.id },
  );
  return itemId;
}

if (import.meta.url === pathToFileURL(process.argv[1] ?? '').href) {
  const [number, status] = process.argv.slice(2);
  const issue = Number.parseInt(number, 10);
  if (!Number.isInteger(issue) || !status) {
    console.error('Usage: node .github/scripts/issue-status.mjs <issue-number> <Todo|In Progress|Done>');
    process.exit(2);
  }
  try {
    setIssueStatus({ issue, status, repo: 'portal' });
    console.log(`#${issue} → ${status}`);
  } catch (error) {
    console.error(error.message);
    process.exit(1);
  }
}
