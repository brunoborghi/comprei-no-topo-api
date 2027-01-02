'use strict';
// Mantém a issue "main-quebrada": abre ou comenta quando a verificação da main
// falha e fecha quando ela volta a passar. Qualquer outro resultado não muda nada.
const { execFileSync } = require('node:child_process');

const LABEL = 'main-quebrada';

function decide({ verify, verified }) {
  if (verify === 'failure') return 'broken';
  if (verify === 'success' || (verify === 'skipped' && verified === 'true')) return 'healthy';
  return 'unknown';
}

function update(gh, { verify, verified, sha, runUrl }) {
  const state = decide({ verify, verified });
  if (state === 'unknown') return 'sem alteração';
  const open = JSON.parse(gh(['issue', 'list', '--label', LABEL, '--state', 'open', '--json', 'number', '--limit', '1']));
  const number = open[0]?.number;
  if (state === 'broken') {
    const body = `A verificação completa falhou no commit ${sha}.\n\nExecução: ${runUrl}\n\nNada foi publicado a partir deste commit.`;
    if (number) {
      gh(['issue', 'comment', String(number), '--body', body]);
      return `comentário na issue ${number}`;
    }
    gh(['issue', 'create', '--title', 'A verificação da main falhou', '--label', LABEL, '--body', body]);
    return 'issue criada';
  }
  if (!number) return 'sem alteração';
  gh(['issue', 'close', String(number), '--comment', `A verificação voltou a passar no commit ${sha}.\n\nExecução: ${runUrl}`]);
  return `issue ${number} fechada`;
}

module.exports = { decide, update };
if (require.main === module) {
  const { VERIFY_RESULT, VERIFIED, GITHUB_SHA, RUN_URL } = process.env;
  const gh = args => execFileSync('gh', args, { encoding: 'utf8' });
  console.log(update(gh, { verify: VERIFY_RESULT, verified: VERIFIED, sha: GITHUB_SHA, runUrl: RUN_URL }));
}
