# Delta: portfolio-api-and-persistence

## ADDED Requirements

### Requirement: Ativos no relatório de risco
O relatório de risco SHALL trazer uma linha para cada posição aberta. A matriz de correlação SHALL ter no máximo 20 ativos, com as posições abertas de maior saldo primeiro. Uma posição encerrada SHALL entrar somente na vaga que as abertas não usam. `omittedInstruments` SHALL contar as posições abertas fora da matriz.

#### Scenario: Maior posição no fim do alfabeto
- **GIVEN** uma carteira com mais de 20 posições abertas e outras encerradas
- **AND** a maior posição é a última em ordem alfabética
- **WHEN** o relatório de risco é calculado
- **THEN** ela tem linha em `rows` e pares em `pairs`
- **AND** nenhuma posição encerrada ocupa o lugar de uma aberta

#### Scenario: Ativo sem meses confirmados suficientes
- **GIVEN** uma posição aberta cujos meses têm `gap = income_coverage`, sem taxa estimada publicada
- **WHEN** o relatório de risco é calculado
- **THEN** volatilidade, Sharpe e beta vêm sem valor, com `n = 0` e `reason = insufficient_overlap`
