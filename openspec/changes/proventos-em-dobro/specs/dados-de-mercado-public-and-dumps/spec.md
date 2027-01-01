# Delta: dados-de-mercado-public-and-dumps

## ADDED Requirements

### Requirement: Proventos do perfil contados uma vez
O perfil do ativo SHALL contar uma vez a distribuição que o feed publica como total e outra fonte publica em parcelas. A soma por ano, o rendimento de 12 meses e a lista de eventos do perfil SHALL sair da mesma lista. O histórico guardado SHALL manter os eventos de todas as fontes.

#### Scenario: Total coberto pelas parcelas
- **GIVEN** um total do feed de 1,00 por ação e, um dia antes, três parcelas de outra fonte que somam 1,00
- **WHEN** o perfil é montado
- **THEN** a soma do período é 1,00 e a lista traz só as três parcelas

#### Scenario: Parcela que falta
- **GIVEN** um total do feed de 1,00 por ação e uma parcela de outra fonte de 0,60
- **WHEN** o perfil é montado
- **THEN** a soma do período é 1,00, com 0,40 do feed

#### Scenario: Distribuição na borda da janela
- **GIVEN** um total do feed no primeiro dia da janela de cinco anos e as parcelas na véspera
- **WHEN** o perfil é montado
- **THEN** o total não aparece nem entra na soma

### Requirement: Proventos da agenda contados uma vez
A agenda do mercado SHALL trazer as parcelas de uma distribuição sem o total que o feed publica para ela.

#### Scenario: Total coberto pelas parcelas
- **GIVEN** um total do feed e, um dia antes, duas parcelas de outra fonte que somam o mesmo valor
- **WHEN** o app lê a agenda
- **THEN** ela traz as duas parcelas, cada uma na data de pagamento, e nenhuma linha do feed

#### Scenario: Parcela que falta
- **GIVEN** um total do feed maior que as parcelas conhecidas
- **WHEN** o app lê a agenda
- **THEN** o que falta continua como uma linha na data-ex
