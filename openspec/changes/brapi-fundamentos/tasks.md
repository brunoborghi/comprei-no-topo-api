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

- [x] 1.1 Testes de `design.md` Onda 1.
- [x] 1.2 `BrapiFinancialsReader`; `AnalyzeAsset` aceita `brapi`.
- [x] 1.3 Aceite comum.

## 2. Onda 2 · FII

- [x] 2.1 Testes de `design.md` Onda 2.
- [x] 2.2 `BrapiFiiReader`.
- [x] 2.3 Aceite comum.

## 3. Onda 3 · Buscador

- [x] 3.1 Testes de `design.md` Onda 3.
- [x] 3.2 `BrapiScreenerReader`.
- [x] 3.3 Aceite comum.

## 4. Onda 4 · Exposição real

- [x] 4.1 Testes de `design.md` Onda 4, com carteira sintética.
- [x] 4.2 `BrapiHoldingsReader` e `PortfolioExposure`.
- [x] 4.3 Aceite comum.
- [x] 4.4 Respostas reais de `funds/holdings` nos testes; FII informado como ação e código repetido entre países corrigidos.
- [x] 4.5 Espera de 6 horas depois de falha no meio de um fundo grande.

## 5. Onda 5 · Indicadores e relatório da raspagem

- [x] 5.1 Testes do passo BRAPI no job e da ordem em `/fundamentals/{ticker}`.
- [x] 5.2 Testes da gravação de diferenças e de `fundamentals/compare`.
- [x] 5.3 Código.
- [ ] 5.4 Aceite comum. Anotar em `validacao.md` a data de início dos 14 dias. Aceite comum verde em 30/12/2026; a data depende da publicação da API e do executor.

## 5B. Onda 5B · CNPJ e rotas do app sem a raspagem (sozinha, antes da Onda 6)

- [x] 5B.1 Testes de `design.md` Onda 5B: ordem das fontes do CNPJ, validação, conflito e raspagem desligada.
- [x] 5B.2 CNPJ de `stocks/profile` no modelo e no cliente; guarda junto do complemento por posição; `identity` em `fundamentals/compare`.
- [x] 5B.3 Testes e código: `/profile/{ticker}` e `/portfolio/fundamentals` com a BRAPI na frente, `checks` por posição e sem o complemento do Investidor10; P/VP e valor patrimonial por cota de FII pela leitura de FII.
- [ ] 5B.4 Contrato: captura, SHA-256 e `openapi.yaml` no app para `checks` e `identity`, no mesmo ciclo. Captura e SHA-256 desta API feitos em 31/12/2026; falta o app.
- [ ] 5B.5 Aceite comum. Gravar com a chave a resposta de `stocks/profile` com o CNPJ antes de publicar. A gravação de 30/12/2026 (`stocks-profile.PETR4.json`) já traz `cnpj`, e o teste do cliente a lê. O aceite comum fecha com o CI do PR.
- [ ] 5B.6 Depois de publicado e do executor atualizado: anotar em `validacao.md` a contagem de `identity` por origem.

## 6. Onda 6 · Desligar a raspagem (sozinha, 14 dias depois da Onda 5 e depois da 5B)

- [ ] 6.1 Levar `fundamentals/compare` ao titular e registrar a decisão por indicador em `validacao.md`.
- [x] 6.2a Valores `fundamentus` e `investidor10` em `DISABLED_MARKET_ADAPTERS`, com teste de cada uma desligada sozinha. Falta copiar a captura e o SHA-256 para o app (campo `disabled` de `sync-fundamentals`).
- [x] 6.2b `DISABLED_MARKET_ADAPTERS` nos scripts de deploy: `cloud_run.py` a leva da variável de repositório à API e `render_worker.py` a copia para o executor. Nome desconhecido interrompe os dois.
- [ ] 6.2c Desligar uma raspagem de cada vez e conferir a coleta seguinte antes da próxima.
- [x] 6.2d Terceira página raspada removida em 01/01/2027, por decisão do titular, sem esperar os 14 dias: respondia 403 a tudo. Ver `design.md`, Onda 5B.
- [ ] 6.3 Sete dias depois: remover o código das duas raspagens e a vacância manual.
- [ ] 6.4 Aceite comum.
