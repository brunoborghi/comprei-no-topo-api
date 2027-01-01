## ADDED Requirements

### Requirement: Coleta oficial na virada do ano
A coleta oficial SHALL cobrar o arquivo de um ano somente depois que ele deve existir, pelo dia de Brasília, e SHALL continuar coletando o ano anterior durante janeiro.

#### Scenario: Ano sem pregão
- **WHEN** a coleta roda em 1º de janeiro, no fim de semana seguinte ou em qualquer dia antes do primeiro pregão
- **THEN** o COTAHIST do ano novo aparece como `awaiting_first_session`, sem lacuna nem pendência

#### Scenario: Dia seguinte ao primeiro pregão
- **WHEN** a coleta roda a partir do dia seguinte ao primeiro pregão e o arquivo do ano falta
- **THEN** o ano fica pendente e a coleta falha

#### Scenario: Últimos pregões de dezembro
- **WHEN** a coleta roda sem ano informado em 31 de dezembro à noite ou em janeiro
- **THEN** o ano que terminou é coletado, e a falta do seu arquivo é pendência

#### Scenario: Informe mensal dos fundos
- **WHEN** o arquivo da CVM do ano falta antes de 1º de março
- **THEN** ele aparece como `awaiting_file`, sem pendência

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
