'use strict';
const test = require('node:test');
const assert = require('node:assert/strict');
const { decide, update } = require('./main-alert.cjs');

function fake(open) {
  const calls = [];
  const gh = args => {
    calls.push(args.slice(0, 2).join(' '));
    return args[1] === 'list' ? JSON.stringify(open) : '';
  };
  return { gh, calls };
}
const input = (verify, verified = 'false') => ({ verify, verified, sha: 'abc', runUrl: 'url' });

test('só falha e sucesso comprovado mudam o estado', () => {
  assert.equal(decide({ verify: 'failure' }), 'broken');
  assert.equal(decide({ verify: 'success' }), 'healthy');
  assert.equal(decide({ verify: 'skipped', verified: 'true' }), 'healthy');
  assert.equal(decide({ verify: 'skipped', verified: 'false' }), 'unknown');
  assert.equal(decide({ verify: 'cancelled' }), 'unknown');
  assert.equal(decide({ verify: '' }), 'unknown');
});

test('falha sem issue aberta cria a issue', () => {
  const { gh, calls } = fake([]);
  assert.equal(update(gh, input('failure')), 'issue criada');
  assert.deepEqual(calls, ['issue list', 'issue create']);
});

test('falha com issue aberta comenta na mesma issue', () => {
  const { gh, calls } = fake([{ number: 9 }]);
  assert.equal(update(gh, input('failure')), 'comentário na issue 9');
  assert.deepEqual(calls, ['issue list', 'issue comment']);
});

test('sucesso fecha a issue aberta', () => {
  const { gh, calls } = fake([{ number: 9 }]);
  assert.equal(update(gh, input('skipped', 'true')), 'issue 9 fechada');
  assert.deepEqual(calls, ['issue list', 'issue close']);
});

test('sucesso sem issue aberta não faz nada', () => {
  const { gh, calls } = fake([]);
  assert.equal(update(gh, input('success')), 'sem alteração');
  assert.deepEqual(calls, ['issue list']);
});

test('execução cancelada não consulta nem altera', () => {
  const { gh, calls } = fake([{ number: 9 }]);
  assert.equal(update(gh, input('cancelled')), 'sem alteração');
  assert.deepEqual(calls, []);
});
