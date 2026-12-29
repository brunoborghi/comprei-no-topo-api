# Proposta: Patrimônio diário (API)

Esta mudança cobre os itens 1, 2 e 4 na API. O item 3 está na mudança de mesmo nome em `comprei-no-topo-app`.

## Por quê

O CNT só guarda e mostra o patrimônio no último dia de cada mês (`monthlyHistory`). Um pico ou uma queda dentro do mês não aparece em lugar nenhum.

Caso real, conferido em produção em 29/12/2026: numa carteira, o patrimônio subiu cerca de 8% nas duas primeiras semanas de um mês, ficou nesse nível por dez pregões e perdeu cerca de 9% num único pregão. Os fechamentos mensais vizinhos mostram só uma queda de 4%. O maior valor que a carteira já teve não existe no produto, e o concorrente usado como referência também só tem o gráfico mensal.

O dado já é calculado: `DailyTwr` monta o saldo de cada dia para encadear o retorno e descarta a série, guardando só o resumo do mês.

## O que muda

1. **API guarda a série diária** de patrimônio e de fluxo líquido que o retorno diário já calcula, num documento próprio, e a serve por uma rota própria com período.
2. **API publica três números prontos** no resumo: maior patrimônio (valor e data), queda máxima (percentual, data do pico e data do fundo) e distância atual até o maior patrimônio.
3. **App** mostra o gráfico de patrimônio por dia nos períodos curtos, marca o maior patrimônio com o alfinete e exibe os três números.
4. **Qualidade explícita:** cada dia diz se o saldo é medido ou estimado (preço carregado, ativo a custo). Dia estimado aparece no gráfico, com a marca de estimativa.

## O que não muda

- `monthlyHistory`, o retorno mensal, o retorno diário e os códigos de estimativa.
- A resposta de `GET /api/v1/portfolio` não ganha a série; ganha só os três números.
- Nenhuma fonte nova de preço. A série usa o que `pendencias-da-carteira` (Onda 1) já entrega.

## Dependências

- `pendencias-da-carteira` deste repositório, Onda 1, publicada: preço diário de Tesouro e cripto e o código `price_basis`.
- `pendencias-da-carteira`, Onda 2 (D2.1, dia sem pregão), melhora a marca de estimativa mas não bloqueia.

## Riscos

- **Dia estimado tratado como medido.** Um ativo a custo ou com preço carregado achata a série. Por isso a marca por dia e a regra de não eleger pico em dia estimado sem dizer.
- **Tamanho.** Sete anos são cerca de 1.800 pregões. A série fica fora do resumo e fora do documento de retornos, que já é grande.
- **Divergência com o mensal.** O saldo do último dia do mês na série diária tem de ser o mesmo de `monthlyHistory`. Onde o fechamento tem ajuste (`closingAdjustmentsBrl`, saldo informado), a série mostra o saldo ajustado e marca o dia.
- **Lançamento que falta.** A série herda o livro. Aporte que não está no livro vira queda ou salto. Ver "Achado à parte" em `design.md`.
