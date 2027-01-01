# Tarefas: Acompanhamento pela BRAPI (API)

Ler `proposal.md` e `design.md` desta pasta e `openspec/changes/brapi-fonte-principal/estudo.md` antes de começar. As tarefas do app estão na mudança de mesmo nome em `comprei-no-topo-app`. Cada onda é um PR. Nenhum ticker, saldo ou valor do titular entra em arquivo versionado.

Aceite comum: o bloco "Validação" de `brapi-fonte-principal/design.md`.

## 0. Onda 0 · Contrato e rotas vazias (sozinha, depois de `brapi-fundamentos` Onda 0)

- [x] 0.1 Métodos e modelos do cliente BRAPI listados em `design.md`, com teste sobre as respostas gravadas na sondagem. Notícias e curva de DI pedem a chave: a sondagem rodou em 31/12/2026 e as respostas estão nos testes.
- [x] 0.2 DTOs, arquivos de rotas, classes vazias, registro e o workflow desligado.
- [x] 0.3 Conferir em `firestore-contract.json` do app os valores de `AlertRuleType` e como cada regra de valor usa `targetValue`; ajustar a tabela de regras de `design.md` se diferirem.
- [x] 0.4 `tools/firestore/named.rules` e `tools/firestore/rules.test.cjs` para `notices`, `devices` e as regras novas de `priceAlerts`.
- [x] 0.5 `access.csv` e captura do contrato.
- [ ] 0.5b `openapi.yaml` e `firestore-contract.json` no app.
- [x] 0.6 Aceite comum.

## 1. Onda 1 · Notícias (em paralelo com 2 a 4)

- [x] 1.1 Testes de `design.md` Onda 1.
- [x] 1.2 `BrapiNewsReader` e a ordem das fontes em `NewsAndLogoService`.
- [x] 1.3 Aceite comum.
- [x] 1.4 Respostas reais de `news` e `news/market` nos testes.

## 2. Onda 2 · Agenda, administradores e acionistas

As subscrições dependiam de `brapi-fonte-principal` 1B, que não gravou `sources.brapiSubscriptions`. A agenda consulta a BRAPI; ver "Onda 2 · Como ficou" em `design.md`.

- [x] 2.1 Testes de `design.md` Onda 2.
- [x] 2.2 Resultados e subscrições em `MarketCalendarService`; `BrapiOwnershipReader`.
- [x] 2.3 Aceite comum.
- [x] 2.4 Respostas reais de resultados, subscrições, administradores e acionistas nos testes; volume não informado corrigido.

## 3. Onda 3 · Alertas no servidor

Só Web e Android: o iOS fica fora por decisão de 31/12/2026, sem chave APNs. O código não depende do titular. Ligar a agenda (3.3) e o alerta de teste (3.5) dependem dos pré-requisitos de `design.md` e de uma revisão nova do executor.

- [x] 3.1 Testes de `design.md` Onda 3.
- [x] 3.2 `AlertsWorker`, `PushSender` e a rota de avaliação.
- [ ] 3.3 Ligar a agenda em `evaluate-alerts.yml`, depois que um disparo manual confirmar que a consulta de grupo roda no banco Enterprise sem índice.
- [x] 3.4 Aceite comum.
- [x] 3.4.1 Motivo de nada avaliado, contagem de alertas considerados e validade dos recibos.
- [ ] 3.5 Depois de publicado, com o pedido do titular: alerta de teste e registro em `validacao.md`.
- [ ] 3.6 Uma semana depois: medir o atraso do agendador; acima de 15 minutos, abrir a tarefa de Cloud Scheduler.

## 4. Onda 4 · Opções e curva de juros

- [x] 4.1 Testes de `design.md` Onda 4.
- [x] 4.2 `BrapiOptionsReader` e `YieldCurves`.
- [x] 4.3 Aceite comum.
- [x] 4.4 Respostas reais de `DI1`, `DAP` e do ativo sem opções nos testes.
