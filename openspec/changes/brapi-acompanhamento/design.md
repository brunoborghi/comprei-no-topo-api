# Design: Acompanhamento pela BRAPI (API)

Ler antes `openspec/changes/brapi-fonte-principal/estudo.md`, `referencia-brapi.md` e `sondagem.md`. Prefixos de caminho como em `brapi-fonte-principal/design.md`.

## Regras gerais

- As de `brapi-fonte-principal/design.md` e as de unidade de `brapi-fundamentos/design.md`.
- Push e aviso só levam dado público de mercado: código do ativo, preço, variação, valor por cota do provento. Nunca saldo, quantidade, resultado ou nome do titular.
- As ondas 1 a 4 só mexem nos arquivos de que são donas. Cliente BRAPI, DTOs, `access.csv`, contrato, registro e workflows novos são da Onda 0.

## Onda 0 · Contrato e rotas vazias (sozinha, depois de `brapi-fundamentos` Onda 0)

- Métodos e modelos do cliente BRAPI para: `news`, `news/market`, `stocks/earnings-calendar`, `stocks/insider-transactions`, `stocks/shareholders`, `options/expirations`, `options/analytics`, `options/iv-rank`, `futures/term-structure`.
- DTOs em `App/DTOs/FollowUpReadingsDtos.cs`.
- Rotas em `Api/Endpoints/Market/OwnershipEndpoints.cs` e `OptionsEndpoints.cs`, e `Api/Endpoints/AlertsAdminEndpoints.cs`, com classes leitoras vazias já registradas: `BrapiNewsReader`, `BrapiOwnershipReader`, `BrapiOptionsReader` (em `Infra/Market/Brapi/`), `AlertsWorker` (em `Infra/Jobs/`), `PushSender` (em `Infra/Notifications/`).
- `.github/workflows/evaluate-alerts.yml`, criado desligado (`workflow_dispatch` apenas).
- Contrato HTTP capturado e `openapi.yaml` no app. As coleções novas do Firestore entram em `firestore-contract.json` pelo app.

### Formas

`GET /api/v1/market/news`, com `feedVersion=3`. Cada item mantém os campos atuais e ganha:

```
eventType            // earnings, dividends, guidance, mna, financing, buyback, rating, analyst,
                     // management, legal_regulatory, operations, market_move, macro, other
sentiment { label, score }     // positive, negative, neutral, mixed
importance           // 1 a 5
summary, keyPoints[]
sources[] { name, url, publishedAt }
generated            // true quando título e resumo foram escritos por IA
```

Parâmetros novos: `minImportance` (1 a 5), `eventTypes`. `source` ganha `brapi`. `feedVersion=2` continua respondendo como hoje.

`GET /api/v1/market/calendar`: itens de resultado ganham `status` (`scheduled`, `published`, `overdue`), `fiscalPeriod` e `callDate`; `confirmation` passa a ter `confirmed` e `estimated` vindos da fonte. Categoria nova `Subscrições`, com `tradingStart`, `tradingEnd`, `priceUnit`.

`GET /api/v1/market/ownership/{ticker}`:

```
ticker, companyName, source, fetchedAt, reasons[]
insiders { latestReportDate,
           months[] { month, roleGroup, direction, quantity, volumeBrl } }   // 24 meses
shareholders { referenceDate, freeFloatPct,
               holders[] { name, kind, isController, totalPct, commonPct, preferredPct },   // até 15
               holderCounts { individuals, companies, institutions } }
```

`GET /api/v1/market/options/{ticker}`:

```
ticker, referenceDate, underlyingPrice, source, fetchedAt, reasons[]
expirations[]
ivRank { date, ivPct, ivRank, ivPercentile, windowDays }
```

`GET /api/v1/market/options/{ticker}/chain?expiration=YYYY-MM-DD&side=call|put`:

```
ticker, expiration, referenceDate, underlyingPrice
series[] { symbol, side, style, strike, close, bid, ask, trades, volume, openInterest,
           impliedVolatilityPct, delta, gamma, theta, vega }
```

