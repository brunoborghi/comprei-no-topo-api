# Design: Recargas e configuração pela plataforma (API)

Ler `levantamento.md` e `proposal.md` antes. As linhas citadas são de 31/12/2026: confirme antes de editar.

## Regras gerais

- Teste de aceite antes do código, no molde dos testes vizinhos.
- Nenhum ticker, saldo, valor ou e-mail do titular em código, teste, log, commit ou PR. Testes usam `PETR4`, `VALE3`, `ITUB4`, `MXRF11`, `HGLG11` e e-mails `a@example.com`.
- A Onda 0 não muda comportamento: o padrão de cada chave é o valor de hoje. Cada onda 1 troca o padrão das chaves que são dela.
- As ondas 1 não mudam `Tests/contracts.runtime.json`, `Api/Security/access.csv` nem `ServiceCollectionExtensions.cs`. Rotas, registros e contrato entram todos na Onda 0.
- Nenhum segredo entra no catálogo. Nenhuma chave aceita texto livre que vá para log ou para um provedor sem validação de formato.
- Chave fora do catálogo é recusada na escrita e ignorada na leitura.

## Onda 0 · Fundação (sozinha)

### D0.1 Catálogo de chaves

`App/Settings/SettingsCatalog.cs`: lista fechada. Cada entrada tem `Key`, `Type` (`int`, `bool`, `decimal`, `text`, `choice`, `time`, `list`), `Default`, `Min`, `Max`, `Group`, `Audience` (`server` ou `client`) e, quando existe, a variável de ambiente de hoje (`Env`).

`Default` da tabela abaixo é o valor **depois** das ondas 1. A coluna "Onda 0" diz o padrão enquanto a onda dona não entra, quando é diferente.

**Grupo `tempos`** (segundos, `server`)

| Chave | Padrão | Onda 0 | Mín. | Máx. | Onda |
|---|---|---|---|---|---|
| `market.quote.openSeconds` | 300 | 120 | 60 | 900 | 1A |
| `market.quote.closedSeconds` | 1800 | | 300 | 86400 | 1A |
| `market.candles.intradaySeconds` | 300 | 120 | 60 | 900 | 1A |
| `market.candles.dailyOpenSeconds` | 1800 | 120 | 120 | 21600 | 1A |
| `market.sparklineSeconds` | 3600 | | 900 | 86400 | 1A |
| `market.yahoo.quoteSeconds` | 12 | | 5 | 300 | 1A |
| `market.yahoo.candlesSeconds` | 60 | | 12 | 900 | 1A |
| `market.profileSeconds` | 600 | | 300 | 86400 | 1A |
| `market.newsSeconds` | 1800 | | 300 | 21600 | 1D |
| `market.macroSeconds` | 900 | | 300 | 21600 | 1D |
| `market.eventsSeconds` | 21600 | | 3600 | 86400 | 1A |
| `market.screenerSeconds` | 900 | | 300 | 86400 | 1A |

Os demais prazos de `levantamento.md` seção 2 continuam constantes.

**Grupo `pregao`** (`client`)

| Chave | Tipo | Padrão | Limite |
|---|---|---|---|
| `session.b3.open` | time | `10:00` | America/Sao_Paulo |
| `session.b3.close` | time | `18:00` | depois de `open` |
| `session.b3.graceMinutes` | int | 20 | 0 a 60 |
| `session.b3.extraClosedDates` | list de datas | vazia | até 40 |
| `session.us.open` | time | `09:30` | America/New_York |
| `session.us.close` | time | `16:00` | depois de `open` |
| `session.us.closedDates` | list de datas | vazia | até 40 |

**Grupo `recarga`** (segundos, `client`; a API só guarda e entrega)

| Chave | Padrão | Mín. | Máx. |
|---|---|---|---|
| `refresh.b3Seconds` | 60 | 30 | 900 |
| `refresh.usSeconds` | 60 | 15 | 900 |
| `refresh.continuousSeconds` | 60 | 15 | 900 |
| `refresh.cardsSeconds` | 300 | 60 | 1800 |
| `refresh.closedSeconds` | 0 | 0, ou 300 a 3600 | |
| `refresh.chartMinSeconds` | 15 | 15 | 300 |
| `clientCache.newsSeconds` | 300 | 60 | 3600 |
| `clientCache.macroSeconds` | 900 | 60 | 21600 |
| `clientCache.profileSeconds` | 600 | 60 | 86400 |
| `clientCache.historySeconds` | 3600 | 300 | 86400 |
| `clientCache.eventsSeconds` | 3600 | 300 | 86400 |
| `clientCache.financialsSeconds` | 3600 | 300 | 86400 |

