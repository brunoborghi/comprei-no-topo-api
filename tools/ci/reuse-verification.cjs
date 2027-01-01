'use strict';
// Decide se o commit já foi verificado no PR que o originou.
// Qualquer dúvida ou erro responde "não" e a verificação completa é executada.
const fs = require('node:fs');

async function findVerifiedRun(get, sha) {
  const [commit, pulls] = await Promise.all([
    get(`commits/${sha}`), get(`commits/${sha}/pulls`),
  ]);
  const pull = pulls.find(p => p.merged_at && p.merge_commit_sha === sha && p.base.ref === 'main');
  if (!pull) return { reason: 'o commit não é o merge de um PR em main' };

  const [head, compared, { workflow_runs: runs }] = await Promise.all([
    get(`commits/${pull.head.sha}`),
    get(`compare/${commit.parents[0].sha}...${pull.head.sha}`),
    get(`actions/workflows/ci-pr.yml/runs?head_sha=${pull.head.sha}&event=pull_request&per_page=20`),
  ]);
  if (head.commit.tree.sha !== commit.commit.tree.sha) return { reason: 'o código do merge difere do PR' };

  // O PR precisa conter a main anterior ao merge. Assim, o merge de teste
  // usado pela CI tem exatamente o conteúdo da ponta do PR.
  if (compared.behind_by !== 0) return { reason: 'o PR não continha a main atual' };

  const latest = [...runs].sort((a, b) => b.run_number - a.run_number)[0];
  if (latest?.status !== 'completed' || latest.conclusion !== 'success') {
    return { reason: 'a última CI do PR não terminou com sucesso' };
  }
  return { url: latest.html_url, pull: pull.number };
}

async function main() {
  const { GITHUB_TOKEN, GITHUB_REPOSITORY, GITHUB_SHA, GITHUB_OUTPUT, GITHUB_API_URL } = process.env;
  const get = async path => {
    const response = await fetch(`${GITHUB_API_URL}/repos/${GITHUB_REPOSITORY}/${path}`, {
      headers: { Authorization: `Bearer ${GITHUB_TOKEN}`, Accept: 'application/vnd.github+json' },
      signal: AbortSignal.timeout(15000),
    });
    if (!response.ok) throw new Error(`GitHub respondeu ${response.status} em ${path}`);
    return response.json();
  };
  let result;
  try { result = await findVerifiedRun(get, GITHUB_SHA); }
  catch (error) { result = { reason: error.message }; }
  console.log(result.url
    ? `::notice::Código idêntico ao PR ${result.pull}, já verificado em ${result.url}`
    : `::notice::Verificação completa necessária: ${result.reason}`);
  fs.appendFileSync(GITHUB_OUTPUT, `verified=${Boolean(result.url)}\n`);
}

module.exports = { findVerifiedRun };
if (require.main === module) main();
