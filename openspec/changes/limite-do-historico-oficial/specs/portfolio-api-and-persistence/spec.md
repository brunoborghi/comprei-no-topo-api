# Delta: portfolio-api-and-persistence

## ADDED Requirements

### Requirement: Limite do histórico na coleta oficial
A coleta oficial SHALL gravar o histórico mesclado de proventos de um ativo com até 1.000 eventos. Acima disso, SHALL manter o histórico salvo, deixar a etapa pendente se a BRAPI não respondeu no dia e registrar o motivo sem identificar o ativo.

#### Scenario: Histórico longo
- **GIVEN** um ativo com 294 eventos salvos
- **WHEN** a B3 responde com um provento novo
- **THEN** o provento é gravado, os eventos anteriores permanecem e a etapa conta como concluída

#### Scenario: Limite ultrapassado
- **GIVEN** um histórico mesclado com mais de 1.000 eventos e a BRAPI sem resposta no dia
- **WHEN** a coleta oficial executa
- **THEN** nada é gravado para o ativo e a resposta traz a etapa em `pending`
- **AND** o log traz o motivo `history_cap`, sem o ticker