`refresh.closedSeconds = 0` quer dizer nenhuma recarga automática com o mercado fechado. `refresh.continuousSeconds` vale para câmbio e cripto. `refresh.cardsSeconds` vale para os cartões com minigráfico do Mercado.

**Grupo `brapi`** (`server`)

| Chave | Tipo | Padrão | Mín. | Máx. | Env |
|---|---|---|---|---|---|
| `brapi.dailyBudget` | int | 12000 | 30 | 20000 | `BRAPI_DAILY_BUDGET` |
| `brapi.quoteDailyBudget` | int | 6000 | 5 | 20000 | `BRAPI_QUOTE_DAILY_BUDGET` |
| `brapi.reconcileBudget` | int | 200 | 10 | 1000 | `BRAPI_RECONCILE_BUDGET` |
| `brapi.monthlyQuota` | int | 500000 | 1000 | 5000000 | `BRAPI_MONTHLY_QUOTA` |
| `brapi.batchSize` | int | 20 | 1 | 20 | `BRAPI_BATCH_SIZE` |
| `brapi.maxConcurrency` | int | 8 | 1 | 16 | `BRAPI_MAX_CONCURRENCY` |
| `market.b3Primary` | choice `brapi`, `yahoo` | `brapi` | | | `MARKET_B3_PRIMARY` |

Validação cruzada: `brapi.quoteDailyBudget` não passa de `brapi.dailyBudget`.

**Grupo `chaves`** (bool; `client` quando marcado)

| Chave | Padrão | Fonte de hoje | App |
|---|---|---|---|
| `flags.maintenance` | false | `maintenanceMode` do documento | sim |
| `flags.pauseImports` | false | `Portfolio:PauseImports` | sim |
| `flags.pauseTransactions` | false | `Portfolio:PauseTransactions` | sim |
| `flags.aiEnabled` | true | nova | sim |
| `flags.newsEnabled` | true | nova | sim |
| `flags.riskEnabled` | true | inverso de `CNT_DISABLE_RISK` | sim |
| `flags.fireEnabled` | true | inverso de `CNT_DISABLE_FIRE` | sim |
| `flags.fundamentalsEnabled` | true | `Fundamentals:Enabled` | sim |
| `flags.bdiEnabled` | valor de hoje | `Market:BdiEnabled` | não |
| `market.disabledAdapters` | list de `rates`, `focus`, `curve`, `treasury`, `flow`, `fundamentus`, `investidor10`; vazia | `DISABLED_MARKET_ADAPTERS` | não |

**Grupo `ia`** (`server`)

| Chave | Tipo | Padrão | Limite | Env |
|---|---|---|---|---|
| `ai.primaryModel` | text | `gemini-4-hydrogen` | `^gemini-[a-z0-9.\-]{1,56}$` | `GEMINI_PRIMARY_MODEL` |
| `ai.fallbackModel` | text | `gemini-3.5-flash-lite` | mesmo formato | `GEMINI_FALLBACK_MODEL` |
| `ai.pauseSeconds` | int | 300 | 60 a 3600 | |
| `ai.maxHeadlines` | int | 12 | 1 a 20 | |
| `ai.maxTickers` | int | 20 | 1 a 40 | |
| `ai.maxSheets` | int | 8 | 1 a 12 | |
| `ai.maxColumns` | int | 40 | 5 a 80 | |

**Grupo `listas`**

| Chave | Público | Padrão | Limite |
|---|---|---|---|
| `lists.defaultStrip` | client | `^BVSP`, `^GSPC`, `USDBRL=X`, `IFIX.SA`, `BTC-USD` | 1 a 8 símbolos |
| `lists.highlights` | client | os 4 de "Destaques" em `brazil_reference.dart` do app | 1 a 10 |
| `lists.discovery` | server | os 17 de `MarketProxyService.cs:41` | 1 a 40 |
| `lists.newsQueries` | server | as duas de RSS de `NewsAndLogoService.cs:207-209` | 1 a 6, até 80 caracteres cada |

Símbolo: `^[A-Z0-9^=.\-]{1,16}$`. Consulta de notícia: letras, números, espaço e `-`; vai sempre codificada na URL.

**Grupo `limites`** (`server`, salvo indicação)

| Chave | Padrão | Mín. | Máx. |
|---|---|---|---|
| `limits.rate.globalPerMinute` | 2400 | 240 | 6000 |
| `limits.rate.apiPerMinute` | 240 | 60 | 1200 |
| `limits.rate.aiPerMinute` | 30 | 1 | 120 |
| `limits.priceAlerts` (`client`) | 100 | 10 | 200 |

O limite de `oauth` e os tamanhos de corpo continuam fixos.

**Grupo `financeiros`** (`client`)

