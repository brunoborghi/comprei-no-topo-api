'use strict';
const assert = require('node:assert/strict');
const { execFileSync, spawnSync } = require('node:child_process');
const test = require('node:test');

// Lê o índice do Git, sem varrer artefatos ou imprimir o conteúdo dos arquivos.
const privateFile = file => /(?:^|\/)(?:\.env(?:\.(?!example$)[^/]+)?|key\.properties|[^/]*service[-_]?account[^/]*\.json|[^/]*\.(?:pem|pfx|p12|jks|key|keystore|p8|mobileprovision))$/i.test(file);

test('distingue modelos públicos e credenciais locais', () => {
  for (const file of ['android/key.properties', '.env.production', 'release.JKS', 'a/service-account.json']) {
    assert.ok(privateFile(file));
  }
  assert.ok(!privateFile('.env.example'));
  assert.ok(!privateFile('src/key.cs'));
});

test('sem credencial local nem chave privada no índice', () => {
  const files = execFileSync('git', ['ls-files', '-z'], { encoding: 'utf8' }).split('\0');
  assert.equal(files.filter(privateFile).length, 0, 'Remova os arquivos privados do índice');
  const result = spawnSync('git', ['grep', '--cached', '-I', '-q', '-E', '-e',
    '-----BEGIN ([A-Z0-9]+ )*PRIVATE KEY-----', '--'], { stdio: 'ignore' });
  assert.equal(result.status, 1, result.status === 0
    ? 'Chave privada detectada. Remova e revogue a credencial afetada.'
    : 'Falha na verificação de chaves');
});
