# Delta: portfolio-api-and-persistence

## ADDED Requirements

### Requirement: Taxa mensal estimada do ativo
Cada registro de `managementScope.instruments` SHALL trazer em `estimatedMonths` a taxa dos meses cujo `gap` na série confirmada é `income_coverage`, com `month`, `returnPct`, `quality = estimated`, `reason` e `estimates`. Essa taxa SHALL NOT alterar a série confirmada, as classes, a carteira nem a amostra do risco.

#### Scenario: Mês sem cobertura confirmada
- **GIVEN** um ativo em carteira com fechamento em todos os meses e sem cobertura confirmada de proventos
- **WHEN** o relatório é construído
- **THEN** cada mês aparece em `estimatedMonths` com a taxa calculada com os pagamentos conhecidos e `reason = income_coverage`
- **AND** o mesmo mês continua sem `returnPct` na série confirmada, na classe e na carteira
- **AND** o risco do ativo não conta esse mês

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