| Chave | Padrão | Mín. | Máx. |
|---|---|---|---|
| `finance.cdiFallbackPct` | 12.15 | 0 | 40 |
| `finance.ipcaFallbackPct` | 4.50 | 0 | 40 |
| `finance.fire.monthlyIncome` | 8000 | 500 | 40000 |
| `finance.fire.withdrawalPct` | 4 | 3 | 7 |
| `finance.fire.contribution` | 3000 | 0 | 30000 |
| `finance.fire.realReturnPct` | 6.5 | 0 | 13 |
| `finance.valuation.grahamFactor` | 22.5 | 10 | 40 |
| `finance.valuation.desiredDyPct` | 6 | 1 | 20 |

Os padrões de FIRE e valuation são só os valores iniciais das telas do app. Não mudam o que o usuário já gravou.

Conferido no código na Onda 0:

- `Portfolio:Maintenance` não é liga/desliga: escolhe o que a rotina de limpeza faz (`diagnose`, `recover`, `purge`). Fica só no deploy, e a 1C não a troca por `flags.maintenance`.
- `MARKET_B3_PRIMARY` sem valor não equivale a `brapi`: `MarketSourcePolicy` decide por tipo de dado, e proventos, desdobramentos e fechamento mensal não começam pela BRAPI. A 1C só passa o valor a `MarketSourcePolicy` quando `Find("market.b3Primary").Origin` não é `Default`.
- `DISABLED_MARKET_ADAPTERS` também aceita `treasury` e `flow`. Entraram na lista para o deploy de hoje continuar valendo. Em 31/12/2026 entraram os nomes das raspagens de fundamentos (`brapi-fundamentos`, Onda 6); ficaram `fundamentus` e `investidor10`. Desde 01/01/2027, um nome desconhecido gravado na plataforma é ignorado com aviso, em vez de recusar a lista inteira.
- `market.candles.dailyOpenSeconds` tinha mínimo de 300, acima do padrão de 120 da Onda 0. A 1A baixou o mínimo para 120: a tela consegue voltar ao ritmo antigo.
- `brapi.dailyBudget`, `brapi.quoteDailyBudget` e `brapi.reconcileBudget` ilegíveis no ambiente valem 30, 5 e 10, como hoje.
- A validação cruzada olha o resultado da alteração. Com a cota de cotações em 6.000, baixar o teto do dia para 4.000 exige baixar as duas no mesmo `PUT`. O horário de fechamento depois do de abertura também é `cross_check`.

### D0.2 Guarda e leitura

- Documento `system/config`: `schemaVersion` (`"2"`), `revision` (int, começa em 0), `values` (mapa chave → valor, só as chaves alteradas), `updatedBy` (e-mail do administrador), `updatedAt` e `stamps` (mapa chave → `updatedBy` e `updatedAt`, de onde sai o autor de cada chave em D0.3). `maintenanceMode` do documento antigo é lido como `flags.maintenance` quando `values` não tem a chave. A primeira gravação passa o valor para `values` e apaga o campo antigo.
- Histórico em `system/config/revisions/{revision}`: `changes` (chave, valor anterior, valor novo), `updatedBy`, `updatedAt`. Ficam as 200 mais recentes.
- `ISettings` (`App/Abstractions`), implementação única em Infra, registrada como singleton. Leitura tipada: `Int(key)`, `Bool(key)`, `Seconds(key)`, `Text(key)`, `List(key)`.
- Precedência por chave: valor da plataforma, depois variável de ambiente (quando a chave tem `Env`), depois padrão do código. Valor fora de mínimo e máximo, em qualquer origem, cai para o padrão e é registrado em log uma vez.
- A foto fica em memória e é relida a cada 60 s, com uma leitura só em voo. Falha de leitura mantém a foto anterior. Sem foto na partida, vale ambiente e padrão.
- Não há temporizador. O host confere o prazo antes de cada rota com autorização e espera a leitura por até 1 s; o uso de uma chave também dispara a releitura. Rotas públicas, inclusive a sonda, não leem o banco. Custo: 1 documento por minuto por instância com tráfego.
- `CONFIG_SOURCE=env` ignora a plataforma: a API usa só ambiente e padrão, e `PUT` responde `409` com o motivo. Entra em `KEYS` de `tools/deploy/cloud_run.py` e em `PUBLIC_SETTINGS` de `tools/deploy/render_worker.py`.
- `tools/firestore/api.rules` e `named.rules`: `system/**` negado a clientes, com caso em `rules.test.cjs`.

### D0.3 Rotas

Todas em `access.csv`. As de admin com `AdminInvestor,admin:write,current`.