`GET /api/v1/market/macro`: `yieldCurves[]` com `provenance` = `b3_di1` e `referenceDate`.

`POST /api/v1/admin/alerts/evaluate`: papel `admin` ou o token de automação; devolve `evaluated`, `fired`, `pushed`, `failed`.

### Firestore

| Caminho | Quem escreve | Campos |
|---|---|---|
| `users/{uid}/priceAlerts/{id}` (existe) | app; o servidor escreve só `active`, `lastFiredAt` e `firedValue` | campos atuais (`ticker`, `ruleType`, `targetValue`, `note`, `active`); `ruleType` mantém `below_price`, `above_price`, `below_bazin`, `below_graham` e os demais valores de `AlertRuleType`, e ganha `day_up_pct`, `day_down_pct` e `dividend_announced`; campos novos `lastFiredAt` e `firedValue` |
| `users/{uid}/notices/{id}` (novo) | servidor cria; app marca `readAt` | `kind`, `ticker`, `title`, `body`, `price`, `tradedAt`, `alertId`, `createdAt`, `readAt` |
| `users/{uid}/devices/{id}` (novo) | app | `token`, `platform` (`android`, `ios`, `web`), `updatedAt` |

Os valores de `AlertRuleType` vêm de `openspec/contracts/firestore-contract.json` do app, que é a fonte. As regras em `tools/firestore/named.rules` passam a permitir ao titular: ler os próprios `notices` e alterar só `readAt`; criar, alterar e apagar os próprios `devices`; gravar os três valores novos de `ruleType`. O titular não cria `notices` nem altera `lastFiredAt` e `firedValue`. Com casos em `tools/firestore/rules.test.cjs`.

## Onda 1 · Notícias

Dono: `Infra/Market/Brapi/BrapiNewsReader.cs` e a parte de notícias de `Infra/Market/NewsAndLogoService.cs`.

- Com `tickers`: `/api/v2/news?tickers=` em lotes de 20, `limit=50`, `includeArticle=false`. Sem `tickers`: `/api/v2/news/market`. Guardado 30 min por lote.
- Ordem: BRAPI; depois o feed atual (Google e Yahoo) para completar. Item do feed atual cujo endereço já está em `sources[].url` de um item da BRAPI é descartado.
- `Title` = `title`; `publisher` = nome da primeira fonte; `canonicalUrl` = endereço da primeira fonte; `relatedTickers` = `assets[].ticker`; `category` deriva de `eventType`.
- `article` nunca é pedido nem guardado.
- BRAPI indisponível, em pausa ou com cota de detalhe cortada: a resposta é o feed atual, com `coverage.status` dizendo que a fonte principal faltou.

Testes: item da BRAPI com duas fontes e o mesmo endereço no RSS vira um item; `minImportance=4` filtra; sem BRAPI o feed atual responde e a cobertura informa; `feedVersion=2` não muda.

## Onda 2 · Agenda, administradores e acionistas

Dono: `Infra/Market/MarketCalendarService.cs` (só resultados e subscrições), `Infra/Market/Brapi/BrapiOwnershipReader.cs`.

- Resultados: `/stocks/earnings-calendar?symbols=` para os tickers do pedido, janela do pedido, guardado 6 h. O Yahoo `calendarEvents` vira reserva para o ticker que a BRAPI não trouxer.
- Item com `dateChanges` recentes mantém a data nova; a anterior vai em `title` como "antes: dd/mm".
- Subscrições: de `sources.brapiSubscriptions`, gravado por `brapi-fonte-principal` 1B.
- Administradores: `/stocks/insider-transactions`, 24 meses, somado por mês, grupo de cargo e sentido (`credit` = compra, `debit` = venda). Os números chegam como texto e são convertidos.
- Acionistas: `/stocks/shareholders`, 15 maiores por participação total.
- Guardado 7 dias em `market/shared/ownership/{ticker}`. Só ações da B3; outras classes: `404` com `not_applicable`.

