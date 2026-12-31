'use strict';
// Os produtores validam os contadores e o resultado. O agregador exige também
// que nenhum relatório desapareça no transporte entre runners.
const fs = require('node:fs');
const path = require('node:path');

const required = [
  'unit/unit.trx', 'coverage/coverage.cobertura.xml',
  'contract/contracts.runtime.json', 'contract/financial.json',
  ...['Layout', 'Identity', 'Recovery-Large', 'Recovery-Rest', 'Operations', 'Fiscal', 'Fundamentals',
    'Workload-1', 'Workload-2', 'Workload-3'].map(name => 'integration/' + name + '.trx'),
  'integration/rules.tap', 'integration/ledger-pages.json',
  'integration/23-http.json', 'integration/23-restore-2.json', 'integration/23-restore-4.json',
];

function verify(present) {
  const missing = required.filter(file => !present(file));
  if (missing.length) throw new Error('Relatórios ausentes ou vazios: ' + missing.join(', '));
}

module.exports = { required, verify };
if (require.main === module) {
  verify(file => {
    const stat = fs.statSync(path.join('artifacts', file), { throwIfNoEntry: false });
    return stat?.isFile() && stat.size > 0;
  });
}
