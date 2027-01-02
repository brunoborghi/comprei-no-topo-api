## ADDED Requirements

### Requirement: Omissão depois de resposta vazia
A coleta oficial SHALL contar em `empty`, com `brapi_dividends_empty`, o ticker que a BRAPI deixa fora de uma resposta que veio quando a última resposta guardada não tinha evento e nenhuma fonte tem provento dele.

#### Scenario: Última resposta sem evento
- **WHEN** a BRAPI responde `200` sem a linha do ticker, a última resposta guardada tem as listas de proventos e de eventos vazias e não há provento no histórico
- **THEN** o ticker conta em `empty`, sem novo pedido
- **AND** `dividends` não fica pendente por ele, mesmo se a B3 recusar

#### Scenario: Resposta guardada da rota antiga
- **WHEN** a última resposta guardada não tem o campo `rule`
- **THEN** a regra de resposta vazia é a mesma

#### Scenario: Ativo que já teve provento
- **WHEN** a BRAPI deixa o ticker de fora e a última resposta tem evento, ou o histórico tem provento de qualquer fonte
- **THEN** ele conta em `gaps`, com `brapi_dividends_omitted`, e `dividends` fica pendente se a B3 recusar

#### Scenario: Falha em vez de omissão
- **WHEN** o pedido falha ou não há resposta guardada legível de um ticker sobre o qual a BRAPI já respondeu
- **THEN** ele conta em `gaps`
