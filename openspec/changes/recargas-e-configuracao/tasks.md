# Tarefas: Recargas e configuração pela plataforma (API)

Ler `levantamento.md`, `proposal.md` e `design.md` desta pasta antes de começar. As tarefas do app estão na mudança de mesmo nome em `comprei-no-topo-app`. Cada onda é um PR. Nenhum ticker, saldo, valor ou e-mail do titular entra em arquivo versionado.

Aceite comum: o bloco "Validação" de `design.md`.

## 0. Onda 0 · Fundação (sozinha)

Não muda comportamento: os padrões são os valores de hoje (coluna "Onda 0" de D0.1).

- [x] 0.1 Testes e código de D0.1: `SettingsCatalog` com todas as chaves, tipos, limites e a validação cruzada.
- [x] 0.2 Testes e código de D0.2: `ISettings`, foto de 60 s, precedência plataforma, ambiente, padrão; falha de leitura mantém a foto; `CONFIG_SOURCE=env`.
- [x] 0.3 `system/config` com `values` e `revision`; histórico em `revisions`, com corte em 200; leitura do `maintenanceMode` antigo.
- [x] 0.4 Rotas de D0.3, todas, com a forma final; `access.csv`; registros em `ServiceCollectionExtensions.cs`, inclusive a fábrica do limitador que a 1C vai alimentar.
- [x] 0.5 Testes de `PUT`: tudo ou nada, `409` por revisão, cada código de `422`, chave desconhecida, `null` volta ao padrão.
- [x] 0.6 `tools/firestore`: `system/**` negado a clientes, com teste.
- [x] 0.7 `CONFIG_SOURCE` nos dois scripts de deploy, com teste em `tools/deploy`.
- [x] 0.8 Captura do contrato em `Tests/contracts.runtime.json`. O `openapi.yaml` e o `firestore-contract.json` ficam na mudança do app (tarefa 0.1 de lá).
- [x] 0.9 Aceite comum. Publicar e conferir em produção: `GET /api/v1/admin/config` lista as chaves com `origin` `env` ou `default`, e o consumo do dia não mudou de ordem de grandeza. Conferido em 31/12/2026, 16:13 UTC: 71 chaves, 70 `default` e 1 `env` (`flags.bdiEnabled`), `revision` 0. Ressalva: a BRAPI somava 343 requisições no dia UTC, de um teto de 12.000, mas não havia medição anterior à Onda 0 e a Onda 1 já estava em parte publicada. A ordem de grandeza não foi comparada; a medição de 5 pregões de `design.md` acompanha o consumo.

## 1. Onda 1 · Cinco PRs em paralelo (depois da Onda 0)

### 1A · Cotações, velas e pregão

- [x] 1A.1 Testes de D1A.1 a D1A.4: guarda por ticker, janela alinhada, pedido em voo compartilhado, lista inteira em `/quotes`.
- [x] 1A.2 Testes de D1A.5: os quatro mercados, feriado, tolerância, horário de verão de Nova York, mercado por símbolo.
- [x] 1A.3 Testes de D1A.6 e D1A.7: velas diárias guardadas até a abertura; prazos pela configuração.
- [x] 1A.4 Código. Trocar os padrões de `market.quote.openSeconds`, `market.candles.intradaySeconds` e `market.candles.dailyOpenSeconds`.
- [x] 1A.5 `sessions` em `GET /api/v1/config`.
- [ ] 1A.6 Aceite comum. Em produção: duas leituras de `/quotes` do mesmo ticker de teste dentro da janela somam 1 em `sent.quote`.

### 1B · Orçamento e consumo

- [x] 1B.1 Testes e código de D1B.1.
- [x] 1B.2 Testes e código de D1B.2: virada do dia, corte em 90, rota de uso.
- [ ] 1B.3 Aceite comum. Em produção, no dia seguinte: `days` tem o dia anterior.

### 1C · Chaves e limites

- [x] 1C.1 Testes: cada chave de `chaves` ligada e desligada sem reinício; resposta de cada rota igual à de hoje com a variável equivalente.
- [x] 1C.2 Testes dos limites por minuto pela configuração.
- [x] 1C.3 Código e aceite comum.

### 1D · IA, listas e conteúdo

- [x] 1D.1 Testes e código de D1D.1.
- [x] 1D.2 Testes e código de D1D.2. Conferir no teste que nenhum texto de entrada ou saída é gravado.
- [x] 1D.3 Testes e código de D1D.3.
- [ ] 1D.4 Aceite comum.

### 1E · Acesso e financeiros

- [x] 1E.1 Testes de D1E.1: união das listas, origem `deploy`, recusa de se remover, `403` após a releitura.
- [x] 1E.2 Código de D1E.1; `PUT /admin/access` deixa de responder `409`.
- [x] 1E.3 `validacao.md`: caminhos que usam a reserva de CDI e IPCA e em que condição.
- [x] 1E.4 Testes e código de D1E.2.
- [x] 1E.5 Aceite comum.

### 1F · Acesso direto ao banco do app

- [x] 1F.1 Testes de D1F.2 em `rules.test.cjs`, antes da regra.
- [x] 1F.2 Testes e código de D1F.1, D1F.3 e D1F.4.
- [x] 1F.3 Aceite comum, com Rules, Identity e Operations no emulador.
- [x] 1F.4 Antes do merge: o titular concede a `cnt-api-runtime` escrita no banco nomeado (`docs/arquitetura/seguranca.md`, seção 2). Conferido em 31/12/2026, 18:43 UTC, antes de a revisão nova entrar em serviço: `roles/datastore.user` com condição limitada ao banco nomeado.
- [x] 1F.5 Depois do deploy: publicar as regras no banco nomeado e conferir com uma conta liberada só pela tela, antes e depois de removê-la. Conferido em 31/12/2026: regras publicadas às 19:01 UTC, idênticas a `named.rules` de `main` fora a lista do deploy. A inclusão pela tela chegou à cópia na revisão 1 e a remoção na revisão 2, só com `revision` e `allowed`, sem falha no log. O titular testou o acesso da conta incluída e a perda dele depois da remoção. A mesma publicação levou ao ar as regras de `notices`, `devices` e `priceAlerts` da Onda 0 de `brapi-acompanhamento`.

## 2. Onda 2 · Fecho (sozinha, depois de todas as 1 e da Onda 2 do app)

- [ ] 2.1 `README.md`, `docs/arquitetura/rotinas.md` e a nota em `brapi-fonte-principal/design.md`.
- [ ] 2.2 `validacao.md`: consumo por classe em 5 pregões, antes e depois, de `GET /admin/usage/brapi`. Marca também a tarefa 1A.4 de `brapi-fonte-principal` se o dia ficar abaixo de 6.000.
- [ ] 2.3 `openspec validate --all --strict` e arquivar.
