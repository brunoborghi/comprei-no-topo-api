# Proposta: Preço de ações dos EUA e de cripto no catálogo (API)

## Por quê

Em Explorar, os filtros de Stocks EUA e de Cripto mostram "—" no preço de todas as linhas. O catálogo desses dois mercados sai de uma lista fixa de símbolos e nomes, que nunca teve preço: `price` vai nulo e a leitura é marcada como `illustrative`. Não há consulta a nenhuma fonte.

## O que muda

- `GET /api/market/catalog` com `market=eua` ou `market=cripto` devolve o último preço e a variação do dia, com a fonte e a hora do negócio, lidos do Yahoo em lote.
- Fora do pregão vale o último fechamento, com a data dele.
- Sem preço, a linha traz o motivo em `trace.fields.price.reason`.

## O que não muda

- A lista de ativos, a ordem, a busca e a paginação.
- Ativos da B3, que continuam com a lista diária da BRAPI.
- `/api/market/search`, que devolve identidade e não preço nesses mercados.

## Impacto

- Especificação: `dados-de-mercado-public-and-dumps`.
- Contrato HTTP: campo opcional `reason` em `MarketReading`. `source` desses itens passa de `preset` para `yahoo`.
- Dados: nenhuma gravação. Reverter o código basta.
- App: sem alteração obrigatória.
