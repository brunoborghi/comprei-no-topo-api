# Delta: dados-de-mercado-public-and-dumps

## ADDED Requirements

### Requirement: Notícias com tipo, relevância e fontes
Para ativos da B3, a API SHALL servir notícias da BRAPI com tipo de evento, sentimento, relevância e as fontes citadas, SHALL marcar o item cujo texto foi gerado por IA e SHALL completar com o feed anterior sem repetir a mesma matéria. O artigo inteiro SHALL NOT ser repassado.

#### Scenario: Mesma matéria nas duas fontes
- **GIVEN** uma notícia da BRAPI que cita uma matéria presente também no feed anterior
- **WHEN** o app pede as notícias do ativo
- **THEN** a matéria aparece uma vez, no item da BRAPI, com a fonte citada

#### Scenario: Filtro por relevância
- **GIVEN** notícias com relevância de 1 a 5
- **WHEN** o app pede relevância mínima 4
- **THEN** só voltam as de relevância 4 e 5

#### Scenario: Fonte principal indisponível
- **GIVEN** a BRAPI indisponível
- **WHEN** o app pede as notícias
- **THEN** a resposta vem do feed anterior
- **AND** a cobertura informa que a fonte principal faltou

### Requirement: Agenda de resultados com estado da data
A API SHALL servir as datas de resultado dos ativos da B3 com o estado da divulgação e com a indicação de data confirmada ou estimada.

#### Scenario: Data estimada
- **GIVEN** um resultado cuja data a companhia ainda não confirmou
- **WHEN** o app pede a agenda
- **THEN** o item vem com a confirmação `estimated`

#### Scenario: Data alterada
- **GIVEN** um resultado cuja data foi remarcada
- **WHEN** o app pede a agenda
- **THEN** o item vem na data nova e informa a anterior

### Requirement: Administradores e acionistas
A API SHALL servir, por ação da B3, as negociações de administradores somadas por mês, grupo de cargo e sentido, e os maiores acionistas com o free float, com a data de referência de cada bloco.

#### Scenario: Compras e vendas do mês
- **GIVEN** uma companhia com negociações da diretoria e do conselho em um mês
- **WHEN** o app pede a leitura
- **THEN** o mês traz uma linha por grupo e sentido, com quantidade e volume

#### Scenario: Número inválido na fonte
- **GIVEN** uma negociação cujo volume não é um número
- **WHEN** a leitura é montada
- **THEN** o volume vem ausente, e não zero

### Requirement: Opções de fim de dia
A API SHALL servir, por ativo da B3 com opções, os vencimentos, a posição da volatilidade implícita na janela e a grade de séries com gregas, sempre com a data do pregão de referência.

#### Scenario: Ativo sem opções
- **GIVEN** um ativo sem séries de opções
- **WHEN** o app pede as opções
- **THEN** a lista de vencimentos vem vazia, com o motivo `no_options`

#### Scenario: Série sem volatilidade
- **GIVEN** uma série sem negócio suficiente para calcular a volatilidade implícita
- **WHEN** o app pede a grade
- **THEN** a série vem com preço e contratos em aberto, e com volatilidade e gregas ausentes

#### Scenario: Série sem negócio no pregão de referência
- **GIVEN** uma série cujo último negócio é de um pregão anterior ao de referência
- **WHEN** o app pede a grade
- **THEN** a série vem com os contratos em aberto, e com preço, ofertas, negócios e volume ausentes

#### Scenario: Vencimento que o ativo não tem
- **GIVEN** um ativo com opções
- **WHEN** o app pede a grade de uma data que não é vencimento do ativo
- **THEN** a resposta é `404` com o motivo `not_available`, sem consulta à fonte

### Requirement: Curva de juros pelos futuros
A leitura macro SHALL trazer a curva de juros prefixada a partir dos contratos futuros de DI, com a data de referência, e SHALL trazer juro real e inflação implícita só nos prazos em que houver contrato de cupom de IPCA próximo.

#### Scenario: Prazo sem cupom de IPCA
- **GIVEN** um vencimento de DI sem contrato de cupom de IPCA a até três meses
- **WHEN** o app pede a leitura macro
- **THEN** o ponto traz a taxa prefixada
- **AND** juro real e inflação implícita vêm ausentes
