# Delta: dados-de-mercado-public-and-dumps

## ADDED Requirements

### Requirement: Cotação da B3 no ritmo da fonte
A API SHALL guardar a cotação da BRAPI por ticker e SHALL alinhar o vencimento a janelas do relógio, com a duração configurada, de modo que as cotações lidas na mesma janela vençam juntas. Pedidos simultâneos pelo mesmo ticker SHALL compartilhar uma única requisição à fonte.

#### Scenario: Segundo pedido na mesma janela
- **GIVEN** o pregão aberto e 45 tickers da B3 lidos há um minuto
- **WHEN** o app pede os mesmos 45 tickers
- **THEN** nenhuma requisição vai à BRAPI
- **AND** a resposta traz a hora original de cada preço

#### Scenario: Janela vencida
- **GIVEN** 45 tickers lidos na janela anterior
- **WHEN** o app pede os mesmos tickers na janela seguinte
- **THEN** a API faz 3 requisições à BRAPI, em lotes de 20

#### Scenario: Pedidos simultâneos
- **WHEN** duas telas pedem os mesmos tickers ao mesmo tempo, com a guarda vencida
- **THEN** a BRAPI recebe as requisições de um pedido só

#### Scenario: Parte dos tickers vencida
- **GIVEN** 25 tickers pedidos, 20 dentro da guarda e 5 vencidos
- **WHEN** a API atende o pedido
- **THEN** só os 5 vencidos vão à BRAPI, em uma requisição

### Requirement: Histórico diário guardado até a abertura
A API SHALL guardar séries diárias e semanais da B3 até a próxima abertura do pregão quando o mercado está fechado, e pelo prazo configurado quando está aberto. A barra do dia SHALL vir da cotação guardada.

#### Scenario: Mesma série duas vezes à noite
- **GIVEN** o pregão fechado
- **WHEN** a série `5y` diária do mesmo ticker é pedida duas vezes com dez minutos de intervalo
- **THEN** a BRAPI recebe uma requisição

### Requirement: Estado dos mercados de fonte única
A API SHALL calcular se cada mercado (B3, Estados Unidos, câmbio e cripto) está aberto e quando muda de estado, considerando feriados, e SHALL entregar esse estado ao app. O horário do pregão SHALL vir da configuração.

#### Scenario: Feriado de bolsa
- **GIVEN** um dia útil marcado como fechado no calendário da B3
- **WHEN** o app lê o estado dos mercados às 11h
- **THEN** a B3 aparece fechada, com a próxima abertura

#### Scenario: Tolerância depois do fechamento
- **GIVEN** fechamento às 18h e tolerância de 20 minutos
- **WHEN** o estado é lido às 18h10 de um dia de pregão
- **THEN** a B3 ainda aparece aberta, para o último preço da fonte chegar

#### Scenario: Índice da B3
- **WHEN** a API classifica `^BVSP`
- **THEN** o mercado é a B3, e não o dos Estados Unidos

#### Scenario: Cripto no domingo
- **WHEN** o estado é lido num domingo
- **THEN** cripto aparece aberto e os demais mercados, fechados

### Requirement: Orçamento da BRAPI pela configuração
A API SHALL ler tetos, tamanho de lote e concorrência da BRAPI da configuração da plataforma a cada uso, mantendo o piso do plano gratuito quando o valor não puder ser lido.

#### Scenario: Teto reduzido durante o dia
- **GIVEN** 5.000 requisições enviadas no dia
- **WHEN** o administrador reduz o teto diário para 4.000
- **THEN** a requisição seguinte com chave é recusada pelo teto e a resposta vem do valor guardado, com a data original
