const assert = require('node:assert/strict');
const { readFileSync } = require('node:fs');
const { join } = require('node:path');
const { test } = require('node:test');

const workflow = readFileSync(join(__dirname, '../../.github/workflows/issue-status.yml'), 'utf8');
const script = workflow.split('\n          script: |\n')[1];
const AsyncFunction = Object.getPrototypeOf(async function () {}).constructor;
const execute = new AsyncFunction('github', 'context', 'core', 'process', 'fetch', script);

function fixture(options = {}) {
  const writes = [];
  const repo = { owner: 'DanilChizhikov', repo: 'parley-core' };
  const body = options.body ?? 'Closes #1';
  const pullRequest = { merged: true, body, base: { ref: 'develop', repo: { full_name: 'DanilChizhikov/parley-core' } }, ...options.pullRequest };
  const context = { repo, ref: 'refs/heads/develop', payload: { pull_request: { number: 42 } }, ...options.context };
  const issues = new Map();
  const statuses = new Map();
  for (const number of options.issueNumbers ?? [1]) {
    issues.set(number, { node_id: `issue-${number}`, state: 'open', ...options.issue });
    statuses.set(number, 'review');
  }

  const github = { rest: {
    pulls: { get: async () => ({ data: pullRequest }) },
    issues: {
      get: async ({ issue_number }) => ({ data: issues.get(issue_number) }),
      update: async ({ issue_number, state, state_reason }) => {
        if (options.closeError) throw new Error('issue close failed');
        writes.push(`closed:${issue_number}`);
        const issue = { ...issues.get(issue_number), state, state_reason };
        issues.set(issue_number, issue);
        return { data: issue };
      }
    }
  } };
  const fetch = async (_url, { body }) => {
    const { query, variables } = JSON.parse(body);
    if (query.includes('query Project(')) {
      assert.deepEqual(variables, { owner: 'DanilChizhikov', number: 38, cursor: null });
      const items = [...statuses].filter(([number]) => number !== options.missingItem).map(([number, optionId]) => ({
        id: `item-${number}`,
        content: { id: `issue-${number}` },
        status: { optionId }
      }));
      const project = {
        id: 'project',
        viewerCanUpdate: options.viewerCanUpdate ?? true,
        field: { id: 'status', options: options.noDone ? [] : [{ id: 'done', name: 'Done' }] },
        items: { nodes: items, pageInfo: { hasNextPage: false } }
      };
      return Response.json({ data: { user: { projectV2: project } } });
    }

    assert.match(query, /mutation SetDone/);
    if (options.projectError) return Response.json({ errors: [{ message: 'project update failed' }] });
    const number = Number(variables.itemId.split('-')[1]);
    assert.equal(issues.get(number).state, 'closed');
    assert.equal(issues.get(number).state_reason, 'completed');
    writes.push(`done:${number}`);
    statuses.set(number, variables.optionId);
    return Response.json({ data: { updateProjectV2ItemFieldValue: { projectV2Item: { id: variables.itemId } } } });
  };
  const env = { PROJECT_TOKEN: options.token ?? 'test-token', GITHUB_GRAPHQL_URL: 'https://api.github.com/graphql' };
  return { writes, run: () => execute(github, context, { info() {} }, { env }, fetch) };
}

test('closes explicit local references once and ignores prose, examples, and foreign references', async () => {
  const body = [
    'Refs #3', 'Closes #1', 'FIXED: #1',
    'Closes another/repo#3', 'Text closes #3', 'Closes #1, #3',
    '```md', 'Closes #3', '<!--', '```', '<!--', 'Closes #4', '-->', '    Closes #5', 'Resolving #2'
  ].join('\r\n');
  const scenario = fixture({ body, issueNumbers: [1, 2] });
  await scenario.run();
  await scenario.run();
  assert.deepEqual(scenario.writes, ['closed:1', 'done:1', 'closed:2', 'done:2']);
});

test('ignores unmerged PRs, unsupported base branches, and PRs with only Refs', async () => {
  const scenarios = [
    fixture({ pullRequest: { merged: false } }),
    fixture({ pullRequest: { base: { ref: 'feature/stack', repo: { full_name: 'DanilChizhikov/parley-core' } } } }),
    fixture({ body: 'Refs #1', token: '' })
  ];
  for (const scenario of scenarios) {
    await scenario.run();
    assert.deepEqual(scenario.writes, []);
  }
});

test('fails visibly when the event omits the PR number', async () => {
  const scenario = fixture({ context: { payload: {} } });
  await assert.rejects(scenario.run, /missing the pull request number/i);
  assert.deepEqual(scenario.writes, []);
});

test('validates the token, project, and every issue before closing any issue', async () => {
  const scenarios = [
    [fixture({ token: '' }), /PROJECT_TOKEN/],
    [fixture({ viewerCanUpdate: false }), /write access/],
    [fixture({ noDone: true }), /Done option/],
    [fixture({ body: 'Closes #1\nCloses #2', issueNumbers: [1, 2], missingItem: 2 }), /#2.*Project/],
    [fixture({ issue: { pull_request: {} } }), /#1.*pull request/]
  ];
  for (const [scenario, message] of scenarios) {
    await assert.rejects(scenario.run, message);
    assert.deepEqual(scenario.writes, []);
  }
});

test('keeps the project status unchanged when closing the issue fails', async () => {
  const scenario = fixture({ closeError: true });
  await assert.rejects(scenario.run, /issue close failed/);
  assert.deepEqual(scenario.writes, []);
});

test('resumes the project update after the issue was closed on a previous attempt', async () => {
  const options = { projectError: true };
  const scenario = fixture(options);
  await assert.rejects(scenario.run, /project update failed/);
  assert.deepEqual(scenario.writes, ['closed:1']);
  options.projectError = false;
  await scenario.run();
  assert.deepEqual(scenario.writes, ['closed:1', 'done:1']);
});
