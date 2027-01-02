# Validação: Fundamentos pela BRAPI (API)

## Onda 5 · Indicadores e relatório da raspagem

### Início dos 14 dias

**Data de início: a preencher.** Só existe depois de publicar as duas partes, nesta ordem:

1. A API, pelo deploy da `main`.
2. O executor de rotinas (`comprei-no-topo-market-worker`), com a mesma imagem da API. O deploy da API não o atualiza. O passo a passo está em `docs/arquitetura/rotinas.md`.

Depois do primeiro ciclo do executor com a imagem nova, abrir `GET /api/v1/admin/market/fundamentals/compare` como administrador. A data de início é o `since` do indicador `pl`. Escrever aqui essa data e a do fim, 14 dias depois. Se a resposta ainda for `404`, nenhuma coleta foi comparada e a contagem não começou.

| | Data |
|---|---|
| Imagem nova na API | |
| Imagem nova no executor | |
| Início (`since` de `pl`) | |
| Fim (início mais 14 dias) | |

### Como ler o relatório

Cada item de `indicators[]`:

| Campo | O que é |
|---|---|
| `compared` | Pares comparados: um por dia, página e ativo em que a BRAPI e a página têm valor |
| `medianDiffPct` | Mediana da diferença de todos os pares, em % |
| `above5Pct` | Ativos cuja própria mediana passa de 5%, da maior para a menor |
| `since`, `until` | Primeiro e último dia com par, em UTC |

- A diferença é `|a - b|` sobre o maior dos dois em módulo. Diferença de até 0,01 conta como zero: é o arredondamento das páginas.
- `medianDiffPct` até 5: a troca não depende de decisão. Acima de 5: precisa de decisão escrita na tabela da Onda 6.
- Mediana perto de 99 quer dizer unidade trocada (fração contra percentual). É erro de conversão a corrigir no código, e não divergência.
- `pl`, `pvp`, `roePct`, `dividendYieldPct` e `evEbitda` cobrem o mercado inteiro, pelo Fundamentus, e as posições em carteira, pelo Investidor10. `roicPct` e `vacancyPct` só existem para as posições, porque a BRAPI os serve por ativo: a amostra é pequena. `lpa` e `vpa` só vêm do Investidor10.
- Uma terceira página saiu em 01/01/2027, por decisão do titular (ver `design.md`, Onda 5B). Os pares dela não entram mais na conta.
- Indicador que falta em `indicators[]` não teve par nenhum. `ffoYieldPct` nunca aparece: a BRAPI não o publica.
- O relatório não conta os ativos em que só um dos lados tem valor.
- Indicador restrito não entra: não sai por fonte nenhuma.
- Página lida a mais de uma hora da coleta da BRAPI não é comparada. Se a BRAPI falhar no ciclo em que a página é lida, aquele dia fica sem par.

### Não verificado

- `stocks/screener` e `funds/screener` exigem chave. Campos e unidades seguem `openapi.json` da BRAPI, lido em 30/12/2026. Os testes usam resposta sintética. O primeiro relatório é a primeira conferência com dado real.
- O consumo abaixo vem da contagem pública de `/api/v2/tickers` em 30/12/2026, e não de um ciclo real. O log de cada tabela traz as requisições feitas.

### Consumo de cota por ciclo

| Leitura | Requisições | Classe |
|---|---|---|
| `stocks/screener`, 759 ações em páginas de 200 | 4 | `Profile` |
| `funds/screener`, 331 FIIs em páginas de 200 | 2 | `Profile` |
| `stocks/financial-data` das ações em carteira | 1 a cada 20 | `Profile` |
| `fii/properties` dos FIIs em carteira | 1 a cada 20 | `Detail` |

Com até 20 ações e 20 FIIs em carteira são 8 requisições por ciclo, 32 por dia e cerca de 960 por mês, contra o teto de 12.000 por dia. A repetição do cliente, uma por falha, também conta.

## Onda 5B · Origem do CNPJ

A preencher depois de publicar a API e atualizar o executor com a mesma imagem (tarefa 5B.6). Ler `identity` em `GET /api/v1/admin/market/fundamentals/compare`.

| Data | `pinned` | `official` | `brapi` | `page` | `missing` | `divergent` (quantos) |
|---|---|---|---|---|---|---|

- A Onda 6 só começa com `page` em zero e `missing` igual ao de hoje ou menor.
- A soma das cinco origens precisa ser o número de ações em carteira. Se for menor, a coleta de alguma posição falhou e a leitura não serve.
- Não escrever aqui os tickers de `divergent`: eles dizem o que há em carteira.

O CNPJ custa um pedido de `stocks/profile` (classe `Profile`) a cada 20 ações por 7 dias. Com até 20 ações em carteira é um pedido na primeira execução e nenhum nas 27 seguintes, contra as 8 requisições do ciclo da Onda 5. Uma posição nova custa um pedido na execução em que entra.

## Onda 6 · Decisão por indicador

A preencher com o relatório de 14 dias (tarefa 6.1).

| Indicador | Mediana | Decisão do titular | Data |
|---|---|---|---|
