'use strict';
const fs = require('node:fs');
const assert = require('node:assert/strict');
const [before, after] = process.argv.slice(2).map(file => JSON.parse(fs.readFileSync(file, 'utf8')));
assert.equal(before.scenario, 'portfolio-v1');
assert.equal(after.scenario, 'portfolio-e06-inclusion');
assert.equal(before.close, after.close);
assert.deepEqual(before.sizes, after.sizes);
assert.equal(before.samples.length, 86);
assert.equal(after.samples.length, before.samples.length);
assert.equal(before.samples.filter(s => s.Action === 'income-evidence').length, 14);
for (const report of [before, after]) {
  assert.equal(report.documents, report.samples.reduce((n, row) => n + row.Reads, 0));
}
for (const [index, initial] of before.samples.entries()) {
  const row = after.samples[index];
  assert.equal(initial.Action, row.Action);
  assert.equal(row.Writes, initial.Writes);
  const included = row.Action === 'income-evidence';
  if (included) {
    assert.equal(before.samples[index - 1].Action, 'portfolio');
    assert.ok(initial.Reads > 0);
    assert.equal(row.Bytes, 0);
  }
  for (const field of ['Reads', 'Misses', 'Pages']) {
    assert.equal(row[field], included ? 0 : initial[field], row.Action + ' #' + index + ' ' + field);
  }
}
const saved = before.documents - after.documents;
assert.ok(saved > 0);
console.log('E06 · inclusão gerencial', { before: before.documents, after: after.documents,
  saved, reductionPct: +(100 * saved / before.documents).toFixed(2) });
