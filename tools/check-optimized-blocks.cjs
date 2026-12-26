'use strict';
const assert = require('node:assert/strict');

// Compare identical fixtures across the two block adapters. Only the
// post-commit proof, subsequent opening and ledger queries may change.
module.exports = function checkOptimized(reference, previous, next) {
  assert.equal(previous.scenario, 'portfolio-e06-blocks-commands');
  assert.equal(next.scenario, 'portfolio-e06-blocks-optimized');
  for (const key of ['close', 'profile', 'fiscalRows', 'fiscalResults', 'verifiedRows', 'sizes', 'pure', 'replicas'])
    assert.deepEqual(next[key], previous[key], key);
  const counts = previous.profile?.physicalCounts ?? [108, 108, 108, 108, 108];
  const old = previous.ledgerMetrics;
  const metrics = next.ledgerMetrics;
  assert.equal(metrics.path, 'page');
  assert.equal(metrics.indexBytes, old.indexBytes);
  assert.deepEqual(metrics.ledgerSizes, old.ledgerSizes);
  assert.ok(next.largestBlock > 0 && next.largestBlock <= 65536);
  for (const query of [...metrics.pageQueries, ...metrics.boundaryQueries]) {
    assert.deepEqual(query.fields, ['date', '__name__']);
    assert.deepEqual(query.directions, ['Ascending', 'Ascending']);
    assert.equal(query.Offset, 0);
    assert.ok(query.Limit >= 1 && query.Limit <= 201);
  }
  if (!previous.profile) {
    assert.deepEqual(metrics.pageQueries, old.pageQueries);
    // For a one-row day a single bounded query includes the sentinel probe.
    assert.deepEqual(metrics.boundaryQueries,
      [{...old.boundaryQueries[0], Limit: 2}, ...old.boundaryQueries.slice(2)]);
    const shape = report => report.density.map(d => [d.perDay, d.reads, d.pages]);
    assert.deepEqual(shape(next), shape(previous));
  }

  assert.equal(next.samples.length, 86);
  const collections = {...previous.collections};
  let deletes = 0, openings = 0, queries = 0;
  for (const [i, prior] of previous.samples.entries()) {
    const row = next.samples[i];
    assert.equal(row.Action, prior.Action);
    assert.equal(row.Writes, prior.Writes);
    const expected = [prior.Reads, prior.Misses, prior.Pages];
    if (row.Action === 'delete') {
      const survives = counts[deletes] === counts[deletes + 1];
      // BatchGet always checks both the revision and the affected reference.
      expected[0] += 1 + Number(survives);
      expected[1] += Number(!survives);
      collections.consolidated++;
      collections.transactions += Number(survives);
      deletes++;
    } else if (previous.samples[i - 1]?.Action === 'delete') {
      assert.equal(row.Action, 'portfolio');
      expected[0] -= counts[deletes];
      expected[2] -= 1 + Math.floor(counts[deletes] / 250);
      assert.equal(row.Reads, 4);
      assert.ok(row.Bytes < prior.Bytes);
      collections.transactions -= counts[deletes];
      openings++;
    } else if (row.Action === 'ledger') {
      assert.ok(row.Pages >= 1 && row.Pages <= prior.Pages);
      expected[2] = row.Pages;
      queries += row.Pages;
    }
    assert.deepEqual([row.Reads, row.Misses, row.Pages], expected, row.Action + ' #' + i);
    assert.equal(row.Bytes > 0, row.Reads > 0);
  }
  assert.deepEqual([deletes, openings], [4, 4]);
  assert.equal(queries, metrics.pageQueries.length);
  assert.deepEqual(next.collections, collections);
  assert.deepEqual(next.grouped.map(g => g.action), previous.grouped.map(g => g.action));
  const total = (rows, field) => rows.reduce((sum, r) => sum + r[field], 0);
  for (const group of next.grouped) {
    const rows = next.samples.filter(r => r.Action === group.action);
    assert.equal(group.calls, rows.length);
    for (const field of ['Reads', 'Misses', 'Pages', 'Bytes', 'Writes'])
      assert.equal(group[field.toLowerCase()], total(rows, field));
  }
  assert.equal(next.documents, total(next.samples, 'Reads'));
  assert.ok(next.documents < previous.documents);
  const readBytes = total(next.samples, 'Bytes');
  assert.ok(next.writeBytes > 0 && readBytes < total(previous.samples, 'Bytes'));
  console.log('E06 · blocos após exclusão e extrato', {documents: next.documents, readBytes,
    ledgerQueries: queries, targetMet: next.documents <= Math.floor(reference.documents / 5),
    reductionPct: +(100 * (1 - next.documents / reference.documents)).toFixed(2)});
};
