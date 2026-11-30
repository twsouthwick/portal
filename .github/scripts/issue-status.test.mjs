import assert from 'node:assert/strict';
import test from 'node:test';
import { setIssueStatus } from './issue-status.mjs';

function fakeGraphql(projectItems) {
  const calls = [];
  const graphql = (query, variables) => {
    calls.push({ query, variables });
    if (query.startsWith('query')) {
      return {
        repositoryOwner: { projectV2: { id: 'P', field: { id: 'F', options: [{ id: 'todo', name: 'Todo' }, { id: 'wip', name: 'In Progress' }] } } },
        repository: { issue: { id: 'I', projectItems: { nodes: projectItems } } },
      };
    }
    if (query.includes('addProjectV2ItemById')) return { addProjectV2ItemById: { item: { id: 'NEW' } } };
    return {};
  };
  return { graphql, calls };
}

test('adds a missing issue to the project before setting its status', () => {
  const { graphql, calls } = fakeGraphql([{ id: 'OTHER', project: { id: 'X' } }]);
  assert.equal(setIssueStatus({ issue: 5, status: 'In Progress', repo: 'portal', graphql }), 'NEW');
  assert.deepEqual(calls.at(-1).variables, { p: 'P', i: 'NEW', f: 'F', o: 'wip' });
});

test('reuses the existing project item', () => {
  const { graphql, calls } = fakeGraphql([{ id: 'ITEM', project: { id: 'P' } }]);
  setIssueStatus({ issue: 5, status: 'Todo', repo: 'portal', graphql });
  assert.equal(calls.length, 2);
  assert.deepEqual(calls[1].variables, { p: 'P', i: 'ITEM', f: 'F', o: 'todo' });
});

test('rejects unknown statuses without calling GitHub', () => {
  const { graphql, calls } = fakeGraphql([]);
  assert.throws(() => setIssueStatus({ issue: 5, status: 'Blocked', repo: 'portal', graphql }), /Status must be one of/);
  assert.equal(calls.length, 0);
});
