'use strict';
const test = require('node:test');
const assert = require('node:assert/strict');
const { classify, gate } = require('./changed.cjs');

const all = { code: true };
const docs = { code: false };

test('só documentação dispensa a suíte de código', () => {
  assert.deepEqual(classify(['docs/arquitetura/aceite-e-manutencao.md', 'openspec/changes/x/tasks.md', 'openspec/specs/a/spec.md',
    'openspec/project.md', 'README.md', 'AGENTS.md', '.github/pull_request_template.md']), docs);
});
test('documentação com código roda a suíte', () => {
  assert.deepEqual(classify(['docs/arquitetura/aceite-e-manutencao.md', 'src/CompreiNoTopo.Api/Program.cs']), all);
});
test('fonte, teste, ferramenta, workflow e arquivo de build contam como código', () => {
  for (const file of ['src/CompreiNoTopo.Domain/A.cs', 'tests/CompreiNoTopo.Tests/ATests.cs', 'tools/ci/changed.cjs',
    'tools/deploy/leia.md', '.github/workflows/ci-pr.yml', '.github/workflows/coverage.yml', 'Dockerfile', 'global.json',
    'CompreiNoTopo.sln', 'Directory.Build.props', 'firestore.rules', '.gitignore']) {
    assert.deepEqual(classify([file]), all, file);
  }
});
test('arquivo que saiu de docs para src conta pelo nome novo e pelo antigo', () => {
  assert.deepEqual(classify(['src/guia.md', 'docs/guia.md']), all);
});
test('lista vazia ou ausente roda tudo', () => {
  assert.deepEqual(classify([]), all);
  assert.deepEqual(classify(null), all);
});

const needs = results => Object.fromEntries(Object.entries(results).map(([job, result]) => [job, { result }]));
const ran = { changes: 'success', unit: 'success', integration: 'success' };

test('com código, todo job precisa ter passado', () => {
  assert.deepEqual(gate(needs(ran), all), []);
  assert.equal(gate(needs({ ...ran, unit: 'failure' }), all).length, 1);
  assert.equal(gate(needs({ ...ran, integration: 'cancelled' }), all).length, 1);
});
test('job necessário pulado falha', () => {
  assert.deepEqual(gate(needs({ ...ran, integration: 'skipped' }), all), ['integration: skipped, esperado success']);
});
test('só documentação aceita as integrações puladas, e mais nada', () => {
  const skipped = { ...ran, integration: 'skipped' };
  assert.deepEqual(gate(needs(skipped), docs), []);
  assert.equal(gate(needs({ ...skipped, unit: 'skipped' }), docs).length, 1);
  assert.equal(gate(needs({ ...skipped, changes: 'failure' }), docs).length, 1);
});
test('job dispensado que rodou também é apontado', () => {
  assert.equal(gate(needs(ran), docs).length, 1);
});