| Rota | Quem | Resposta |
|---|---|---|
| `GET /api/v1/config` | `AllowlistedInvestor` | `revision`, `values` (só chaves `client`), `sessions` (D1A.5) e `serverTime`. `Cache-Control: private, max-age=60`; `ETag` com a revisão e o minuto das sessões; `304` |
| `GET /api/v1/admin/config` | admin | `revision`, `source` (`platform` ou `env`), e por chave: `key`, `group`, `type`, `value`, `default`, `min`, `max`, `origin` (`platform`, `env`, `default`), `audience`, `updatedBy`, `updatedAt`. `no-store` |
| `PUT /api/v1/admin/config` | admin | Corpo `{ baseRevision, changes: { chave: valor ou null } }`. `null` volta ao padrão. Tudo ou nada. `200` com a nova foto; `409` se `baseRevision` não é a atual; `422` com `errors[{ key, code, min, max }]` |
| `GET /api/v1/admin/config/history?limit=` | admin | Revisões, mais recente primeiro. `limit` 1 a 100, padrão 20 |
| `GET /api/v1/admin/usage/brapi?days=` | admin | D1B.2. `days` 1 a 90, padrão 30 |
| `GET /api/v1/admin/usage/ai?days=` | admin | D1D.2 |
| `GET /api/v1/admin/access` | admin | D1E.1 |
| `PUT /api/v1/admin/access` | admin | D1E.1 |

Forma final, nos pontos que a tabela não fixa: `sessions` vem nulo até a 1A. A lista de `GET /admin/config` se chama `settings` e cada item traz também `choices`. A `ETag` é o resumo de `revision`, `values` e `sessions`, sem `serverTime`, para mudar também com um deploy. `409` traz `code` (`revision_conflict`, `config_from_deploy`, `access_from_deploy`), `error` e `revision`. Classe de uso sem contagem vem nula, nunca zero. O CORS passa a aceitar `If-None-Match` e a expor `ETag`.

As leituras que a 1C troca e que moravam no registro (`MarketSourcePolicy`, `B3InvestorFlow` e os números do limitador) estão em `Api/Configuration/RuntimeSwitches.cs`, para `ServiceCollectionExtensions.cs` não mudar de novo.

Na Onda 0 as quatro últimas já respondem com a forma final: uso com os dias que existirem (só hoje, para a BRAPI; vazio, para a IA) e acesso só com as listas do deploy, com `PUT` devolvendo `409` até a 1E.

Códigos de erro de `422`: `unknown_key`, `wrong_type`, `below_min`, `above_max`, `bad_format`, `too_many`, `cross_check`.

Captura do contrato em `Tests/contracts.runtime.json` nesta onda. `openapi.yaml` e `firestore-contract.json` ficam na mudança do app.

## Onda 1 · Cinco trilhas em paralelo (depois da Onda 0)

Nenhuma trilha toca arquivo de outra. O que for de dois donos entra na Onda 0.

### Onda 1A · Cotações, velas e pregão

Dono: `MarketProxyService.BrapiPrices.cs`, `Quotes.cs`, `App/UseCases/Market/QueryMarketQuotes.cs`, `AssetProfile.cs`, `Profile.cs`, `CorporateEvents.cs` (só os prazos), `BrapiScreenerReader.cs` (só o prazo) e o arquivo novo `Infra/Market/MarketSessions.cs`.

- **D1A.1 Guarda por ticker.** A cotação da BRAPI é guardada por ticker. Um pedido separa os tickers vencidos e manda só esses, em lotes de `brapi.batchSize`.
- **D1A.2 Janela alinhada.** Com o pregão aberto, a cotação vence no fim da janela corrente: o próximo múltiplo de `market.quote.openSeconds` no relógio de Brasília, mais 20 s. Todas as cotações lidas na mesma janela vencem juntas, e a carteira inteira volta a caber em lotes cheios. Fechado, vence em `market.quote.closedSeconds` ou na abertura, o que vier antes.
- **D1A.3 Pedido em voo compartilhado.** Dois pedidos simultâneos pelo mesmo ticker esperam a mesma requisição. Vale para cotação, sparkline e velas. O perfil deixa de repetir a cotação que as velas já pediram.
- **D1A.4 `/quotes` sem fatia de 35.** `QueryMarketQuotes` entrega a lista inteira (até 105, sem repetidos) e o lote é só o da BRAPI. Em cotações, 60 tickers num pedido só passam de 4 requisições (35 + 25, cada fatia em dois lotes) para 3. O ganho maior vem do app, que hoje manda lotes de 25 e passa a mandar a lista inteira: 50 tickers passam de 4 para 3, e a janela de D1A.2 faz o resto.
- **D1A.5 Estado dos mercados.** `MarketSessions` responde, para `b3`, `us`, `fx` e `crypto`: `open` e `nextChangeAt`.
  - `b3`: dia de pregão e hora entre `session.b3.open` e `session.b3.close` mais `session.b3.graceMinutes`, em America/Sao_Paulo. Dia de pregão: calendário de `brapi-fonte-principal` D2.4 quando existir; senão `FixedIncomeYieldEngine.IsBusinessDay`. Nos dois casos, menos `session.b3.extraClosedDates`.
  - `us`: segunda a sexta entre `session.us.open` e `session.us.close`, em America/New_York com horário de verão, menos `session.us.closedDates`.
  - `fx`: de segunda 00:00 a sexta 23:59 em UTC.
  - `crypto`: sempre aberto.
  - Mercado de um símbolo: `crypto` se termina em `-USD`; `fx` se contém `=X` ou termina em `=F`; `b3` se termina em `.SA`, é `^BVSP` ou índice de código B3, ou casa com `^[A-Z]{4}\d{1,2}$`; senão `us`.
  - A guarda de cotação e velas da B3 passa a usar `MarketSessions` no lugar de `MarketProxyService.BrapiPrices.cs:38-43`. `Clock.Session` das respostas sai daqui.
  - `GET /api/v1/config` devolve `sessions: { b3: { open, nextChangeAt }, ... }`.
