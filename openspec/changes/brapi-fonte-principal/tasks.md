# Tarefas: BRAPI como fonte principal da B3 (API)

Ler `estudo.md`, `proposal.md` e `design.md` desta pasta antes de começar. As tarefas do app estão na mudança de mesmo nome em `comprei-no-topo-app`. Cada onda é um PR. Nenhum ticker, saldo ou valor do titular entra em arquivo versionado.

Aceite comum: o bloco "Validação" de `design.md`.

## 0. Onda 0 · Fundação (sozinha)

- [x] 0.1 D0.1: `BrapiLiveProbeTests`, respostas gravadas em `Tests/Fixtures/brapi/v2/` e `sondagem.md` com S1 a S12. Marcar a tarefa 1.4a de `pendencias-da-carteira`. S7 e S12 seguem em aberto e não travam a Onda 1.
- [x] 0.2 Se S1 contar 20 por lote: rever os tetos de D0.3 em `design.md` e a tabela 6 de `estudo.md` antes de seguir. Não se aplica: um lote de 20 conta 1, e os tetos ficam.
- [x] 0.3 Testes e código de D0.2: `BrapiClient`, `BrapiModels`, `BrapiBatcher`, `BrapiSymbols`, cliente nomeado `BrapiUpstream`.
- [x] 0.4 Testes e código de D0.3: `BrapiBudget`, classes de uso, corte por cota restante, variáveis nos dois scripts de deploy.
- [x] 0.5 Testes e código de D0.4: `TwrMarketRefresh` aceita a série pelo ticker canônico.
- [x] 0.6 Testes e código de D0.5: `MarketSourcePolicy` e `MARKET_B3_PRIMARY`, padrão `yahoo`.
- [x] 0.7 `system/status` com o consumo da BRAPI; captura do contrato. O `openapi.yaml` fica na mudança do app.
- [x] 0.8 Aceite comum. Publicar e conferir em produção que nada mudou de fonte. Conferido em 30/12/2026: cotações do Yahoo; em `system/status`, chave configurada, teto de 12.000 e nenhuma pausa. `monthRemaining` ainda nulo.

## 1. Onda 1 · Troca de fonte (três PRs em paralelo, depois da Onda 0)

### 1A · Cotações e velas

- [x] 1A.1 Testes de `/quotes` em lote, reserva Yahoo, guarda de 120 s e regra dos 30 minutos.
- [x] 1A.2 Testes de `/candles` com `includeRaw`, queda de intraday antigo para diário (corrigida em 1A.5) e índices sem OHLC.
- [x] 1A.3 Código; padrão de cotação e velas da B3 para `brapi`; sai a lista de quatro tickers sem chave.
- [x] 1A.5 Correção: `/candles` devolve o intervalo pedido, com o Yahoo onde a BRAPI não tem o intraday. Teste com cada par de período e intervalo do app.
- [ ] 1A.4 Aceite comum. Em produção: `Source = brapi` para um ticker de teste e consumo do dia abaixo de 6.000.

### 1B · Proventos e eventos de quantidade

Depende de `pendencias-da-carteira` Onda 2 publicada.

- [x] 1B.0 (cumprida em 31/12/2026, 15:47 UTC: `synced=true`, `pending=[]`, 20 de 20 proventos) Pré-requisito: coleta oficial com `synced=true` e `pending=[]` no executor com o PR 106. Ler antes a "Revisão de 31/12/2026" em `design.md`, que vale sobre o texto original da onda.
- [x] 1B.1 Testes de roteamento por tipo e lote misto.
- [x] 1B.2 Testes de `rawRate`, `RestatementRule = 2` e identificador estável sobre as respostas gravadas.
- [x] 1B.3 Testes de `split` e `bonus` a partir de `stockDividends`; amortização fora da renda.
- [x] 1B.4 Testes de precedência, janela conciliada intacta e `sources.divergences`; `aliases` e ajuste manual por identificador antigo; registro anterior a 30/06/2008; coleta com a BRAPI fora e a B3 respondendo.
- [x] 1B.5 Código; passo BRAPI em `sync-official`; padrão de proventos e eventos para `brapi`.
- [ ] 1B.6 Aceite comum. Em produção, com o pedido do titular: reconciliação e contagem de eventos por fonte antes e depois em `validacao.md`, sem valores do titular. Com a contagem, rever a tolerância da duplicata (3 dias e 1%, decisão de 31/12/2026).
- [ ] 1B.7 Depois do merge: revisão nova do executor de rotinas, e só então a medição de 1B.6.

