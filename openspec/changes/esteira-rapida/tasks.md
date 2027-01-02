# Tarefas

Três ondas, com os mesmos números das ondas do app. O desenho está em `openspec/changes/esteira-rapida/design.md` de `comprei-no-topo-app`; as seções citadas são de lá.

**Antes de começar:** `git fetch` e conferir a distância até `origin/main`.

**Toda onda termina com** `node --test tools/ci/*.test.cjs`, `dotnet format CompreiNoTopo.sln --verify-no-changes --no-restore` e a CI do próprio PR verde.

## Onda 1. Liberar o merge (sozinha)

- **Arquivos:** `.github/workflows/deploy-cloudrun.yml`.
- **Depende de:** tarefa 1.1 do app (o medidor e a linha de base dos dois repositórios).

- [x] 1.1 Job `alert` em `deploy-cloudrun.yml`, conforme a seção 2 do desenho ("Aviso de `main` quebrada"): `if: always()`, `permissions: issues: write`, abre ou comenta a issue `main-quebrada` quando `verify` falha e fecha quando passa. Criar o rótulo.
- [x] 1.2 Provar com `workflow_dispatch` num ramo de teste, nos dois sentidos. O job de deploy não pode rodar nessa prova: conferir a condição `test "$GITHUB_REF" = refs/heads/main`. Feito em 02/01/2027, num ramo descartável sem o job de deploy (issue 170).
- [x] 1.3 (feito em 02/01/2027) A troca do ruleset é a tarefa 1.4 do app, feita nos dois repositórios de uma vez, com a autorização do titular.

## Onda 2. CI seletiva e cobertura fora do PR (em paralelo com a onda 2 do app)

- **Arquivos:** `tools/ci/changed.cjs`, `tools/ci/changed.test.cjs`, `.github/workflows/ci-pr.yml`, `.github/workflows/coverage.yml`, `AGENTS.md`.
- **Depende de:** onda 1; tarefa 2.1 do app (o classificador).

- [x] 2.1 Copiar `tool/ci/changed.cjs` e o teste do app para `tools/ci/`. Lista de documentação daqui: `docs/**`, `openspec/**`, `*.md` na raiz, `.github/pull_request_template.md`. Sem a saída `android`. Ficam fora da lista: `tools/**`, `.github/workflows/**`, `src/**`, `tests/**`, `Dockerfile`, `global.json`, `*.sln`.
  - Feito em 02/01/2027. `RetiredSourceTests` lê `docs/`, `openspec/`, `.github/` e `README.md` em tempo de teste. A lista ficou como está e a mesma busca virou um passo que roda sempre no job `unit` ("Keep the removed source out of the documents").
- [x] 2.2 `ci-pr.yml`: job `changes`. No job `unit`, os passos até "Test the deploy verification gate" rodam sempre; do "Restore dependencies" em diante, só com `code`. O job `integration` roda só com `code`. Acrescentar `changed.test.cjs` ao passo que roda `reuse-verification.test.cjs`.
- [x] 2.3 Job final `ci`: aceitar `skipped` só no que `changes` dispensou. Os passos de coleta, comparação de cenários e publicação do contrato rodam só com `code`. O nome do check não muda.
- [x] 2.4 Tirar de `ci-pr.yml` o passo "Collect coverage after the full unit suite" e a linha `artifacts/**/coverage.cobertura.xml` do artefato final. Criar `coverage.yml` (`schedule` diário e `workflow_dispatch`) com restauração, build, a mesma linha de `dotnet test --collect` e o artefato `api-coverage-<sha>`. Manter o comentário sobre os testes de fronteira rodarem em binário sem instrumentação.
- [x] 2.5 Conferir se algum documento ou verificador lê a cobertura do artefato do PR (`docs/`, `tools/`, `openspec/specs/`). Se ler, apontar para o artefato novo. `AGENTS.md`: a frase sobre o relatório de cobertura passa a citar o workflow diário.
  - Ninguém lia a cobertura do artefato do PR. Além do `AGENTS.md`, `docs/arquitetura/aceite-e-manutencao.md` descrevia a coleta como segunda execução da CI e foi atualizado.
- [x] 2.6 Provar com dois PRs de teste: só `docs/`; `docs/` mais um arquivo de `src/`. Resultado abaixo, na seção "Prova da onda 2".
- [x] 2.7 Diagnóstico de `Workload 2`: comparar os tempos por cenário nas dez execuções mais recentes (artefato `api-tests-<sha>`, arquivos `workload*.json` e `.trx`). Se a variação vier de um cenário, mover o cenário entre as partes 1 e 2 em `tools/verify-integration.ps1`. Se vier da subida do emulador, registrar e não mexer.
  - Medido em 02/01/2027, em 14 execuções aprovadas: o passo das integrações de `Workload 2` foi de 151 s a 322 s. Nos relatórios `.trx` de oito delas, os três cenários pesados (`ReferencePortfolio`, `VerifiedCommands`, `PagedLedger`) ficam mais lentos juntos, na mesma proporção (de 138 s a 309 s na soma). A subida do emulador custa cerca de 12 s nas duas pontas. Na execução mais lenta, `Workload 1` rodou em tempo normal. A variação vem da máquina sorteada, não de um cenário nem do emulador. Nenhum cenário foi movido.

## Onda 3. Fecho

- **Depende de:** onda 2 na `main` há três dias.

- [ ] 3.1 Rodar `node tool/ci/measure.cjs --repo brunoborghi/comprei-no-topo-api` a partir do app e comparar com as metas da seção 1 do desenho. O resultado fica em `docs/esteira.md` do app.
- [x] 3.2 `README.md`: a seção de CI/CD cita a verificação na `main`, a CI seletiva e a cobertura diária.
- [ ] 3.3 Aplicar o delta em `openspec/specs/repo-governance-and-cicd/spec.md`, rodar `openspec validate --all --strict` e arquivar.

## Prova da onda 2

Feita em 02/01/2027, depois do merge do PR 174.

| PR | Altera | Jobs que rodaram | Trabalho | Execução |
|---|---|---|---|---|
| 175 | só `openspec/changes/` | classificador 7 s; verificadores 10 s; integrações dispensadas; job final 5 s | 22 s | 164 s |
| 176 (descartado) | `docs` e um arquivo de `src/` | tudo: build e testes 251 s; integrações de 155 s a 204 s | 1.029 s | 281 s |

- No PR 175, 118 s dos 164 s foram espera por máquina do job final: havia outras execuções da conta ocupando as máquinas. É a primeira medida em que a fila pesa, e conta para a decisão sobre o plano pago (D2 do app).
- A conferência da onda 1 aconteceu sozinha: o PR 172 foi integrado atrás da `main`, o deploy registrou "o código do merge difere do PR", rodou a verificação inteira e só então publicou.
