'use strict';
// Decide, pelos caminhos alterados num PR, se a suíte de código precisa rodar.
// Cópia adaptada de tool/ci/changed.cjs do app. Na dúvida, roda tudo.
const fs = require('node:fs');
const { execFileSync } = require('node:child_process');

// Só o que está aqui dispensa a suíte. tools/, .github/workflows/, src/, tests/,
// Dockerfile, global.json e *.sln ficam fora de propósito.
const DOCS = [
  /^docs\//,
  /^openspec\//,
  /^[^/]+\.md$/,
  /^\.github\/pull_request_template\.md$/,
];

const ALL = { code: true };

function classify(files) {
  if (!Array.isArray(files) || !files.length) return ALL;
  return { code: files.some(file => !DOCS.some(rule => rule.test(file))) };
}

// O job unit roda sempre: os verificadores baratos valem também para documentação.
const NEEDS_CODE = ['integration'];

function gate(needs, { code }) {
  const problems = [];
  for (const [job, { result }] of Object.entries(needs)) {
    const expected = !NEEDS_CODE.includes(job) || code ? 'success' : 'skipped';
    if (result !== expected) problems.push(`${job}: ${result}, esperado ${expected}`);
  }
  return problems;
}

function changedFiles() {
  const { GITHUB_EVENT_NAME, GITHUB_REPOSITORY, PR_NUMBER } = process.env;
  if (GITHUB_EVENT_NAME !== 'pull_request' || !PR_NUMBER) return null;
  const out = execFileSync('gh', ['api', '--paginate', `repos/${GITHUB_REPOSITORY}/pulls/${PR_NUMBER}/files?per_page=100`,
    '--jq', '.[] | .filename, (.previous_filename // empty)'], { encoding: 'utf8', maxBuffer: 64 * 1024 * 1024 });
  const files = out.split(/\r?\n/).filter(Boolean);
  // A API lista no máximo 3.000 arquivos por PR. Perto do teto, a lista pode estar cortada.
  return files.length >= 2900 ? null : files;
}

module.exports = { classify, gate };

if (require.main === module) {
  if (process.argv[2] === 'gate') {
    const flags = { code: process.env.CODE === 'true' };
    const problems = gate(JSON.parse(process.env.NEEDS), flags);
    console.log('code', flags.code);
    if (problems.length) {
      console.error(problems.join('\n'));
      process.exit(1);
    }
  } else {
    let result = ALL;
    try {
      result = classify(changedFiles());
    } catch (error) {
      console.log(`::notice::Suíte completa: ${error.message}`);
    }
    console.log('code', result.code);
    fs.appendFileSync(process.env.GITHUB_OUTPUT, `code=${result.code}\n`);
  }
}