- **D1A.6 Velas.** Intraday: `market.candles.intradaySeconds`, com a mesma janela de D1A.2. Diário e semanal: com o pregão aberto, `market.candles.dailyOpenSeconds`; fechado, até a próxima abertura. A última barra continua vindo da cotação guardada, sem requisição a mais.
- **D1A.7 Prazos pela configuração.** Sparkline, Yahoo, perfil, eventos e buscador leem as chaves de `tempos`.
- Padrões que mudam nesta onda: `market.quote.openSeconds` 300, `market.candles.intradaySeconds` 300, `market.candles.dailyOpenSeconds` 1800.

Testes: 45 tickers frios fazem 3 chamadas de cotação; segundo pedido na mesma janela faz 0; após o fim da janela, 3; dois pedidos simultâneos fazem 3 no total; 25 tickers com 5 vencidos fazem 1; feriado em `extraClosedDates` deixa `b3.open = false`; `PETR4` às 18h10 de dia útil está aberto e às 18h30 fechado; `^BVSP` é `b3`; `AAPL` segue o horário de Nova York em julho e em dezembro; velas `5y/1d` pedidas duas vezes com o pregão fechado fazem 1 chamada; mudar `market.quote.openSeconds` para 120 volta ao comportamento anterior sem reinício.

Conferido no código na Onda 1A:

- O calendário de D2.4 já existe (`BrapiTradingCalendar`) e é a fonte de feriado da B3. Até a primeira leitura, ou se ela falhar, vale `TradingSessions.Fallback`: `IsBusinessDay` menos 24/12 e 31/12, quando os bancos abrem e a bolsa não. A leitura não conta na cota e nunca faz a resposta esperar. Abertura tardia, como a da Quarta-feira de Cinzas, também vem do calendário.
- `Clock.Session` sai de `MarketSessions` nas respostas da BRAPI. As do Yahoo continuam com a sessão que ele informa, que já conhece os feriados de cada bolsa.
- Requisição que falhou é repetida depois de 120 s, como antes, e não no fim da janela. Resposta sem o ticker segue a janela.
- A barra do dia e o preço das velas diárias vêm da cotação guardada mais recente, sem pedir outra. Sem nenhuma tela pedindo `/quotes` do ticker, o preço do gráfico diário pode ficar até `market.candles.dailyOpenSeconds` atrás, com a hora dele em `Clock`.
- As velas intraday do Yahoo usam `market.yahoo.quoteSeconds` (12 s, como antes); as demais, `market.yahoo.candlesSeconds`.
- Fora da lista de donos, a 1A tocou `MarketProxyService.cs` (construtor, combinado com a 1D), `BrapiModels.cs` (preço de abertura da cotação) e criou `Infra/Settings/DefaultSettings.cs`, igual ao da 1D.

### Onda 1B · Orçamento e consumo

Dono: `Infra/Market/Brapi/BrapiBudget.cs`, `BrapiBatcher.cs`, a parte de uso de `FirestoreSharedMarketRepository.cs` e o caso de uso de `GET /admin/usage/brapi`.

