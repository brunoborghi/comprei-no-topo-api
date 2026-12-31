# Delta: portfolio-api-and-persistence

## ADDED Requirements

### Requirement: Alertas avaliados no servidor
A API SHALL avaliar os alertas ativos de cada titular com as cotações e os eventos já coletados, sem depender do app aberto, SHALL gravar um aviso por disparo e SHALL enviá-lo por push aos aparelhos Web e Android registrados. Um aparelho de outra plataforma SHALL ser ignorado sem erro. Regra de preço SHALL ser avaliada só em dia com pregão na B3 e com o mercado do ativo aberto. Aviso e push SHALL conter só dado público de mercado.

#### Scenario: Preço cruza o limite
- **GIVEN** um alerta ativo de preço acima de 40,00 e uma cotação operacional de 40,12
- **WHEN** o job de alertas roda
- **THEN** um aviso é gravado para o titular, com o preço e a hora da cotação
- **AND** o alerta deixa de estar ativo e guarda a hora e o preço do disparo

#### Scenario: Execução repetida
- **GIVEN** um alerta que já disparou
- **WHEN** o job roda de novo com o preço ainda acima do limite
- **THEN** nenhum aviso novo é gravado

#### Scenario: Alerta reativado no mesmo dia
- **GIVEN** um alerta que já disparou hoje e que o titular reativou
- **WHEN** o job roda com o preço além do limite
- **THEN** um novo aviso é gravado

#### Scenario: Aviso apagado
- **GIVEN** um aviso de provento que o titular apagou
- **WHEN** o job roda de novo com o mesmo evento
- **THEN** nenhum aviso novo é gravado

#### Scenario: Limite de alertas
- **GIVEN** um titular com mais de 50 alertas ativos
- **WHEN** o job roda
- **THEN** só os 50 mais antigos são avaliados
- **AND** um aviso de limite é gravado uma única vez

#### Scenario: Consulta dos alertas recusada
- **GIVEN** um banco que recusa a consulta dos alertas ativos
- **WHEN** o job roda
- **THEN** a execução falha e nenhum aviso é gravado ou enviado
- **AND** a mensagem inteira do banco fica no registro do serviço

#### Scenario: Cotação antiga
- **GIVEN** um alerta ativo e uma cotação não operacional acima do limite
- **WHEN** o job roda
- **THEN** o alerta não dispara

#### Scenario: Provento anunciado
- **GIVEN** um alerta de provento anunciado e um evento novo do ativo
- **WHEN** o job roda
- **THEN** um aviso é gravado com o tipo, o valor por cota e a data de pagamento
- **AND** o mesmo evento não gera outro aviso

#### Scenario: Conteúdo do aviso
- **GIVEN** um titular com posição no ativo do alerta
- **WHEN** o aviso é gravado e enviado
- **THEN** o texto não contém saldo, quantidade nem resultado do titular

#### Scenario: Aparelho sem registro válido
- **GIVEN** um aparelho cujo registro de push foi recusado como inválido
- **WHEN** o envio falha
- **THEN** o registro é apagado
- **AND** o aviso continua gravado
