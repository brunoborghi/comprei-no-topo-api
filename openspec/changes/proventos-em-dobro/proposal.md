# Proventos em dobro no perfil do ativo

## Por quê

Em produção, em 31/12/2026, a soma anual de proventos por ação de PETR4 no perfil do ativo saiu perto do dobro do que a empresa pagou em 2022, 2023, 2024 e 2025. O preço-teto de Bazin usa a média de cinco anos e herda o erro.

O histórico guarda o que cada fonte disse. O feed de mercado (Yahoo) publica um total por distribuição, sem data de pagamento. A BRAPI e a B3 publicam uma linha por parcela. Quando a distribuição tem mais de uma parcela, nenhuma tem o valor do total, e as duas versões ficam guardadas lado a lado. A carteira já desconta o total coberto pelas parcelas (`WithoutSettled`). O perfil somava a lista inteira.

A conta de 2024 confirma: o feed soma 7,931 por ação, e só um pagamento, de 1,552, foi feito de uma vez e casa por valor. 2 × 7,931 − 1,552 = 14,31, o número da tela.

## O que muda

- A lista de eventos do perfil traz cada distribuição uma vez. `annualDps5y`, `dy12m` e o rendimento reserva saem dessa mesma lista.
- O casamento é feito antes do corte de cinco anos, para que o total do primeiro dia encontre as parcelas da véspera.

## O que não muda

- A tolerância de duplicado (3 dias e 1%), a precedência das fontes, os identificadores e o que fica guardado. Nenhum evento é apagado.
- Rotas, campos e contrato. O app não muda: ele confere `annualDps5y` contra os eventos do mesmo perfil, e os dois continuam iguais.

## Hipóteses descartadas

| Hipótese | Resultado |
|---|---|
| JCP bruto contra líquido | Não. Nas gravações de ITUB4, o valor do feed é o bruto dividido pelas bonificações posteriores (0,01765 ÷ 1,133 = 0,015578) |
| Valor ajustado contra `rawRate` | Não. `RestateFeedDividends` desfaz o ajuste, e os pagamentos únicos casam |
| Datas ex além de 3 dias | Só na virada do ano e no Carnaval, em parcelas de centavos. A janela de 5 dias de `WithoutSettled` já cobre |
| Identificador novo sem casar com o `alias` | Não. O casamento é por data, tipo e valor. O identificador não entra |
| Série somando duas listas consolidadas | Não. É uma lista só, com o total e as parcelas |

## Reversão

Reverter o PR. Nenhum dado gravado muda.
