# Proposta: Ticker sem resposta na coleta de proventos

## Por quê

Em 01/01/2027 a coleta oficial terminou com `dividends` pendente: `brapi.dividends` com 1 lacuna em 20 e a B3 recusando os 20. Um ticker sem resposta de nenhuma das duas fontes deve falhar, pela decisão do titular. Havia dois defeitos ao redor dessa regra:

- A falha da BRAPI travava o ticker pelo resto do dia em UTC. Repetir o workflow não resolvia.
- Um ativo que a BRAPI não tem falharia para sempre.

## O que muda

- O ticker sem resposta é pedido mais uma vez na coleta, inclusive se falhou antes no mesmo dia. Os outros leitores continuam sem repetir.
- O ticker que a cobertura da BRAPI diz não ter, e sobre o qual ela nunca respondeu, conta em `notCovered`. Não é lacuna nem pendência.

- O ticker que a BRAPI deixa de fora de uma resposta `200`, e sobre o qual nunca falou, conta em `empty` e não é pedido de novo. Antes valia como falha. Foi assim com um BDR sem nenhum provento guardado.
- `issues` e o log dizem o motivo: `brapi_dividends_unavailable` (falha), `brapi_dividends_omitted` (deixou de vir), `brapi_dividends_not_covered` e `brapi_dividends_empty`.

## O que ainda falha

- Ticker sem resposta da BRAPI depois da segunda tentativa e recusado pela B3.
- Ticker que a BRAPI respondia e deixou de ter ou de trazer na resposta, se a B3 também recusar.
- Falha da própria rota de cobertura: não prova que o ativo não é coberto.

## Impacto

- Contrato HTTP: nenhum. `partitions` é livre e ganha `notCovered` e `empty`.
- Custo: a segunda tentativa só pede o que falhou e respeita a cota. A rota de cobertura não conta na cota.
- Reversão: voltar a revisão. Nada a desfazer nos dados.
