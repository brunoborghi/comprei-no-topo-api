'use strict';
const test = require('node:test');
const assert = require('node:assert/strict');
const { required, verify } = require('./evidence.cjs');

test('faltando qualquer grupo, cobertura ou amostra não há aceite', () => {
  assert.ok(required.includes('integration/Workload-3.trx'));
  assert.ok(required.includes('integration/Recovery-Large.trx'));
  assert.ok(required.includes('integration/Recovery-Rest.trx'));
  assert.ok(required.includes('integration/rules.tap'));
  assert.ok(required.includes('coverage/coverage.cobertura.xml'));
  assert.doesNotThrow(() => verify(() => true));
  for (const omitted of required) {
    assert.throws(() => verify(file => file !== omitted), error => error.message.includes(omitted));
  }
});