- **D1B.1** `BrapiBudget` e `BrapiBatcher` leem o grupo `brapi` de `ISettings` a cada uso. Cota mensal e concorrência deixam de ser lidas no construtor: mudar a concorrência troca o semáforo sem perder as requisições em voo. Um valor ilegível continua caindo para o piso do plano gratuito (30, 5, 10).
- **D1B.2 Histórico.** Na virada do dia UTC, o contador deixa de ser apagado: fica em `market/shared/usage/brapi/days/{yyyy-MM-dd}` com `sent` e `refused` por classe (`quote`, `history`, `events`, `profile`, `detail`), `total`, `budget` do dia, `pausedMinutes`, `monthRemaining` e `monthLimit` do fim do dia. Ficam 90 dias; a virada apaga os mais velhos, no máximo 10 por vez.
- `GET /api/v1/admin/usage/brapi`: `days[]` em ordem de data, `today`, `monthRemaining`, `monthLimit`, `monthReset`. As datas são UTC e a resposta diz isso em `timezone`.

Testes: a virada preserva o dia anterior; o 91º dia some; `brapi.dailyBudget` alterado vale na requisição seguinte; `brapi.quoteDailyBudget` acima do diário é recusado no `PUT` com `cross_check`.

Conferido no código na 1B:

- `BrapiBatcher` é estático e não recebe `ISettings`: `BrapiClient` passa `brapi.batchSize` a cada lote. `BrapiBatcher.Size` (20) é só o máximo da fonte.
- Trocar a concorrência ajusta o semáforo no lugar, sem criar outro: com um novo, os pedidos do antigo e do novo somariam mais que o limite. Quem está em voo mantém a vaga.
- A recusa por teto vale para os tetos em que foi dada, e o banco é consultado de novo a cada 10 minutos, não mais só no dia seguinte. Um teto alterado vale na requisição seguinte.
- `refused` conta a requisição pronta para sair que o orçamento segurou (teto, corte do mês, pausa ou contador fora do ar). Caminhos que olham `Closed` antes de montar o pedido não entram na conta.
- As recusas seguintes à primeira ficam na memória e vão com a próxima gravação. Uma instância encerrada antes disso perde as dela, e recusas de um dia que outra instância já virou são descartadas.
- `pausedMinutes` é a união das pausas das instâncias, sem somar as que se sobrepõem. A pausa é gravada no ato do `429`.
- A virada acontece na primeira gravação do dia novo, na mesma transação. Antes dela, a rota já mostra o dia encerrado a partir do contador. Dia sem requisição não tem documento.
- O dia da publicação, começado pela versão anterior, fica com `sent`, `refused` e `pausedMinutes` nulos.
- `BRAPI_DAILY_BUDGET=0` no ambiente deixou de desligar a fonte: zero está abaixo do mínimo e vale o padrão (D0.2).

### Onda 1C · Chaves e limites

Dono: os pontos que leem `Portfolio:Maintenance`, `Portfolio:PauseImports`, `Portfolio:PauseTransactions`, `CNT_DISABLE_RISK`, `CNT_DISABLE_FIRE`, `Fundamentals:Enabled`, `Market:BdiEnabled`, `DISABLED_MARKET_ADAPTERS`, `MARKET_B3_PRIMARY` (`MarketSourcePolicy.cs`) e a fábrica do limitador.

- Cada leitura passa a `ISettings`. A resposta de cada rota com a chave desligada continua a de hoje.
- `flags.newsEnabled = false`: `/news` devolve a lista vazia com o motivo. `flags.aiEnabled = false`: as rotas de IA respondem como hoje sem chave configurada, e `GET /ai/status` informa desligada pelo administrador.
- Limitador: as partições leem `limits.rate.*` ao abrir cada janela de um minuto. A fábrica é registrada na Onda 0; esta onda só troca a origem do número.

Conferido no código na Onda 1C:

- Notícias desligadas: `coverage.status` é `disabled` e `coverage.reason` é `disabled_by_admin`. O app trata `unavailable` como fonte fora do ar e oferece tentar de novo.
- IA desligada: as três rotas de análise respondem `503` com `error`, e `GET /ai/status` mantém os campos de hoje com `configured` falso e `reason` `disabled_by_admin`. O bloco de IA de `GET /admin/system/status` continua dizendo só se há chave.
- `flags.maintenance` é um aviso entregue ao app. Nenhuma rota da API fecha por ela.
- O limitador roda antes da autorização e também na sonda, que não lê o banco. Por isso ele usa `ISettings.Known`, a foto em memória sem releitura. Uma mudança feita em outra instância vale a partir do primeiro pedido depois da releitura.
- Mudar o limite abre uma contagem nova no mesmo minuto.
- O resultado de Tesouro com a fonte desligada tem guarda própria, para a volta não esperar o prazo.

Testes: ligar `flags.pauseImports` recusa a importação seguinte sem reinício; desligar volta; `limits.rate.aiPerMinute = 1` devolve `429` na segunda chamada do minuto.

