# Delta: portfolio-api-and-persistence

## ADDED Requirements

### Requirement: Retrato da carteira para o widget
A API SHALL servir `GET /api/v1/portfolio/widget` com a variação do dia e da semana da carteira, o estado do pregão, os últimos 30 dias da série de patrimônio, o maior patrimônio, a maior alta e a maior queda do dia, os proventos a receber e os cartões do dia, lendo a cotação pelo mesmo cache de `GET /api/market/quotes`.

#### Scenario: Pregão aberto
- **GIVEN** uma carteira com cotações do dia e o pregão aberto
- **WHEN** o cliente lê o retrato
- **THEN** `session.state` é `open`, `day` traz percentual, valor e `basisDate`, e `cards` contém `movers` com a janela do pregão

#### Scenario: Depois do fechamento
- **GIVEN** um dia com pregão, depois do horário de fechamento, e proventos a receber na carteira
- **WHEN** o cliente lê o retrato
- **THEN** `session.state` é `closed` e `cards` contém `income`, com `income.upcomingTotalBrl` igual ao de `GET /api/v1/portfolio`

#### Scenario: Dia sem pregão
- **GIVEN** um sábado, domingo ou dia sem pregão na B3, inclusive 24 e 31 de dezembro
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
A API SHALL calcular a variação do dia da carteira no domínio, descontado o fluxo líquido do dia, e SHALL marcar `partial` quando faltar cotação do dia para um ativo que deveria tê-la.

#### Scenario: Aporte no dia
- **GIVEN** uma carteira que recebeu um aporte hoje
- **WHEN** a variação do dia é calculada
- **THEN** o aporte não conta como ganho

#### Scenario: Renda fixa na carteira
- **GIVEN** uma carteira com ações cotadas hoje e um título sem cotação diária
- **WHEN** a variação do dia é calculada
- **THEN** o título entra com o saldo da base e `day.partial` é falso

#### Scenario: Cotação parcial
- **GIVEN** uma carteira em que um ativo que deveria ter cotação do dia não tem
- **WHEN** a variação do dia é calculada
- **THEN** `day.partial` é verdadeiro

### Requirement: Resposta condicional do retrato
A rota SHALL responder com `ETag` e `Cache-Control: private, max-age=300`, e SHALL responder `304` quando a revisão da carteira e `asOf` não mudaram.

#### Scenario: Nada mudou
- **GIVEN** um cliente que envia o `ETag` da última resposta
- **WHEN** a revisão da carteira e `asOf` são os mesmos
- **THEN** a resposta é `304`, sem corpo
