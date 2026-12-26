'use strict';
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const [file, dir, optimized] = process.argv.slice(2);
const read = name => JSON.parse(fs.readFileSync(name, 'utf8'));
const histogram = read(file);
const load = name => read(path.join(dir, 'distribution-' + name + '.json'));
const [before, current, blocks] = ['reference', 'commands', 'blocks-commands'].map(load);
assert.deepEqual([before.scenario, current.scenario, blocks.scenario],
  ['portfolio-v1', 'portfolio-e06-commands', 'portfolio-e06-blocks-commands']);

const sum = (rows, field) => rows.reduce((n, row) => n + row[field], 0);
const count = histogram.rows;
const actions = [];
for (let i = 0; i < 49; i++) {
  actions.push('portfolio');
  if (i % 3 === 0 && i < 42) actions.push('income-evidence');
  if (i % 4 === 0 && i <= 40) actions.push('tax-report');
  if (i === 10 || i === 38) actions.push('ledger');
  if (i % 12 === 11) actions.push('reconcile', 'delete');
}
actions.push('maintenance', 'fundamentals-positions');
assert.equal(before.profile.initialCount, count);
assert.equal(before.profile.RowBytes, histogram.rowBytes);
assert.equal(before.profile.physicalCounts[0], histogram.blocks);
assert.equal(before.profile.physicalCounts.length, 5);
assert.equal(before.profile.pageResults.length, 2);
assert.equal(before.fiscalResults.length, 11);
assert.ok([...before.fiscalResults, ...before.profile.pageResults].every(x => /^[A-F0-9]{64}$/.test(x)));
for (let i = 1; i <= 4; i++) {
  const counts = before.profile.physicalCounts;
  assert.ok([0, 1].includes(counts[i - 1] - counts[i]));
}
for (const report of [before, current, blocks]) {
  assert.deepEqual(report.profile, before.profile);
  assert.deepEqual(report.fiscalResults, before.fiscalResults);
  assert.equal(report.close, before.close);
  assert.deepEqual(report.samples.map(s => s.Action), actions);
  assert.equal(report.documents, sum(report.samples, 'Reads'));
  assert.equal(sum(report.samples, 'Writes'), 36);
  assert.ok(report.writeBytes > 0);
  const reference = report === before;
  const packed = report === blocks;
  const tax = [], verified = [];
  let deleted = 0, cold = true, ledgerQueries = 0;
  for (const s of report.samples) {
    const n = count - deleted;
    const physical = packed ? report.profile.physicalCounts[deleted] : n;
    const pages = 5 + Math.floor(physical / 250);
    const full = [physical + 4, 1, pages, 0];
    let expected;
    switch (s.Action) {
      case 'portfolio':
        expected = reference || cold ? full : [4, 1, 4, 0];
        cold = false;
        break;
      case 'income-evidence': expected = reference ? full : [0, 0, 0, 0]; break;
      case 'tax-report':
        tax.push(n);
        expected = [physical + 4, 2, pages, 0];
        break;
      case 'reconcile':
      case 'delete': {
        const remove = s.Action === 'delete';
        if (!reference) verified.push(n);
        const stamp = !reference && !(packed && remove);
        expected = [8 + physical * (reference ? 2 : 1) + Number(stamp), 2,
          reference ? 2 * pages : pages + 4, remove ? 5 : 4];
        if (remove) { deleted++; cold = packed; }
        break;
      }
      case 'ledger':
        if (reference) expected = full;
        else {
          assert.ok(s.Reads >= 4 && s.Reads <= 54 && s.Pages >= 1 && s.Pages <= 53);
          expected = [s.Reads, 0, s.Pages, 0];
          ledgerQueries += s.Pages;
        }
        break;
      case 'maintenance': expected = [0, 0, 2, 0]; break;
      case 'fundamentals-positions': expected = [1, 0, 1, 0]; break;
    }
    assert.deepEqual([s.Reads, s.Misses, s.Pages, s.Writes], expected, s.Action);
    assert.equal(s.Bytes > 0, s.Reads > 0);
  }
  assert.deepEqual(report.verifiedRows, verified);
  assert.deepEqual(report.fiscalRows, tax);
  assert.equal(report.ledgerMetrics.pageQueries.length, ledgerQueries);
  assert.equal(report.ledgerMetrics.path, reference ? 'full.unavailable' : 'page');
  assert.equal(Object.values(report.collections).reduce((a, b) => a + b, 0), report.documents);
  assert.deepEqual(report.grouped.map(g => g.action), [...new Set(actions)]);
  for (const group of report.grouped) {
    const rows = report.samples.filter(s => s.Action === group.action);
    assert.equal(rows.length, group.calls);
    for (const field of ['Reads', 'Misses', 'Writes', 'Bytes', 'Pages'])
      assert.equal(sum(rows, field), group[field.toLowerCase()]);
  }
}
assert.ok(blocks.ledgerMetrics.indexBytes > 0);
assert.equal(current.ledgerMetrics.indexBytes, blocks.ledgerMetrics.indexBytes);
const limit = Math.floor(before.documents / 5);
console.log({reference: before.documents, current: current.documents, blocks: blocks.documents,
  limit, targetMet: blocks.documents <= limit,
  reductionPct: +(100 * (1 - blocks.documents / before.documents)).toFixed(2),
  currentBytes: sum(current.samples, 'Bytes'), blockBytes: sum(blocks.samples, 'Bytes')});

if (optimized) require('./check-optimized-blocks.cjs')(before, blocks, read(optimized));
