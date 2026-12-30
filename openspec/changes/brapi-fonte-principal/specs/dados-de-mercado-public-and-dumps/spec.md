# Delta: dados-de-mercado-public-and-dumps

## ADDED Requirements

### Requirement: Catálogo da B3 pela lista de tickers da BRAPI
A API SHALL montar o catálogo de ativos da B3 a partir da lista de tickers da BRAPI, guardá-lo no armazenamento compartilhado e servir catálogo e busca a partir do que está guardado. A classe do ativo SHALL vir do subtipo informado pela fonte.

#### Scenario: Fundo imobiliário e fundo de infraestrutura
- **GIVEN** dois tickers terminados em 11, um FII e um FI-Infra
- **WHEN** o catálogo é lido
- **THEN** o primeiro sai com a classe `FIIs`
- **AND** o segundo sai com a classe `Fundos Listados` e o subtipo `FI-INFRA` em `quoteType`

#### Scenario: BRAPI fora do ar
- **GIVEN** o catálogo guardado no dia anterior e a BRAPI indisponível
- **WHEN** o app busca um ticker da B3
- **THEN** a busca responde com o catálogo guardado e informa a data da coleta

### Requirement: Calendário de pregão de fonte única
A API SHALL usar o calendário de pregão da BRAPI para decidir se um dia é de negociação na B3 e SHALL guardá-lo por pelo menos um dia.

#### Scenario: Feriado de bolsa
- **GIVEN** um dia útil que é feriado de bolsa no calendário
- **WHEN** a API conta os dias sem preço de um ativo da B3
- **THEN** esse dia não é contado

### Requirement: Tesouro sem valores fixos
A leitura de Tesouro SHALL responder com dado de fonte, e nunca com valores escritos no código. Sem nenhuma fonte e sem valor guardado, a resposta SHALL vir vazia, com o motivo.

#### Scenario: Fonte oficial fora do ar
- **GIVEN** o Tesouro Transparente indisponível e nenhum valor guardado nos últimos dois dias
- **WHEN** o app pede os títulos
- **THEN** a resposta usa a BRAPI e informa `brapi` como origem de cada título

#### Scenario: Nenhuma fonte
- **GIVEN** Tesouro Transparente e BRAPI indisponíveis e nenhum valor guardado
- **WHEN** o app pede os títulos
- **THEN** a lista vem vazia, com o motivo, e nenhum título de referência é devolvido

### Requirement: Índices da B3 pela BRAPI
As séries do Ibovespa, IFIX, IDIV e SMLL SHALL vir da BRAPI, com as fontes anteriores como reserva. Índice que só tem fechamento diário SHALL ser servido sem máxima nem mínima estimadas.

#### Scenario: Índice só com fechamento
- **GIVEN** o IDIV, que a fonte publica só com o fechamento do dia
- **WHEN** o app pede a série diária
- **THEN** a série vem pelo fechamento de cada dia
- **AND** nenhuma máxima ou mínima diferente do fechamento é devolvida

#### Scenario: Índice só com fechamento em período intradiário
- **GIVEN** o IFIX, que a BRAPI publica só com o fechamento do dia
- **WHEN** o app pede cinco dias em velas de 15 minutos
- **THEN** a série vem da fonte anterior, com o intervalo pedido
