# Delta: ai-orchestration

## ADDED Requirements

### Requirement: Modelos e limites da IA pela configuração
A API SHALL ler o modelo principal, o de reserva, a pausa após falha e os limites de entrada da configuração da plataforma, e SHALL validar o formato do nome do modelo antes de usá-lo. Prompts e schemas SHALL continuar no código.

#### Scenario: Troca de modelo sem deploy
- **GIVEN** o modelo principal padrão em uso
- **WHEN** o administrador grava outro nome de modelo válido
- **THEN** em até 60 segundos as chamadas seguintes usam o novo modelo, com a mesma reserva

#### Scenario: Nome de modelo inválido
- **WHEN** o administrador grava um nome fora do formato aceito
- **THEN** a API responde `422` com `bad_format` e o modelo em uso não muda

#### Scenario: IA desligada
- **GIVEN** a chave de IA desligada na plataforma
- **WHEN** o app pede uma análise
- **THEN** a API não chama o modelo e informa que a IA está desligada pelo administrador
- **AND** nenhuma análise fictícia é devolvida