### 1C · Catálogo, busca, perfil e logos

- [x] 1C.1 Testes do catálogo por `/api/v2/tickers`, classe por `subType` e busca sobre o catálogo guardado.
- [x] 1C.2 Testes do perfil pelos três endpoints, unidades e `OfficialIndicators.Restricted`.
- [x] 1C.3 Código; aviso de troca de código em `system/status`; logos por `logoUrl`.
- [x] 1C.4 Aceite comum.

### 1T · Imposto dos Fundos Listados

Depende da 1C publicada (classe `Fundos Listados` e `subType` no catálogo guardado). Um PR, sozinho em `TaxCalculation.cs`, `TaxRules.cs` e `TaxInputs.cs`. Precisa estar publicado antes de o app liberar o registro da classe nova (onda 1F do app).

- [x] 1T.1 Testes do tipo do fundo: `subType` do catálogo guardado decide entre `fi-infra`, `fi-agro`, `fip` e `fidc`; ticker fora do catálogo é "a conferir".
- [x] 1T.2 Testes das três regras decididas pelo titular: FI-Infra isento, Fiagro no grupo dos FIIs, FIP e FIDC fora do cálculo e marcados "a conferir".
- [x] 1T.3 Teste de regressão: `FIIs`, `Ações BR`, `ETFs`, `BDRs` e `Direitos` dão o mesmo resultado de antes, sobre os casos já existentes.
- [x] 1T.4 Código; `TaxRules.Edition` passa a `RV-BR-2025-2026.v2`. `tools/firestore/named.rules` não valida `assetClass`, então não mudou.
- [x] 1T.5 Aceite comum. Conferir a regra vigente de 2026 em fonte oficial e registrar em `validacao.md`; se divergir, parar e avisar o titular. Conferida em 30/12/2026, sem divergência.

## 2. Onda 2 · Fechamentos, índices, Tesouro e calendário (depois de 1A e 1B)

- [x] 2.1 Testes e código de D2.1: `dailyCloses` de ações com bruto e ajustado; sai o corte de `TwrMarketRefresh` para a B3.
- [x] 2.2 Testes e código de D2.2: `brapiClose` ao lado do COTAHIST e `closes/compare`.
- [x] 2.3 Testes e código de D2.3, D2.4 e D2.5.
- [x] 2.4 Testes e código de D2.6: `divergences` e `source_divergence`.
- [ ] 2.5 Contrato: captura e `openapi.yaml` no app, no mesmo ciclo. A captura da API está feita; falta o app.
- [x] 2.6 Aceite comum.
- [ ] 2.7 Catorze dias depois: ler `closes/compare`, trocar a ordem do fechamento mensal para os tickers sem divergência e registrar o resultado em `validacao.md`.

## 3. Onda 3 · Limpeza (sozinha, depois de tudo publicado)

- [ ] 3.1 Remover o caminho do plano gratuito, a lista de quatro tickers sem chave (`FreeBrapiTickers`) e as chamadas antigas (D "Onda 3").
- [ ] 3.2 Reescrever as expectativas de `BrapiCeilingTests.cs` (tetos 30 e 5, perfil semanal), `BrapiDailyAnswerTests.cs` (uma resposta por dia) e `BrapiQuotaTests.cs` (Yahoo primeiro no índice, formato aprendido, lista sem chave). Nenhum outro teste existente muda de expectativa.
- [ ] 3.3 Remover `ParseBrapiCashDividends` e maisretorno se as condições de `design.md` valerem; senão, registrar o motivo.
- [ ] 3.4 `validacao.md` com o consumo real do ciclo.
- [ ] 3.5 Atualizar `AGENTS.md` e `docs/` onde descrevem a ordem das fontes.
- [ ] 3.6 Aceite comum.
