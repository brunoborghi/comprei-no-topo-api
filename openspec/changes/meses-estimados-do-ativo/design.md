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

## Risco do ativo

`risk.rows[]` com `scope = instrument`, em `volatility`, `sharpe` e `beta`:

| Campo | Tipo | Exemplo | Significado |
|---|---|---|---|
| `n` | inteiro | `14` | Meses da amostra, confirmados e estimados |
| `estimate` | string ou ausente | `"estimated_months"` | Valor novo no campo que a carteira já usa. A amostra tem mês estimado |
| `estimatedN` | inteiro, ausente sem mês estimado | `5` | Quantos dos `n` meses são estimados |

`neutralEstimate` repete o valor de `estimate`, como já faz na carteira.

**Quando completa.** Com 12 meses confirmados ou mais na medida, só eles contam, e nada muda. Com menos, entram também os estimados. O mínimo de 12 vale para a soma. Se nem a soma chega a 12, o valor vem nulo com `reason = insufficient_overlap`, e `n` e `estimatedN` dizem o que há. A conta é feita por medida, porque o CDI ou o Ibovespa pode faltar em um mês.

**O que é mês estimado na amostra.** Vale para ativo em carteira que tem `estimatedMonths` ou taxa estimada na série confirmada:

- os meses de `estimatedMonths`;
- os meses que têm taxa na série confirmada, mas que ela mesma marca como estimados (`quality = estimated`, por exemplo, provento comprovado pelo arquivo oficial), e o mês que abre sobre um deles. A tela já mostra essas taxas. Sem eles, a amostra pularia os meses com a melhor evidência.

Correção de 01/01/2027: a regra exigia `estimatedMonths`. Um FII com todos os proventos comprovados pelo arquivo oficial não tem nenhum, porque a série confirmada já traz a taxa, e ficava com `n = 0` ao lado de uma grade cheia. O cálculo é feito na leitura, então vale também para relatório já gravado.

Mês a custo não tem taxa publicada e fica fora. Posição encerrada não está em `managementScope.instruments` e fica fora. Título avaliado pela curva (`curve`, `asset_curve`, `estimated_ipca`) continua só com meses confirmados.

**Diferença para a carteira.** A carteira também usa os confirmados quando eles bastam. Quando não bastam, ela troca a amostra inteira pela cota diária (`estimate = daily_twr_with_rdb`), que já inclui meses com estimativa e exclui os bloqueados e o provisório. Ela não mistura os dois métodos e não informa `estimatedN`. O ativo não tem cota diária, por isso completa a amostra mês a mês.

**Correlação.** Continua só com meses confirmados. Um par com meses estimados precisaria da marca dos dois ativos, e a decisão não trata dela.

## Decisões do titular (31/12/2026)

1. O mês estimado conta em "Meses positivos" e "Pior mês", com marca. É do app.
2. O mês estimado entra em volatilidade, Sharpe e beta do ativo, com o resultado marcado.
3. O mês a custo continua sem taxa.
4. A posição encerrada não ganha meses estimados.
