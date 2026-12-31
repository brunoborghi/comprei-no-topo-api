## ADDED Requirements

### Requirement: Aceite de API independente de autoria
Cada PR para main e cada execução completa chamada pelo deploy MUST exigir OpenSpec estrito, verificadores de arquitetura, contratos, formatação, compilação Release, testes sem instrumentação, cobertura, emuladores e verificações de publicação. O check obrigatório continua sendo `CI (.NET 10 Build & Test)`.

#### Scenario: Entrega humana ou gerada
- **GIVEN** uma alteração feita por qualquer pessoa ou assistente
- **WHEN** uma regra obrigatória falha ou um grupo exigido é ignorado
- **THEN** o resultado final não autoriza o merge nem a publicação

#### Scenario: Revisão de risco
- **GIVEN** uma alteração em identidade, persistência, contrato ou operação financeira
- **WHEN** a revisão é preparada
- **THEN** o PR identifica o requisito, a ameaça, o teste negativo, o custo e a reversão
- **AND** registra o que não foi executado e o motivo, sem dados pessoais

### Requirement: Paralelismo com evidência completa
A CI MUST distribuir os oito cenários de carga sem repetição entre grupos, executar cobertura em outra compilação e conferir os artefatos obrigatórios antes de concluir.

#### Scenario: Novo caso ou relatório ausente
- **GIVEN** um caso de carga sem marca de partição
- **WHEN** a fila é montada
- **THEN** o caso entra em um grupo por padrão
- **AND** a ausência do relatório desse grupo bloqueia o aceite

#### Scenario: Recuperação distribuída
- **GIVEN** o inventário completo de recuperação
- **WHEN** a CI isola a massa de 20 mil registros
- **THEN** os dois filtros são complementares, os nomes coincidem com a execução integral e a amostra HTTP vem do grupo com os testes de contrato
- **AND** a ausência do caso grande ou de um relatório impede o aceite

#### Scenario: Comparação antes e depois
- **GIVEN** execuções de PR com o mesmo conjunto de controles
- **WHEN** há amostras suficientes após a mudança
- **THEN** são registrados n, mediana, p90, fila e minutos de execução, separando cancelamentos e falhas de sucessos
- **AND** o ganho de tempo não autoriza excluir provas ou relaxar limites

### Requirement: Fechamento rastreável das pendências
O responsável de cada área MUST associar cada pendência do inventário ao requisito e à evidência de aceite, mantendo decisões de produto e ensaios externos em aberto até resolução explícita.

#### Scenario: Uma pendência depende de outra entrega
- **GIVEN** uma tarefa com dependência de cliente compatível, credencial ou fonte real
- **WHEN** passam todos os testes sintéticos
- **THEN** a tarefa continua aberta até obter a evidência externa ou decisão registrada
- **AND** o encerramento registra revisão, ambiente, resultado e como reverter