### Onda 1D · IA, listas e conteúdo

Dono: `Infra/Ai/GeminiAiService.cs`, `NewsAndLogoService.cs`, `BrapiNewsReader.cs`, `DadosDeMercadoService.Macro.cs` (só o prazo), `MarketProxyService.cs` (só a lista de descoberta).

- **D1D.1** Modelos, pausa e limites de entrada lidos de `ISettings`. O nome do modelo é validado pelo formato do catálogo antes de entrar na URL.
- **D1D.2 Uso da IA.** `market/shared/usage/ai/days/{yyyy-MM-dd}`: por rota (`analyze-asset`, `market-briefing`, `analyze-import`) e por modelo, `calls`, `fallbacks`, `failures`, `promptTokens` e `outputTokens` (de `usageMetadata`, quando vier). 90 dias. Nenhum texto de entrada ou saída é guardado.
- **D1D.3** `lists.discovery` e `lists.newsQueries` no lugar das listas fixas. Prazos de notícias e macro pela configuração.

Conferido no código na 1D:

- A pausa é do modelo que falhou. Trocar `ai.primaryModel` durante a pausa vale na chamada seguinte.
- `calls` conta cada requisição enviada ao modelo, com as repetidas. `failures` conta as que não deram resposta aproveitável, inclusive a recusada pela conferência dos campos. `fallbacks` conta, no modelo de reserva, as análises que foram a ele. `outputTokens` soma os tokens de raciocínio (`thoughtsTokenCount`). Sem `usageMetadata`, os tokens vêm nulos.
- O dia é UTC. Cada análise faz 1 gravação com soma no servidor, sem leitura, esperada por até 2 s; falha na contagem não muda a análise. No primeiro uso do dia em cada instância, uma consulta de até 10 documentos corta os dias além de 90.
- `IAiUsageReader` ganhou `RecordAsync`, para o registro em `ServiceCollectionExtensions.cs` não mudar. `GET /admin/usage/ai` responde `503` sem Firestore, em vez de uma lista vazia.
- `market.newsSeconds` vale para as notícias da BRAPI. RSS e Yahoo continuam em 5 min e a nova tentativa após falha também, como em `levantamento.md` seção 2. `market.macroSeconds` vale para a leitura montada; a curva (6 h) e o SGS (30 min) continuam fixos.
- `lists.discovery`: um símbolo sem ficha no código aparece com o próprio código no nome, e um ETF dos EUA sem ficha cai em "Stocks EUA". Índice (`^`) e câmbio (`=`) são aceitos na escrita e ficam fora da descoberta.

Testes: trocar `ai.primaryModel` muda a URL da chamada seguinte; nome fora do formato é recusado no `PUT`; chamada com reserva conta 1 em `fallbacks`; `lists.newsQueries` com um item faz 1 consulta.

### Onda 1E · Acesso e financeiros

Dono: `OAuthPkceService.cs`, `SystemAndAuthEndpoints.cs`, `FixedIncomeYieldEngine.cs`.

- **D1E.1 Acesso.** Documento `system/access`: `allowed[]`, `admins[]` (e-mails em minúsculas, até 50 cada), `revision`, `updatedBy`, `updatedAt`. Lido com a mesma foto de 60 s.
  - Liberado: quem está em `ALLOWED_EMAILS` ou em `allowed`. Administrador: quem está em `ADMIN_EMAILS`, ou em `admins` e também liberado.
  - As listas do deploy nunca são removidas pela tela e aparecem como `origin: deploy`.
  - `PUT` recusa (`422`) tirar o próprio e-mail de `admins` ou de `allowed`, e e-mail fora de formato.
  - Quem sai perde o acesso em até 60 s mais a validade do token em curso (1 h). A resposta do `PUT` diz isso.
- **D1E.2 Reserva de CDI e IPCA.** `FixedIncomeYieldEngine.cs:34-35` passa a ler `finance.cdiFallbackPct` e `finance.ipcaFallbackPct`. Antes de trocar, listar em `validacao.md` os caminhos que usam a reserva e em que condição (fonte fora do ar, ativo sem referência gravada).

Testes: e-mail em `allowed` entra sem nova revisão; removido, `/auth/me` devolve `403` após a releitura; administrador do deploy não pode ser rebaixado; tirar a si mesmo é recusado.

Forma final, conferida no código na 1E:

