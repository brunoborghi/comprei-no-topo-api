# Delta: portfolio-api-and-persistence

## ADDED Requirements

### Requirement: Retrato da carteira para o widget
A API SHALL servir `GET /api/v1/portfolio/widget` com a variação do dia e da semana da carteira, o estado do pregão, os últimos 30 dias da série de patrimônio, o maior patrimônio, a maior alta e a maior queda do dia, os proventos a receber e os cartões do dia, sem consultar fonte de mercado na chamada.

#### Scenario: Pregão aberto
- **GIVEN** uma carteira com cotações do dia e o pregão aberto
- **WHEN** o cliente lê o retrato
- **THEN** `session.state` é `open`, `day` traz percentual, valor e `basisDate`, e `cards` contém `movers` com a janela do pregão

#### Scenario: Depois do fechamento
- **GIVEN** um dia com pregão, depois do horário de fechamento, e proventos a receber na carteira
- **WHEN** o cliente lê o retrato
- **THEN** `session.state` é `closed` e `cards` contém `income`, com `income.upcomingTotalBrl` igual ao de `GET /api/v1/portfolio`

#### Scenario: Dia sem pregão
- **GIVEN** um sábado, domingo ou feriado da B3
- **WHEN** o cliente lê o retrato
- **THEN** `session.state` é `holiday`, `day` se refere ao último pregão e `cards` contém `week`

#### Scenario: Sem cotação do dia
- **GIVEN** uma carteira em que nenhum ativo tem cotação do dia
- **WHEN** o cliente lê o retrato
- **THEN** `day` é nulo e `asOf` é o do último dado válido

#### Scenario: Conta fora da lista de acesso
- **GIVEN** um Bearer válido de conta fora da lista de acesso
- **WHEN** o cliente lê o retrato
- **THEN** a resposta é `403`, como nas demais rotas da carteira

### Requirement: Variação do dia da carteira
A API SHALL calcular a variação do dia da carteira no domínio, descontado o fluxo líquido do dia, e SHALL marcar `partial` quando faltar cotação do dia para algum ativo com peso.

#### Scenario: Aporte no dia
- **GIVEN** uma carteira que recebeu um aporte hoje
- **WHEN** a variação do dia é calculada
- **THEN** o aporte não conta como ganho

#### Scenario: Cotação parcial
- **GIVEN** uma carteira em que um ativo com peso não tem cotação do dia
- **WHEN** a variação do dia é calculada
- **THEN** `day.partial` é verdadeiro

### Requirement: Resposta condicional do retrato
A rota SHALL responder com `ETag` e `Cache-Control: private, max-age=300`, e SHALL responder `304` quando a revisão da carteira e `asOf` não mudaram.

#### Scenario: Nada mudou
- **GIVEN** um cliente que envia o `ETag` da última resposta
- **WHEN** a revisão da carteira e `asOf` são os mesmos
- **THEN** a resposta é `304`, sem corpo
