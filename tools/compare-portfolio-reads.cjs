'use strict';
const fs = require('node:fs');
const assert = require('node:assert/strict');
const [before, after, opening, ledger, commands] = process.argv.slice(2).map(file => JSON.parse(fs.readFileSync(file, 'utf8')));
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

if (ledger) {
  assert.equal(ledger.scenario, 'portfolio-e06-ledger');
  assert.equal(ledger.close, opening.close);
  assert.equal(ledger.samples.length, opening.samples.length);
  for (const key of ['sizes', 'pure', 'replicas']) assert.deepEqual(ledger[key], opening[key]);
  const metrics = ledger.ledgerMetrics;
  assert.equal(metrics.path, 'page');
  assert.ok(metrics.indexBytes > 0 && metrics.indexBytes <= 8 * 65536);
  assert.equal(metrics.pageQueries.length, 2);
  for (const query of [...metrics.pageQueries, ...metrics.boundaryQueries]) {
    assert.deepEqual(query.fields, ['date', '__name__']);
    assert.deepEqual(query.directions, ['Ascending', 'Ascending']);
    assert.equal(query.Offset, 0);
  }
  assert.ok(metrics.pageQueries.every(q => !q.resumed && q.Limit === 51));
  const bounds = ledger.sizes.flatMap(({n}) => [
    ...(n > 0 ? [[1 + Math.min(n, 50), false]] : []),
    ...(n > 50 ? [[1 + Math.min(n - 50, 50), true]] : [])
  ]);
  assert.deepEqual(metrics.boundaryQueries.map(q => [q.Limit, q.resumed]), bounds);
  assert.deepEqual(metrics.ledgerSizes, ledger.sizes.map(({n}) => ({
    n, reads: 2 + Math.min(n, 51), nextReads: n > 50 ? 2 + Math.min(n - 50, 51) : 0
  })));
  assert.equal(ledger.documents, ledger.samples.reduce((n, row) => n + row.Reads, 0));
  assert.equal(ledger.samples.filter(s => s.Action === 'ledger').length, 2);
  for (const [i, previous] of opening.samples.entries()) {
    const row = ledger.samples[i];
    assert.equal(row.Action, previous.Action);
    assert.equal(row.Writes, previous.Writes);
    if (row.Action === 'ledger') {
      assert.deepEqual([row.Reads, row.Misses, row.Pages], [54, 0, 1]);
      assert.ok(row.Bytes > 0 && row.Bytes < previous.Bytes);
    } else {
      for (const field of ['Reads', 'Misses', 'Pages']) assert.equal(row[field], previous[field]);
    }
  }
  assert.ok(ledger.documents < opening.documents);
  console.log('E06 · extrato', {before: before.documents, after: ledger.documents,
    reductionPct: +(100 * (1 - ledger.documents / before.documents)).toFixed(2)});
}

if (commands) {
  // Keep the E01 denominator fixed. A change to all five runners cannot
  // silently count omitted tax reads or missing in-transaction checks as savings.
  assert.equal(before.documents, 158933);
  assert.equal(commands.scenario, 'portfolio-e06-commands');
  assert.equal(commands.samples.length, 86);
  for (const key of ['close', 'sizes', 'pure', 'replicas', 'ledgerMetrics'])
    assert.deepEqual(commands[key], ledger[key], key);
  assert.deepEqual(commands.verifiedRows, [1725, 1725, 1724, 1724, 1723, 1723, 1722, 1722]);
  let count = 1725;
  let first = true;
  let removed = 0;
  let publications = 0;
  let taxRows = 0;
  for (const [i, previous] of ledger.samples.entries()) {
    const row = commands.samples[i];
    assert.equal(row.Action, previous.Action);
    assert.equal(row.Writes, previous.Writes);
    assert.equal(row.Misses, previous.Misses);
    if (row.Action === 'tax-report') {
      assert.deepEqual([row.Reads, row.Pages, row.Misses], [count + 4, 11, 2]);
      taxRows += count;
    }
    const publication = ['reconcile', 'delete'].includes(row.Action);
    const reuse = publication || (row.Action === 'portfolio' && !first && previous.Reads > 4);
    if (reuse) {
      // Only transaction rows disappear. Each commit includes one extra point
      // read of the actual publication stamp before the response.
      assert.equal(row.Reads, previous.Reads - count + Number(publication), 'reads #' + i);
      assert.equal(row.Pages, previous.Pages - Math.ceil(count / 250), 'pages #' + i);
      assert.ok(row.Bytes > 0 && row.Bytes < previous.Bytes);
      removed += count;
    } else {
      for (const field of ['Reads', 'Pages']) assert.equal(row[field], previous[field], field + ' #' + i);
    }
    if (publication) publications++;
    if (row.Action === 'portfolio') first = false;
    if (row.Action === 'delete') count--;
  }
  assert.equal(count, 1721);
  assert.equal(publications, 8);
  assert.equal(taxRows, 18960);
  assert.equal(commands.samples.reduce((n, row) => n + row.Writes, 0), 36);
  for (const {action, calls, reads, writes, pages, misses, bytes} of commands.grouped) {
    const rows = commands.samples.filter(row => row.Action === action);
    assert.equal(calls, rows.length);
    for (const [field, total] of Object.entries({Reads: reads, Writes: writes, Pages: pages, Misses: misses, Bytes: bytes}))
      assert.equal(rows.reduce((n, row) => n + row[field], 0), total, action + ' ' + field);
  }
  assert.deepEqual(commands.grouped.map(g => g.action), [...new Set(commands.samples.map(row => row.Action))]);
  assert.deepEqual(commands.collections, {
    ...ledger.collections, transactions: ledger.collections.transactions - removed,
    consolidated: ledger.collections.consolidated + publications
  });
  assert.equal(commands.documents, commands.samples.reduce((n, row) => n + row.Reads, 0));
  assert.equal(commands.documents, ledger.documents - removed + publications);
  const limit = Math.floor(before.documents / 5);
  console.log('E06 · comandos', {before: before.documents, after: commands.documents,
    reductionPct: +(100 * (1 - commands.documents / before.documents)).toFixed(2),
    limit, remaining: Math.max(0, commands.documents - limit),
    fullAuditRows: taxRows + commands.verifiedRows.reduce((n, rows) => n + rows, 0)});
}
