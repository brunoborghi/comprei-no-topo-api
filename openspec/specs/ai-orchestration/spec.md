# ai-orchestration Specification

## Purpose
Define como a API chama os modelos de IA, com fallback, sem despesa adicional e sem misturar dados de contas.

## Requirements

### Requirement: Orquestração de IA Custo Zero com Circuit Breaker
A plataforma SHALL processar IA somente no servidor autenticado, na API .NET ou no servidor Node compatível, com a chave no servidor e sem cache de respostas personalizadas. Se os modelos configurados falharem, o cliente deve receber indisponibilidade explícita. O servidor mantém modelo primário, fallback e cooldown de cinco minutos por falha transitória, sem escrita automática.

#### Scenario: Failover transparente sob pico de demanda
- **WHEN** o provedor primário apresenta erro transitório e o fallback responde
- **THEN** informar o modelo efetivo e usedFallback, sem servir saída anterior ou corpo de erro do provedor

### Requirement: Limites operacionais da IA
A chamada de IA SHALL respeitar o timeout do cliente de 25 segundos. O Node usa store false. O status pode compartilhar apenas metadados operacionais. Nenhuma despesa adicional está autorizada.

#### Scenario: Consulta do estado da IA
- **WHEN** um cliente autorizado consulta o status da IA
- **THEN** a resposta traz só metadados operacionais, sem prompt nem resposta de outra conta

### Requirement: Isolamento das consultas de IA e dados privados
Uma resposta personalizada SHALL estar restrita à conta e ao contexto integral que a produziu. Nenhum prompt pessoal MUST permanecer em cache global ou logs.

#### Scenario: Duas contas têm seis códigos e manchete iguais mas alocações sintéticas distintas
- **WHEN** duas contas têm seis códigos e manchete iguais mas alocações sintéticas distintas
- **THEN** a segunda resposta não contém marcadores privados da primeira

#### Scenario: Preço arredondado é igual e a DRE ou a referência da análise mudou
- **WHEN** preço arredondado é igual e a DRE ou a referência da análise mudou
- **THEN** não ocorre reutilização de parecer anterior e dados insuficientes permanecem sinalizados

#### Scenario: Troca de usuário durante a geração
- **WHEN** a sessão muda antes da conclusão de um briefing personalizado
- **THEN** nenhum prompt pessoal permanece em cache global ou logs
