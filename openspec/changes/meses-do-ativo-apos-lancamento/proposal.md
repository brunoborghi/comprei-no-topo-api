# Proposta: Meses do ativo preservados após um lançamento (API)

## Por quê

Incluir, editar, excluir ou importar lançamentos, ou reavaliar um ativo, recalcula a carteira e publica a série mensal de todos os ativos. Esse cálculo não recebia os fechamentos mensais nem os desdobramentos, que só a reconciliação lia. Todo mês de um ativo listado ficava com `missing_close`, exceto os que o arquivo oficial documenta. Num FII, quase todos. Numa ação, poucos.

O efeito na tela: grade mensal quase vazia, sem mês estimado, e risco com "Precisa de 12 meses", até a reconciliação seguinte. O estimado só existe para `income_coverage`, e o mês sem fechamento tem outro motivo.

## O que muda

O cálculo feito após uma escrita lê também os fechamentos mensais e os desdobramentos já coletados, com a mesma regra da reconciliação. Nenhuma fonte externa é consultada.

## O que não muda

- A regra de mês estimado, a série confirmada e o risco.
- A reconciliação e a atualização diária que o app já pede.
- O contrato HTTP.

## Impacto

- Especificação: `portfolio-api-and-persistence`.
- Dados: nenhum campo novo. A carteira gravada sem os meses se corrige na reconciliação seguinte.
- Reversão: reverter o código.