- As listas não passam por `ISettings`: são outro documento, com foto própria de 60 s em `AccessDirectory`, renovada na autorização de cada rota e na troca do código OAuth. Custo: mais 1 documento por minuto por instância com tráfego.
- `PUT` recebe `{ baseRevision, allowed, admins }`, as duas listas inteiras. E-mail do deploy pode vir e não é copiado. Por isso o administrador do deploy pode omitir o próprio e-mail: ele não perde nada.
- `errors[].key` é `allowed` ou `admins`. Códigos: `bad_format`, `too_many` (50 por lista), `self_removal` (novo) e `cross_check`, para administrador que não está liberado.
- `409`: `revision_conflict`, ou `access_from_deploy` com `CONFIG_SOURCE=env`, que também faz a API ignorar `system/access`.
- `403` com `ACCESS_REVOKED` quando quem pede já saiu das listas gravadas e a foto da instância ainda não sabia.
- A lista é conferida a cada pedido. Com o Firestore respondendo, a saída vale em até 60 s mesmo com o token em curso. `tokenLifetimeSeconds` fica na resposta como prazo máximo prometido.
- `named.rules` usa a lista do deploy (`render.cjs`, `ALLOWED_EMAILS`). Quem era liberado só pela plataforma usava a API e não acessava direto o banco nomeado. A 1F fecha essa lacuna.
- D1E.2: o motor fica no Domain e não lê configuração. As duas chaves entram por quem monta o contexto. Os dois usos que continuam na constante estão em `validacao.md`.

### Onda 1F · Acesso direto ao banco do app

Dono: `tools/firestore/named.rules`, `AccessDirectory.cs`, `FirestoreAccessCopy.cs`.

- **D1F.1 Cópia.** `system/access` fica no banco `(default)` de `comprei-no-topo-api`. O app lê o banco nomeado de `manifest-camera-vlhpf`, e uma regra só consulta documentos do próprio banco. A API grava no banco nomeado uma cópia em `system/access`, só com `revision` e `allowed`. Administradores e autor não vão para lá. O documento original, as rotas e o contrato não mudam.
- **D1F.2 Regra.** Entra quem tem e-mail verificado na lista do deploy ou em `allowed` da cópia. A lista do deploy vem primeiro: só quem está fora dela custa 1 leitura por pedido, inclusive quem acaba negado. Documento ou campo ausente, ou em outra forma, não libera ninguém. `system/**` continua sem leitura nem gravação por clientes.
- **D1F.3 Ordem das gravações.** São dois projetos, sem transação comum. Quem sai é tirado da cópia antes; se a cópia não responde, o `PUT` devolve `503` e a lista não muda. Quem entra é gravado antes na lista; se a cópia falha, o `PUT` vale e a cópia é refeita na leitura seguinte da lista, em até 60 s com tráfego. A cópia recusa revisão mais antiga que a dela.
- **D1F.4 Primeira cópia.** Cada instância confere a cópia uma vez por revisão, ao ler a lista. Uma lista que já existia chega lá sem passo manual. Custo: 1 leitura por revisão e por instância, mais 1 gravação quando há diferença.
- Só a API ligada ao banco padrão de produção tem cópia. Outra base não escreve no banco do app.
- Se a lista falhar depois de a cópia perder o e-mail, a pessoa continua na lista e fica sem o acesso direto até a próxima gravação. O erro nunca é para o lado de liberar.
- As regras não são publicadas pelo deploy: seguem o passo manual de `docs/arquitetura/seguranca.md`, seção 3.

## Onda 2 · Fecho (sozinha)

- `README.md` e `docs/arquitetura/rotinas.md`: a tabela de variáveis ganha a coluna "editável na plataforma".
- `brapi-fonte-principal/design.md` 1A: nota de que os 120 s viraram `market.quote.openSeconds`.
- Medição em produção por 5 pregões, em `validacao.md`: requisições por classe por dia, de `GET /admin/usage/brapi`, antes e depois. Sem valores do titular.

## Retorno

- `CONFIG_SOURCE=env` no Cloud Run devolve tudo ao deploy, sem código novo. O acesso direto ao banco do app não passa pela API: para tirá-lo também, apagar depois `system/access` do banco nomeado, ou publicar as regras anteriores. Sem `CONFIG_SOURCE=env`, a API refaz a cópia.
- `market.quote.openSeconds = 120` e `market.candles.*` nos valores antigos devolvem o ritmo anterior pela tela.
- `MARKET_B3_PRIMARY=yahoo` continua valendo quando a plataforma não tem valor para `market.b3Primary`.

## Validação

Aceite comum: `node tools/architecture/check.cjs`, `dotnet format CompreiNoTopo.sln --verify-no-changes --no-restore`, `dotnet build CompreiNoTopo.sln -c Release --no-restore` sem avisos, `dotnet test CompreiNoTopo.sln -c Release --no-build --filter 'Category!=Integration'` 100% verde, `python3 -m unittest discover -s tools/deploy -v`, `node tools/firestore/rules.test.cjs` e `openspec validate --all --strict`.
