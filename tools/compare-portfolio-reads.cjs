'use strict';
const fs = require('node:fs');
const assert = require('node:assert/strict');
const [before, after, opening] = process.argv.slice(2).map(file => JSON.parse(fs.readFileSync(file, 'utf8')));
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

if (opening) {
  assert.equal(opening.scenario, 'portfolio-e06-opening');
  assert.equal(opening.close, before.close);
  assert.equal(opening.samples.length, before.samples.length);
  assert.deepEqual(opening.sizes, before.sizes);
  assert.deepEqual(opening.pure, before.sizes.map(({n}) => ({n, embeddedSummary: 2, separateSummary: 3})));
  assert.deepEqual(opening.replicas, [1725, 1725, 4, 4]);
  assert.equal(opening.documents, opening.samples.reduce((n, row) => n + row.Reads, 0));
  let cold = true;
  for (const [index, previous] of after.samples.entries()) {
    const row = opening.samples[index];
    assert.equal(row.Action, previous.Action);
    assert.equal(row.Writes, previous.Writes);
    if (row.Action === 'delete' || row.Action === 'reconcile') cold = true;
    if (row.Action === 'portfolio') {
      // Every first opening after a publication must re-read the new book.
      // All other openings in this bounded fixture use the same verified revision.
      assert.equal(row.Reads, cold ? previous.Reads : 4, 'portfolio #' + index);
      assert.equal(row.Pages, cold ? previous.Pages : 4);
      cold = false;
      assert.equal(row.Misses, previous.Misses);
    } else {
      for (const key of ['Reads', 'Misses', 'Pages']) assert.equal(row[key], previous[key]);
    }
  }
  assert.ok(opening.documents < after.documents);
  console.log('E06 · abertura', {before: before.documents, after: opening.documents,
    reductionPct: +(100 * (1 - opening.documents / before.documents)).toFixed(2)});
}
