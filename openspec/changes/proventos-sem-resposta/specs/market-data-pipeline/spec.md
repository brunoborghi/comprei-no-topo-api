## ADDED Requirements

### Requirement: Provento sem resposta
A coleta oficial SHALL deixar `dividends` pendente quando nem a BRAPI nem a B3 responderam sobre um ticker coberto, e SHALL dizer sem falhar o ticker que a BRAPI não cobre.

#### Scenario: Falha passageira da BRAPI
- **WHEN** um ticker fica sem resposta da BRAPI, nesta execução ou em outra do mesmo dia
- **THEN** a coleta pede de novo antes de contar a lacuna

#### Scenario: Ativo que a BRAPI não tem
- **WHEN** a cobertura da BRAPI diz que não tem o ticker ou os proventos dele, e ela nunca respondeu sobre ele
- **THEN** ele conta em `notCovered`, com `brapi_dividends_not_covered`, e não deixa pendência

#### Scenario: Ativo que a BRAPI deixou de ter
- **WHEN** a BRAPI já respondeu sobre o ticker, deixou de responder e a B3 recusou
- **THEN** `dividends` fica pendente

#### Scenario: Ticker fora de uma resposta que veio
- **WHEN** a BRAPI responde `200` sem a linha do ticker, e nunca falou dele
- **THEN** ele conta em `empty`, com `brapi_dividends_empty`, sem novo pedido e sem pendência
