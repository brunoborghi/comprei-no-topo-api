# Proposta: Cobertura de proventos com motivo por ativo (API)

## Por quê

`dividendsSummary.incomeBook.complete` quase nunca fica verdadeiro, e a tela de Proventos mostra "Cobertura parcial" o tempo todo. A regra marcava o livro inteiro como incompleto por situações que não são falta de provento:

- todo ativo presente no arquivo de proventos, mesmo quando o arquivo e a fonte concordam;
- ativo que nunca pagou provento;
- provento sem data de direito informada, inclusive anterior à compra (o Yahoo nunca a informa);
- recebimento cancelado no extrato;
- mais de 500 direitos ou lançamentos, que só limitam a lista enviada.

O resultado também não dizia qual ativo estava incompleto nem o motivo.

## O que muda

Cada ativo passa a ter a própria avaliação. O livro está completo quando nenhum ativo tem falta. `incomeBook.gaps` lista os ativos com falta, a classe e os motivos.

A coleta oficial passa a guardar que a BRAPI não cobre o ativo, ou que respondeu sem ele, para que a consolidação conheça o motivo em outra instância.

## O que não muda

- A série mensal confirmada, `dailyTwr`, `income_coverage` e a lista `IncomeUnavailable` que as alimenta.
- Os valores de proventos, direitos e renda.
- A ordem das fontes e os pedidos feitos a elas.

## Impacto

- Especificação: `portfolio-api-and-persistence`.
- Contrato HTTP: campo opcional `gaps` em `IncomeBook` e schema novo `IncomeGap`. Cliente antigo ignora o campo.
- Dados: fonte `brapiCoverage` em `sources` do documento compartilhado do ativo, sem dado de titular.
- App: nenhuma mudança obrigatória. Pode mostrar quantos ativos faltam e por quê.
- Reversão: a versão anterior ignora os dois campos gravados.
