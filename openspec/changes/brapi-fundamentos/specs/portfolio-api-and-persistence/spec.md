# Delta: portfolio-api-and-persistence

## ADDED Requirements

### Requirement: Exposição real da carteira
A API SHALL servir em `GET /api/v1/portfolio/exposure` o peso da carteira por empresa, setor e país, somando as ações em carteira com a composição dos ETFs e fundos, só em percentuais, com a parte da carteira coberta e a data de cada composição. Nenhum peso, saldo ou quantidade do titular SHALL ser enviado a serviço externo para esse cálculo.

#### Scenario: Ação direta e por ETF
- **GIVEN** uma carteira com 10% em uma ação e 20% em um ETF que tem 5% nessa ação
- **WHEN** o app pede a exposição
- **THEN** a empresa aparece com 11%, sendo 10% diretos e 1% indireto
- **AND** o ETF é listado como origem da parte indireta

#### Scenario: Fundo sem composição
- **GIVEN** um fundo em carteira sem composição disponível
- **WHEN** o app pede a exposição
- **THEN** a cobertura informada desconta o peso desse fundo
- **AND** o fundo vem marcado como não coberto, com o motivo

#### Scenario: Consulta à fonte
- **GIVEN** uma carteira com dois ETFs
- **WHEN** a API busca a composição
- **THEN** cada requisição externa leva só o código do fundo
