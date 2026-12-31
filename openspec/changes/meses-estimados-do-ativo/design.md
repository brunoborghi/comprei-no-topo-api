# Desenho

## Contrato

`managementScope.instruments[].estimatedMonths[]`, em ordem de mês:

| Campo | Tipo | Exemplo | Significado |
|---|---|---|---|
| `month` | string `AAAA-MM` | `"2025-02"` | Competência |
| `returnPct` | número, nunca nulo | `12.7272727` | Taxa do mês em %, em reais, com os proventos conhecidos |
| `quality` | string | `"estimated"` | Sempre `estimated` nesta versão |
| `reason` | string | `"income_coverage"` | Motivo de a série confirmada não ter taxa no mês |
| `estimates` | lista de string | `["known_payments_only"]` | O que a taxa supõe. Pode vir vazia |

Valores de `estimates` ligados a proventos: `known_payments_only`, `ex_date_income`, `income_review` e `income_ptax`. Podem vir também marcas de saldo, com os mesmos nomes de `managementScope.instruments[].estimates`.

O mês em curso aparece com a taxa até a data de corte (`returns.through`).

## Como ler

1. Se `returns.instruments[].points[].returnPct` do mês existe, ele vale.
2. Senão, vale `estimatedMonths` do mesmo `month`, marcado como estimado.
3. Senão, o mês continua sem taxa, com o motivo em `points[].gap`.

Um mês nunca aparece nas duas listas. Não há taxa alternativa para um mês confirmado.

## Meses que ficam de fora

- **Outro motivo na série confirmada** (`unknown_basis`, `split_basis`, `missing_close` e demais). Não é falta de cobertura de proventos.
- **Abertura ou fechamento a custo, ou repetido do mês anterior** (`split_cost`, `ledger_cost`, `conversion_cost`, `prior_close`). A taxa seria perto de zero num mês e somaria dois ou mais no seguinte.
- **Mês bloqueado ou sem posição.** O bloqueio de um mês não esconde os seguintes.
- **Posição encerrada.** `managementScope.instruments` só lista ativos em carteira.
- **Meses do código anterior**, quando houve troca de código. Entram no acumulado, mas pertencem à série do outro ativo.

Por isso, o produto dos meses só repete `linkedPct` quando nenhum mês ficou de fora.

## Tamanho

Medido com 40 ativos e 60 meses, todos sem cobertura (2.400 meses): o documento gravado passa de 208 kB para 277 kB, com limite de 900 kB. O relatório em JSON passa de 1,20 MB para 1,56 MB. Nenhuma leitura ou consulta nova.

## Decisões em aberto

Enquanto não houver decisão, vale a opção conservadora:

1. O mês estimado entra na contagem de meses positivos e negativos? Hoje, a API não publica essa contagem. Orientação ao app: não entra.
2. O mês estimado entra em volatilidade, Sharpe e beta do ativo? Hoje, não entra.
3. O mês a custo deve aparecer, com outra marca? Hoje, não aparece.
4. A posição encerrada deve ter meses estimados? Hoje, não tem.
