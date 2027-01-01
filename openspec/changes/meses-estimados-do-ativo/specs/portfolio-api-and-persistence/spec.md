# Delta: portfolio-api-and-persistence

## ADDED Requirements

### Requirement: Taxa mensal estimada do ativo
Cada registro de `managementScope.instruments` SHALL trazer em `estimatedMonths` a taxa dos meses cujo `gap` na série confirmada é `income_coverage`, com `month`, `returnPct`, `quality = estimated`, `reason` e `estimates`. Essa taxa SHALL NOT alterar a série confirmada, as classes nem a carteira.

#### Scenario: Mês sem cobertura confirmada
- **GIVEN** um ativo em carteira com fechamento em todos os meses e sem cobertura confirmada de proventos
- **WHEN** o relatório é construído
- **THEN** cada mês aparece em `estimatedMonths` com a taxa calculada com os pagamentos conhecidos e `reason = income_coverage`
- **AND** o mesmo mês continua sem `returnPct` na série confirmada, na classe e na carteira

#### Scenario: Mês confirmado
- **WHEN** a série confirmada tem a taxa do mês
- **THEN** o mês não aparece em `estimatedMonths`

#### Scenario: Mês avaliado a custo
- **WHEN** a abertura ou o fechamento do mês usa o custo ou o fechamento de um mês anterior
- **THEN** o mês não aparece em `estimatedMonths`

#### Scenario: Mês bloqueado no meio da série
- **WHEN** um mês impede o acumulado do ativo
- **THEN** os meses seguintes que podem ser calculados continuam em `estimatedMonths`

#### Scenario: Documento gravado antes do campo
- **WHEN** a API lê um relatório sem `estimatedMonths`
- **THEN** a lista vem vazia e os demais campos são preservados

### Requirement: Meses estimados no risco do ativo
Quando a amostra de volatilidade, Sharpe ou beta de um ativo tem menos de 12 meses confirmados, o relatório de risco SHALL completá-la com os meses estimados do ativo, SHALL aplicar o mínimo de 12 à soma e SHALL informar `estimate = estimated_months` e, em `estimatedN`, quantos meses são estimados. A correlação, as classes e a carteira SHALL NOT usar esses meses.

#### Scenario: Meses confirmados insuficientes
- **GIVEN** um ativo com 9 meses confirmados e 5 estimados
- **WHEN** o relatório de risco é calculado
- **THEN** a volatilidade tem valor, `n = 14`, `estimate = estimated_months` e `estimatedN = 5`

#### Scenario: Meses confirmados suficientes
- **GIVEN** um ativo com 12 meses confirmados e 2 estimados
- **WHEN** o relatório de risco é calculado
- **THEN** a volatilidade usa só os confirmados, com `n = 12`, sem `estimate` e sem `estimatedN`

#### Scenario: Soma abaixo do mínimo
- **GIVEN** um ativo com 6 meses confirmados e 5 estimados
- **WHEN** o relatório de risco é calculado
- **THEN** o valor é nulo, com `reason = insufficient_overlap`, `n = 11` e `estimatedN = 5`

#### Scenario: Mês a custo ou posição encerrada
- **WHEN** um mês do ativo é avaliado a custo ou a posição está encerrada
- **THEN** o mês não entra na amostra

#### Scenario: Meses estimados pela própria série confirmada
- **GIVEN** um FII com dezenas de meses com taxa, todos comprovados pelo arquivo oficial, e sem `estimatedMonths`
- **WHEN** o risco é lido, com ou sem CDI e Ibovespa
- **THEN** a volatilidade usa esses meses, com `estimate` `estimated_months` e `estimatedN`
- **AND** só o Sharpe e o beta dependem do CDI e do Ibovespa
