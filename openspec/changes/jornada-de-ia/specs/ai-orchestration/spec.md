# Delta: ai-orchestration

## MODIFIED Requirements

### Requirement: Orquestração de IA Custo Zero com Circuit Breaker
A plataforma SHALL processar IA somente no servidor autenticado, na API .NET ou no servidor Node compatível, com a chave no servidor e sem cache compartilhado de respostas personalizadas. Se os modelos configurados falharem, o cliente deve receber indisponibilidade explícita. O servidor mantém modelo primário, fallback e cooldown de cinco minutos por falha transitória, sem escrita automática na carteira.

#### Scenario: Failover transparente sob pico de demanda
- **WHEN** o provedor primário apresenta erro transitório e o fallback responde
- **THEN** informar o modelo efetivo e usedFallback, sem servir saída anterior de outro contexto nem corpo de erro do provedor

## ADDED Requirements

### Requirement: Guarda de resposta personalizada só por titular
Uma resposta personalizada SHALL ser guardada só por titular e só nas rotas que a especificação `investor-insights` nomeia. Ela SHALL ser servida só a esse titular e só enquanto o contexto que a produziu for o mesmo. As demais rotas de IA SHALL continuar sem guarda.

#### Scenario: Resposta guardada de outro contexto
- **GIVEN** uma explicação guardada para uma revisão anterior da carteira
- **WHEN** o provedor falha ao gerar a explicação da revisão atual
- **THEN** a API responde indisponibilidade
- **AND** a explicação anterior não é devolvida como atual

#### Scenario: Rota sem guarda
- **WHEN** a análise de um ativo é pedida duas vezes
- **THEN** a segunda resposta não vem de texto guardado

### Requirement: Teto diário de chamadas ao modelo
A API SHALL limitar as chamadas ao modelo por titular por dia e no total por dia, com os dois limites lidos da configuração da plataforma, em todas as rotas de IA. Acima do limite, a API SHALL recusar com `429` e `reason` igual a `daily_limit`, sem chamar o modelo. Uma resposta servida da guarda SHALL NOT contar. Uma chamada enviada SHALL contar mesmo que falhe ou tenha o texto reprovado.

#### Scenario: Teto do titular
- **GIVEN** o limite por titular em 12 e 12 chamadas já feitas hoje por uma conta
- **WHEN** essa conta pede uma explicação ainda não guardada
- **THEN** a API responde `429` com `reason` igual a `daily_limit` e `scope` igual a `owner`
- **AND** o modelo não é chamado

#### Scenario: Outra conta no mesmo dia
- **GIVEN** uma conta no limite do dia
- **WHEN** outra conta, abaixo do limite, pede uma análise
- **THEN** a análise é gerada

#### Scenario: Teto total
- **GIVEN** a soma das chamadas do dia no limite total
- **WHEN** qualquer conta pede uma geração
- **THEN** a API responde `429` com `scope` igual a `total`

#### Scenario: Resposta guardada
- **GIVEN** uma conta no limite do dia e a carta da semana já guardada
- **WHEN** a conta pede a carta
- **THEN** a carta guardada é devolvida

#### Scenario: Consulta do teto
- **WHEN** um titular consulta o próprio teto
- **THEN** a resposta traz o dia, o usado, o limite e o restante dele
- **AND** não traz dado de outra conta

### Requirement: Percentual da IA no padrão brasileiro
Todo percentual em algarismos nos textos gerados pelas rotas de `investor-insights` SHALL sair com vírgula decimal e o sinal `%` colado ao número. A API SHALL pedir esse formato ao modelo e SHALL acertar a escrita antes de conferir, guardar e devolver o texto, sem mudar o valor. Pontos percentuais SHALL continuar como pontos percentuais. Datas, códigos de ativo e números que não são percentuais SHALL ficar como vieram.

#### Scenario: Percentual com ponto ou por extenso
- **GIVEN** um pedido com o percentual 25,5
- **WHEN** o modelo devolve "25.5 porcento", "25.5%" ou "25,5 por cento"
- **THEN** o texto guardado e devolvido traz "25,5%"

#### Scenario: Pontos percentuais
- **GIVEN** um pedido com a diferença de 11,5 pontos percentuais
- **WHEN** o modelo devolve "11.5 p.p."
- **THEN** o texto traz "11,5 p.p."

### Requirement: Texto da IA conferido antes de guardar
Todo texto gerado pelas rotas de `investor-insights` SHALL ser conferido antes de ser guardado ou devolvido. Um texto vazio, acima do tamanho do campo, com valor monetário, com recomendação de compra, venda ou manutenção, ou com percentual que não esteja entre os números enviados ao modelo SHALL ser descartado, sem correção do conteúdo, sem corte e sem segunda chamada. O registro SHALL conter só a rota e a regra que reprovou.

#### Scenario: Percentual que não foi enviado
- **GIVEN** um pedido com os percentuais 31 e 25
- **WHEN** o modelo devolve um texto que cita 40%
- **THEN** o texto é descartado
- **AND** nada é guardado

#### Scenario: Percentual arredondado
- **GIVEN** um pedido com o percentual 31,47
- **WHEN** o modelo devolve um texto que cita 31,5%
- **THEN** o texto é aceito

#### Scenario: Percentual por extenso que não foi enviado
- **GIVEN** um pedido com os percentuais 31 e 25
- **WHEN** o modelo devolve um texto que cita "40 por cento"
- **THEN** o texto é descartado

#### Scenario: Recomendação
- **WHEN** o modelo devolve "vale a pena vender parte"
- **THEN** o texto é descartado

#### Scenario: Nota da Travessia
- **WHEN** a nota da Travessia é conferida depois desta mudança
- **THEN** o resultado é o mesmo de antes para os mesmos textos
