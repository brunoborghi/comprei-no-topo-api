# Desenho

## Contrato

`GET /api/v1/market/fundamentals/{ticker}`:

| Campo | Tipo | Exemplo | Quando vem |
|---|---|---|---|
| `fundamentals.vacancyPct` | número ou nulo | `10.1` | Física, pela área. `checks.vacancyPct.selected` é `brapi` |
| `financialVacancy` | objeto | ver abaixo | Só com declaração válida |
| `financialVacancy.valuePct` | número | `1.1` | |
| `financialVacancy.referenceMonth` | `AAAA-MM` | `"2026-11"` | Mês do relatório |
| `financialVacancy.validUntil` | `AAAA-MM-DD` | `"2027-02-28"` | Último dia em que é publicada |
| `financialVacancy.source` | string | `"manager_report"` | |
| `financialVacancy.document` | string | URL do relatório | |
| `dividendYieldOrigin` | objeto | ver abaixo | Quando o DY veio da leitura do fundo ou é um vencido da BRAPI |
| `dividendYieldOrigin.source` | string | `"brapi"` | |
| `dividendYieldOrigin.referenceDate` | `AAAA-MM-DD` ou nulo | `"2026-12-30"` | Data do indicador |
| `dividendYieldOrigin.collectedAt` | data e hora | `"2026-12-31T12:00:00+00:00"` | Hora da leitura |
| `dividendYieldOrigin.stale` | booleano, opcional | `true` | Só quando a leitura dessa origem tem mais de um dia. Sem ele, é do dia |
| `unavailable[]` | lista de string | `["brapi","brapi_not_collected"]` | Ver abaixo |

`GET /api/v1/market/profile/{ticker}` ganha o mesmo `dividendYieldOrigin`.

Campo opcional sem valor não aparece no JSON.

## Validade da vacância financeira

Vale do primeiro dia do mês de referência ao último dia do terceiro mês seguinte, no horário de São Paulo. Exige valor de 0 a 100, documento e o mesmo CNPJ da leitura. Não depende do mês que a CVM publicou. Três meses toleram um relatório atrasado sem deixar um número antigo no ar.

## Por que a BRAPI falta

| Caso | `unavailable` | Resposta |
|---|---|---|
| A coleta não existe ou não pôde ser lida | `brapi`, `brapi_not_collected` | Cálculo próprio |
| A coleta existe e não tem o ativo | `brapi`, `brapi_not_listed` | Cálculo próprio |
| A coleta tem mais de um dia | `brapi_stale` | Cálculo próprio, se for recente. Senão, o valor antigo, com `stale` |
| A coleta tem o ativo sem o indicador | vazio | Cálculo próprio para esse indicador |
| Sem coleta e sem cálculo próprio recente, FII | `brapi` e o motivo | O que a leitura do fundo tiver: DY, P/VP, VPA e vacância física. 404 se ela não tiver nenhum |
| Sem coleta e sem cálculo próprio recente, demais ativos | não se aplica | 404 |

`brapi` continua na lista nos dois primeiros casos, como antes. Antes, o caso da coleta vencida saía com a lista vazia. O adaptador já aceitava FII.

## Ordem do DY do FII

1. BRAPI, da coleta do mercado de até um dia.
2. Cálculo próprio com proventos da B3, de até um dia.
3. Leitura do fundo, com `dividendYieldOrigin`, se for mais nova que a coleta.
4. BRAPI vencida, com `dividendYieldOrigin.stale` e a data da coleta.
5. No perfil, o DY que ele já calculava.

Até 01/01/2027 a coleta vencida vinha em primeiro. O titular decidiu que ela dá lugar à leitura do fundo.

A leitura de um fundo com outro CNPJ não é usada. As tarefas de coleta não pedem essa leitura. Os passos 1 a 4 ficam atrás de `IConsolidatedMarketReader`, que as duas rotas usam.
