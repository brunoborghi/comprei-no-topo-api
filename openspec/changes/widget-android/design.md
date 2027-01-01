# Design: Widget Android (API)

## D1. Rota

`GET /api/v1/portfolio/widget`, no grupo de `PortfolioEndpoints`, com o mesmo Bearer e a mesma lista de acesso. Sem parâmetros. A carteira e a série diária vêm do que já está guardado. A cotação do dia vem de `QueryMarketQuotes`, com o cache que já existe (cerca de 2 minutos com o pregão aberto e 30 fora dele).

## D2. Resposta

```json
{
  "asOf": "2026-12-30T17:32:00Z",
  "revision": 412,
  "session": { "state": "open", "tradingDate": "2026-12-30", "nextChangeAt": "2026-12-30T21:00:00Z" },
  "day": { "date": "2026-12-30", "pct": 1.24, "brl": 2284.10, "basisDate": "2026-12-29", "partial": false },
  "week": { "from": "2026-12-23", "pct": 2.06, "brl": 3741.90, "incomeBrl": 88.20 },
  "wealth": {
    "balanceBrl": 186484.10,
    "series": [{ "date": "2026-12-01", "brl": 181200.00, "estimated": false }],
    "peak": { "date": "2026-12-12", "brl": 190400.00 },
    "fromPeakPct": -2.06,
    "isNewPeak": false
  },
  "movers": { "up": { "ticker": "WEGE3", "pct": 3.10 }, "down": { "ticker": "PETR4", "pct": -1.42 }, "top": [] },
  "income": {
    "upcomingTotalBrl": 318.40,
    "next": { "ticker": "ITUB4", "date": "2027-01-04", "netBrl": 42.10 },
    "agenda": [{ "ticker": "ITUB4", "kind": "payment", "date": "2027-01-04", "netBrl": 42.10 }]
  },
  "cards": [
    { "id": "movers", "from": "2026-12-30T13:00:00Z", "to": "2026-12-30T21:00:00Z", "priority": 10 }
  ]
}
```

Os valores do exemplo são inventados. Regras:

- `session.state`: `open`, `closed` (dia com pregão, fora do horário) ou `holiday` (sem pregão). `tradingDate` é o último pregão que já começou.
- **Calendário** (`TradingSessions`): `market/calendar` do brapi, uma leitura por ano a cada 7 dias, que o provedor não conta na cota. Traz feriado de bolsa e abertura tardia. Sem resposta, vale `IsBusinessDay` menos 24 e 31 de dezembro, e nova tentativa em 1 hora.
- **Horário:** 10:00 às 17:00 enquanto Nova York está no horário de verão e 10:00 às 18:00 fora dele. A troca das 17:00 do estudo visual vale de março a outubro. São os horários do fim do call de fechamento; o pregão regular acaba 5 minutos antes. Conferido em 01/01/2027 em buscas sobre os avisos da B3 de março e novembro de 2026, porque o site dela recusa leitura automática.
- `day.date`: o pregão da variação. Nos primeiros minutos, enquanto nenhuma cotação do dia chegou, continua o pregão anterior. Sem cotação nenhuma, `day` vem nulo.
- `week`: do último fechamento antes da semana de `day.date`. `incomeBrl` soma o que foi pago desde então.
- `wealth.series`: 30 dias corridos, com o último ponto na cotação atual. `isNewPeak` verdadeiro quando o saldo atual passa do maior patrimônio guardado. O alfinete do widget fica no maior patrimônio da janela, como em `overview_history.dart`.
- `movers.up` só existe com alta e `movers.down` só com queda. `top`: até três por variação absoluta. Empate desempata pelo maior saldo.
- `income`: `upcomingTotalBrl` é cópia do que a carteira publica. `agenda` lista pagamentos (`payment`) e datas-com (`record`) de hoje até o próximo pregão, cada um com a data, para o aparelho filtrar pelo próprio relógio.
- `cards`: uma lista para hoje e amanhã, em UTC, com `to` exclusivo. O mesmo cartão pode aparecer em mais de uma janela. Cartão sem dado não entra.

| Cartão | Janela | Prioridade |
|---|---|---|
| `peak` | duas horas depois do fechamento, só com novo topo | 20 |
| `agenda` | da meia-noite à abertura, só com evento no dia | 10 |
| `movers` | o pregão; no resto do dia com prioridade 1, para o toque | 10 |
| `week` | o dia inteiro sem pregão | 10 |
| `income` | o dia inteiro, só com valor a receber. Aparece sozinho depois do fechamento | 5 |

## D3. Variação do dia da carteira

Cálculo novo, em `PortfolioMove`. **Mudou em relação à primeira versão:** a base não é a série diária guardada. Ela só avança quando a carteira é recalculada, e a variação "do dia" somaria os dias parados.

- **Base:** o fechamento anterior que a própria cotação traz (`clock.previousClose`), posição por posição.
- **Movimento do dia:** o que já estava na carteira conta do fechamento anterior. O que foi comprado hoje conta do preço pago, com a taxa. O que foi vendido conta até o preço da venda, mesmo se a posição zerou.
- **Ativo sem cotação diária** (renda fixa, Tesouro, previdência): entra com o saldo guardado, sem variação. Isso não liga `partial`.
- **Ativo em dólar:** preço e câmbio contam, cada um do próprio fechamento anterior (`USDBRL=X`).
- **Sem negócio no dia:** se a fonte respondeu hoje e o último negócio é de outro dia, a variação é zero e não liga `partial`.
- **`partial`:** falta a cotação, ou a que existe foi coletada antes do pregão. Também nos dias de desdobramento, grupamento ou conversão, em que o ativo fica parado no saldo guardado.
- **Data-ex:** é a variação de preço. O provento não é somado de volta.

**Semana** (`PeriodMove`): encadeia os dias da série guardada, sem o fluxo líquido e sem o ajuste de fechamento do último dia, e continua dali pela cotação atual. Sem o fechamento que abre a semana, `week` vem nulo.

## D4. Cache

`Cache-Control: private, no-cache` com `Vary: Authorization`. A `ETag` é o resumo da resposta e do titular, e a rota responde `304` quando nada mudou. A proposta falava em `max-age=300` e em `ETag` pela revisão e por `asOf`: a primeira deixaria a resposta de um titular valer para outro no mesmo aparelho, e a segunda não veria a troca de cartões à meia-noite.

## D5. Custo

- **Firestore:** a leitura da abertura (`ReadOpeningAsync`, com o cache que já existe) e o documento da série diária.
- **brapi:** a cotação usa o cache de `GET /api/market/quotes`. Pior caso, sem ninguém usando o app e uma chamada a cada 15 minutos: 32 consultas nas 8 horas de pregão e 32 fora dele por lote de até 20 ativos, ou 64 por dia. É a conta pelo código; a medida real fica para depois de publicado (1.8).

## Perguntas em aberto

Nenhuma.

Q-02 (câmbio do dia) foi respondida em 31/12/2026: o dólar vem da mesma cotação, com o próprio fechamento anterior. A diferença para a PTAX da série diária é aceita.

Q-01 (alfinete) foi respondida em 31/12/2026: ele marca o maior patrimônio, que a API já publica. Nenhuma regra nova.
