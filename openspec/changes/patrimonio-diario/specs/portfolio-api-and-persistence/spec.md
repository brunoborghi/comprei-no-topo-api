# Delta: portfolio-api-and-persistence

## ADDED Requirements

### Requirement: Série diária de patrimônio
A API SHALL guardar, a cada publicação da carteira, o saldo de fechamento e o fluxo líquido de cada dia com posição, e SHALL servi-los por período em `GET /api/v1/portfolio/wealth-daily`.

#### Scenario: Último dia do mês
- **GIVEN** uma carteira com retorno diário calculado
- **WHEN** a série diária é publicada
- **THEN** o saldo do último dia de cada mês é igual ao saldo de fechamento do mês no retorno diário

#### Scenario: Dia estimado
- **GIVEN** um dia de pregão em que um ativo com posição está a custo ou com preço carregado
- **WHEN** a série é lida
- **THEN** o dia vem com `estimated` verdadeiro e com o saldo calculado, nunca zero

#### Scenario: Carteira sem série
- **GIVEN** uma carteira publicada antes desta mudança
- **WHEN** o app pede a série
- **THEN** a resposta é `200`, com `days` vazio e `unavailable` verdadeiro

#### Scenario: Série grande demais
- **GIVEN** uma série acima do limite de gravação
- **WHEN** a carteira é publicada
- **THEN** a publicação conclui sem a série e o resumo traz `wealthDailyUnavailable` verdadeiro

### Requirement: Maior patrimônio e queda máxima
A API SHALL publicar no resumo o maior patrimônio com a data, a queda máxima com as datas de pico e fundo e a distância atual até o maior patrimônio.

#### Scenario: Aporte não é alta
- **GIVEN** um aporte que dobra o saldo num dia sem variação de preço
- **WHEN** a queda máxima é calculada
- **THEN** o aporte não altera a queda máxima, que usa o índice de retorno

#### Scenario: Mês bloqueado
- **GIVEN** um mês sem retorno diário calculável no meio do histórico
- **WHEN** a queda máxima é calculada
- **THEN** ela vale o pior trecho contínuo e vem com `partial` verdadeiro