Testes: data estimada e confirmada; ticker sem resposta da BRAPI cai no Yahoo; soma mensal por grupo; texto numérico inválido vira ausente, não zero.

## Onda 3 · Alertas no servidor

Dono: `Infra/Jobs/AlertsWorker.cs`, `Infra/Notifications/PushSender.cs`, `.github/workflows/evaluate-alerts.yml`.

- Agenda: `*/5 13-21 * * 1-5` (UTC), mais uma execução às `23:30` para proventos. Em dia sem pregão pelo calendário de `brapi-fonte-principal` D2.4, o job sai sem avaliar preço.
- Leitura dos alertas ativos por consulta de grupo de coleção, com trava de job (`JobReservations`). Os tickers entram nos lotes de cotação já existentes (classe `quote`); nenhuma chamada extra por alerta.
- Regras:

| Regra | Dispara quando | Depois |
|---|---|---|
| `above_price`, `below_price` | preço operacional cruza `targetValue` | `active = false`, até o titular reativar |
| `day_up_pct`, `day_down_pct` | variação do dia passa de `targetValue` | uma vez por pregão; continua ativo |
| `below_bazin`, `below_graham` e demais regras de valor | preço operacional abaixo do preço-teto guardado em `targetValue` | `active = false` |
| `dividend_announced` | evento novo do ticker com anúncio posterior a `lastFiredAt` ou à criação | um aviso por evento; continua ativo |

- Só cotação `Operational = true` dispara regra de preço.
- Cada disparo grava `notices/{id}` e atualiza o alerta na mesma transação, com identificador determinístico (`{alertId}_{data ou evento}`), para não repetir.
- Push por FCM para os `devices` do titular. Token recusado como inválido é apagado. Falha de envio não desfaz o aviso gravado.
- Texto: título "PETR4 acima de R$ 40,00"; corpo "R$ 40,12 às 14:35. Cotação com 15 min de atraso." Para provento: "PETR4 anunciou JCP de R$ 0,52 por ação, pagamento em 20/03."
- Limite de 50 alertas ativos por titular; acima disso o job avalia os 50 mais antigos e grava um aviso único de limite.

Testes: cruzamento dispara uma vez; segunda execução não repete; cotação não operacional não dispara; provento novo dispara e o mesmo evento não repete; token inválido é apagado; nenhum texto contém saldo ou quantidade.

## Onda 4 · Opções e curva de juros

Dono: `Infra/Market/Brapi/BrapiOptionsReader.cs`, `Infra/Market/DadosDeMercadoService.Macro.cs` (só `YieldCurves`).

- `/options/{ticker}`: `options/expirations` e `options/iv-rank`. Sem vencimentos: `expirations` vazio e `reasons` com `no_options`.
- `/options/{ticker}/chain`: `options/analytics` com `limit=500`. `impliedVolatilityPct` = fração × 100. Série com `nullReason` na fonte sai com as gregas ausentes.
- Guardado até as 21:30 de Brasília do próximo pregão.
- Curva: `futures/term-structure?asset=DI1`. Cada contrato vira um ponto: `maturityMonths` pela data de vencimento, `preRatePct` = `settlementRate`, `label` pelo código do contrato. `asset=DAP` dá `ipcaRealRatePct`; `impliedInflationPct` = (1 + pré) / (1 + real) − 1, só quando há contrato de DAP com vencimento a até 3 meses do ponto de DI. Guardado 6 h.

Testes: ativo sem opções; série sem volatilidade implícita; curva ordenada por prazo; ponto sem DAP próximo fica sem inflação implícita.

## Validação

O aceite comum de `brapi-fonte-principal/design.md`. Onda 3, com o pedido do titular: um alerta de teste em ativo de teste, disparo conferido em `notices` e no aparelho, registrado em `validacao.md` sem dado do titular.
