# Dados de mercado — Delta

## ADDED Requirements

### Requirement: Vacância física e financeira separadas
A API SHALL publicar em `vacancyPct` somente a vacância física e SHALL publicar a financeira em `financialVacancy`, com mês de referência, validade, origem e documento.

#### Scenario: Fundo com as duas
- **GIVEN** um fundo com vacância física de 10,1% na BRAPI e financeira de 1,1% declarada do relatório do gestor
- **WHEN** o app lê os indicadores do ativo
- **THEN** `vacancyPct` é 10,1, com origem `brapi`
- **AND** `financialVacancy.valuePct` é 1,1, com o mês e o documento

#### Scenario: Informe novo da CVM
- **GIVEN** uma vacância financeira de novembro
- **WHEN** a CVM publica o informe de dezembro
- **THEN** a vacância financeira continua publicada até o último dia de fevereiro

#### Scenario: Declaração vencida
- **WHEN** passa o último dia do terceiro mês depois do mês de referência
- **THEN** `financialVacancy` não é publicada

#### Scenario: Só a financeira
- **GIVEN** um fundo sem vacância física na BRAPI
- **WHEN** o app lê os indicadores
- **THEN** `vacancyPct` vem nula, e a financeira não ocupa o lugar dela

### Requirement: DY do fundo igual nas rotas
A API SHALL completar o DY que faltar em um FII com a leitura do fundo, com a data de referência, e SHALL publicar o mesmo DY nos indicadores e no perfil do ativo.

#### Scenario: BRAPI sem a coleta do mercado
- **GIVEN** um FII sem DY na coleta e no cálculo próprio e com 9,9% na leitura do fundo
- **WHEN** o app lê os indicadores e o perfil
- **THEN** as duas rotas devolvem 9,9%, com `dividendYieldOrigin`

#### Scenario: DY vencido
- **GIVEN** um FII com DY na coleta da BRAPI de dois dias atrás e sem cálculo próprio de DY
- **WHEN** o app lê os indicadores ou o perfil
- **THEN** o DY é o da leitura do fundo, com a fonte e a data em `dividendYieldOrigin`
- **AND** se a leitura do fundo falhar, fica o da BRAPI, com `dividendYieldOrigin.stale` verdadeiro
- **AND** `/portfolio/fundamentals` não muda

#### Scenario: Fundo que só a leitura dele tem
- **GIVEN** um FII sem coleta da BRAPI e sem cálculo próprio recente
- **WHEN** o app lê os indicadores
- **THEN** a resposta traz o que a leitura do fundo tem e o motivo em `unavailable`
- **AND** a resposta é 404 quando ela não tem nenhum indicador

#### Scenario: DY que existe
- **GIVEN** um FII com DY na coleta da BRAPI de até um dia
- **WHEN** o app lê os indicadores
- **THEN** esse DY é devolvido, e a leitura do fundo não é pedida

#### Scenario: DY desligado
- **GIVEN** o DY na lista de indicadores desligados
- **WHEN** o app lê os indicadores do ativo
- **THEN** o DY vem ausente

### Requirement: Motivo da falta da BRAPI
A API SHALL distinguir em `unavailable` a coleta ausente, o ativo fora da coleta e a coleta com mais de um dia.

#### Scenario: Coleta vencida
- **GIVEN** uma coleta da BRAPI de dois dias atrás e um cálculo próprio de hoje
- **WHEN** o app lê os indicadores do ativo
- **THEN** `unavailable` traz `brapi_stale`
