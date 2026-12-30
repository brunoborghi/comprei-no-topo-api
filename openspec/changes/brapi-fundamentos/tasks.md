# Tarefas: Fundamentos pela BRAPI (API)

Ler `proposal.md` e `design.md` desta pasta e `openspec/changes/brapi-fonte-principal/estudo.md` antes de começar. As tarefas do app estão na mudança de mesmo nome em `comprei-no-topo-app`. Cada onda é um PR. Nenhum ticker, saldo ou valor do titular entra em arquivo versionado.

Aceite comum: o bloco "Validação" de `brapi-fonte-principal/design.md`.

## 0. Onda 0 · Contrato e rotas vazias (sozinha, depois de `brapi-fonte-principal` Onda 0)

- [x] 0.1 Métodos e modelos do cliente BRAPI listados em `design.md`, com teste de leitura sobre as respostas gravadas na sondagem.
- [x] 0.2 DTOs, arquivos de rotas, classes leitoras vazias e registro.
- [x] 0.3 `access.csv` e captura do contrato.
- [x] 0.4 Aceite comum. As rotas novas respondem `404` com `not_available`.
- [ ] 0.5 `openapi.yaml`, captura e SHA-256 no app (tarefa 0.1 da mudança de lá).

## 1. Onda 1 · Resultados (em paralelo com 2 a 5)

- [ ] 1.1 Testes de `design.md` Onda 1.
- [ ] 1.2 `BrapiFinancialsReader`; `AnalyzeAsset` aceita `brapi`.
- [ ] 1.3 Aceite comum.

## 2. Onda 2 · FII

- [ ] 2.1 Testes de `design.md` Onda 2.
- [ ] 2.2 `BrapiFiiReader`.
- [ ] 2.3 Aceite comum.

## 3. Onda 3 · Buscador

- [ ] 3.1 Testes de `design.md` Onda 3.
- [ ] 3.2 `BrapiScreenerReader`.
- [ ] 3.3 Aceite comum.

## 4. Onda 4 · Exposição real

- [ ] 4.1 Testes de `design.md` Onda 4, com carteira sintética.
- [ ] 4.2 `BrapiHoldingsReader` e `PortfolioExposure`.
- [ ] 4.3 Aceite comum.

## 5. Onda 5 · Indicadores e relatório da raspagem

- [x] 5.1 Testes do passo BRAPI no job e da ordem em `/fundamentals/{ticker}`.
- [x] 5.2 Testes da gravação de diferenças e de `fundamentals/compare`.
- [x] 5.3 Código.
- [ ] 5.4 Aceite comum. Anotar em `validacao.md` a data de início dos 14 dias. Aceite comum verde em 30/12/2026; a data depende da publicação da API e do executor.

## 6. Onda 6 · Desligar a raspagem (sozinha, 14 dias depois da Onda 5)

- [ ] 6.1 Levar `fundamentals/compare` ao titular e registrar a decisão por indicador em `validacao.md`.
- [ ] 6.2 `DISABLED_MARKET_ADAPTERS` nos scripts de deploy.
- [ ] 6.3 Sete dias depois: remover o código das três raspagens e a vacância manual.
- [ ] 6.4 Aceite comum.
