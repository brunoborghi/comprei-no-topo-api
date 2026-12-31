'use strict';
const test = require('node:test');
const assert = require('node:assert/strict');
const { findVerifiedRun } = require('./reuse-verification.cjs');

function api(change = {}) {
  const data = {
    headTree: 'tree', mergeSha: 'merge', behind: 0,
    runs: [{ run_number: 2, status: 'completed', conclusion: 'success', html_url: 'run' }], ...change,
  };
  return async path => {
    if (path === 'commits/merge') return { commit: { tree: { sha: 'tree' } }, parents: [{ sha: 'main' }] };
    if (path === 'commits/head') return { commit: { tree: { sha: data.headTree } } };
    if (path === 'commits/merge/pulls') {
      return [{ number: 7, merged_at: 'x', merge_commit_sha: data.mergeSha, base: { ref: 'main' }, head: { sha: 'head' } }];
    }
    if (path === 'compare/main...head') return { behind_by: data.behind };
    if (path.startsWith('actions/workflows/ci-pr.yml/runs?head_sha=head&')) return { workflow_runs: data.runs };
    throw new Error('consulta inesperada: ' + path);
  };
}
const verified = async change => Boolean((await findVerifiedRun(api(change), 'merge')).url);
const run = (run_number, conclusion, status = 'completed') => ({ run_number, conclusion, status, html_url: 'run' });

test('reaproveita somente o mesmo código com CI aprovada', async () => assert.equal(await verified(), true));
test('código diferente exige verificação', async () => assert.equal(await verified({ headTree: 'outra' }), false));
test('PR desatualizado exige verificação', async () => assert.equal(await verified({ behind: 1 }), false));
test('commit que não é o merge exige verificação', async () => assert.equal(await verified({ mergeSha: 'outro' }), false));
test('PR sem CI exige verificação', async () => assert.equal(await verified({ runs: [] }), false));
test('a última CI prevalece sobre um sucesso anterior', async () => {
  assert.equal(await verified({ runs: [run(1, 'success'), run(2, 'failure')] }), false);
  assert.equal(await verified({ runs: [run(1, 'success'), run(2, null, 'in_progress')] }), false);
});

test('uma consulta indisponível nunca aprova a publicação', async () => {
  const get = api();
  await assert.rejects(findVerifiedRun(path => {
    if (path.startsWith('compare/')) throw new Error('indisponível');
    return get(path);
  }, 'merge'), /indisponível/);
});
