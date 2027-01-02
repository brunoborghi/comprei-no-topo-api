'use strict';

const test = require('node:test');
const assert = require('node:assert/strict');
const { slug, anchors, links, check } = require('./links_check.cjs');

function run(tree) {
  const read = (f) => (typeof tree[f] === 'string' ? tree[f] : null);
  const exists = (p) => p in tree || Object.keys(tree).some((k) => k.startsWith(`${p}/`));
  return check(Object.keys(tree).filter((f) => f.endsWith('.md')), read, exists);
}

test('o identificador de um título é o mesmo do GitHub', () => {
  assert.equal(slug('Adoção e reversão por titular'), 'adoção-e-reversão-por-titular');
  assert.equal(slug('O que a CI roda em cada PR'), 'o-que-a-ci-roda-em-cada-pr');
  assert.equal(slug('Desligar `uma` fonte: mercado'), 'desligar-uma-fonte-mercado');
  assert.equal(slug('[Contratos](x.md) e tokens'), 'contratos-e-tokens');
});

test('títulos repetidos recebem sufixo, e título em bloco de código não conta', () => {
  const found = anchors('# A\n\n## Passos\n\n```md\n## Falso\n```\n\n## Passos\n');
  assert.deepEqual([...found], ['a', 'passos', 'passos-1']);
});

test('link em trecho de código não é link', () => {
  assert.deepEqual(links('veja `[x](nada.md)` e [y](real.md)\n```\n[z](bloco.md)\n```\n').map((l) => l.href), ['real.md']);
});

test('link para arquivo e seção que existem passa', () => {
  assert.deepEqual(run({
    'docs/index.md': '[a](guias/a.md#verificação-local) [b](../README.md) [c](#topo)\n\n# Topo\n',
    'docs/guias/a.md': '# A\n\n## Verificação local\n',
    'README.md': '[docs](docs/index.md) [pasta](docs/guias)',
  }), []);
});

test('arquivo que não existe é apontado com a linha', () => {
  const problems = run({ 'docs/index.md': 'texto\n\n[a](guias/nada.md)\n' });
  assert.equal(problems.length, 1);
  assert.match(problems[0], /^docs\/index\.md:3: .*docs\/guias\/nada\.md, que não existe/);
});

test('seção que não existe é apontada', () => {
  const problems = run({ 'docs/index.md': '[a](a.md#outra)', 'docs/a.md': '# A\n\n## Uma\n' });
  assert.match(problems[0], /a seção "#outra" não existe em docs\/a\.md/);
});

test('link externo e link para arquivo que não é Markdown não têm a seção conferida', () => {
  assert.deepEqual(run({
    'docs/index.md': '[a](https://example.com/x#y) [b](mailto:a@example.com) [c](../tool/x.cjs#L10)',
    'tool/x.cjs': '',
  }), []);
});

test('link absoluto é recusado', () => {
  assert.match(run({ 'docs/index.md': '[a](/docs/a.md)', 'docs/a.md': '' })[0], /link absoluto/);
});

test('página de produto ou de ajuda não cita caminho de código', () => {
  const problems = run({
    'docs/produto/visao.md': 'O cálculo está em `lib/core/x.dart`.\n',
    'docs/ajuda/telas/inicio.md': 'Veja a tela.\n',
    'docs/guias/a.md': 'Fica em `lib/core/x.dart`.\n',
  });
  assert.deepEqual(problems, ['docs/produto/visao.md:1: página de produto ou de ajuda cita caminho de código']);
});
