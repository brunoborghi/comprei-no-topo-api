# Delta: dados-de-mercado-public-and-dumps

## ADDED Requirements

### Requirement: Demonstrações anuais e trimestrais pela BRAPI
A API SHALL servir DRE, balanço e fluxo de caixa de ações da B3 por exercício e por trimestre isolado, com a data de entrega de cada período, e SHALL informar a origem.

#### Scenario: Dez exercícios
- **GIVEN** uma ação da B3 com mais de dez exercícios publicados
- **WHEN** o app pede as demonstrações anuais
- **THEN** a resposta traz os dez exercícios mais recentes, com `source` igual a `brapi`

#### Scenario: Trimestre isolado
- **GIVEN** uma ação com o terceiro trimestre publicado
- **WHEN** o app pede as demonstrações trimestrais
- **THEN** a receita do terceiro trimestre é a do trimestre, e não a acumulada do ano

#### Scenario: Banco
- **GIVEN** um banco listado
- **WHEN** o app pede as demonstrações
- **THEN** ROIC e dívida líquida sobre EBITDA vêm ausentes, com o motivo
- **AND** nenhum deles vem zero

#### Scenario: Classe sem demonstrações
- **GIVEN** um FII ou um ETF
- **WHEN** o app pede as demonstrações
- **THEN** a resposta é `404` com o motivo `not_applicable`

### Requirement: Leitura de fundo imobiliário
A API SHALL servir, por FII, os indicadores do mês, o histórico mensal de P/VP e DY, a vacância, os imóveis e a alocação, cada bloco com a sua data de referência.

#### Scenario: Fundo de tijolo
- **GIVEN** um FII com imóveis no informe trimestral
- **WHEN** o app pede a leitura do fundo
- **THEN** a resposta traz a vacância, os imóveis ordenados pelo peso na receita e a data de referência do informe

#### Scenario: Fundo de papel
- **GIVEN** um FII sem imóveis
- **WHEN** o app pede a leitura do fundo
- **THEN** a vacância vem ausente, com o motivo `no_properties`
- **AND** os indicadores e a alocação vêm preenchidos

### Requirement: Buscador de ativos no servidor
A API SHALL filtrar e ordenar ações, FIIs e Fundos Listados (FI-Infra, Fiagro, FIP e FIDC) da B3 por indicador, no servidor, com os limites recebidos em pontos percentuais, e SHALL recusar indicador fora da lista publicada.

#### Scenario: Filtro por ROE
- **GIVEN** um pedido de ações com ROE mínimo de 15
- **WHEN** a API consulta a fonte
- **THEN** só voltam ações com ROE de 15% ou mais
- **AND** o ROE de cada uma vem em pontos percentuais

#### Scenario: Indicador desconhecido
- **GIVEN** um pedido com um filtro que não está na lista
- **WHEN** a API valida o pedido
- **THEN** a resposta é `400` com a lista de indicadores aceitos

#### Scenario: Fundos Listados
- **GIVEN** um pedido com `market=fundos-listados`
- **WHEN** a API consulta a fonte
- **THEN** só voltam FI-Infra, Fiagro, FIP e FIDC, com a classe `Fundos Listados` e o tipo no lugar do setor
- **AND** sem a resposta de um dos tipos, a leitura inteira fica indisponível

#### Scenario: Indicador restrito
- **GIVEN** um ativo cujo P/L está restrito
- **WHEN** o pedido filtra por P/L
- **THEN** esse ativo não é devolvido

### Requirement: Indicadores pela BRAPI com conferência
Para ações e FIIs da B3, a API SHALL usar a BRAPI como primeira fonte dos indicadores e SHALL conferi-los com o cálculo próprio, marcando o indicador cuja diferença relativa passe de 5%.

#### Scenario: Indicador divergente
- **GIVEN** um P/L de 10 na BRAPI e de 12 no cálculo próprio
- **WHEN** o app lê os indicadores do ativo
- **THEN** o P/L devolvido é 10, com origem `brapi`
- **AND** a conferência do P/L vem marcada como divergente

#### Scenario: Indicador que a fonte não publica
- **GIVEN** um FII
- **WHEN** o app lê os indicadores
- **THEN** cap rate e FFO yield vêm ausentes

#### Scenario: Mesma ordem no perfil e na carteira
- **GIVEN** um P/L de 10 na BRAPI e de 12 no cálculo próprio
- **WHEN** o app lê o perfil do ativo ou os fundamentos da carteira
- **THEN** o P/L devolvido é 10 nas duas rotas
- **AND** na carteira a conferência do P/L vem marcada como divergente

#### Scenario: Sem fonte para o DY
- **GIVEN** uma ação sem DY na BRAPI e no cálculo próprio
- **WHEN** o app lê os fundamentos da carteira
- **THEN** o DY vem ausente, com o motivo, mesmo que uma página raspada o tenha

### Requirement: Identidade da empresa sem a raspagem
A API SHALL obter o CNPJ de uma ação, nesta ordem, dos tickers fixados, do documento conciliado com a CVM, da BRAPI e, por último, da página raspada, SHALL tratar CNPJ inválido como ausente e SHALL informar ao administrador quantas posições vieram de cada origem.

#### Scenario: Raspagem sem resposta
- **GIVEN** uma ação fora dos tickers fixados e sem documento conciliado
- **WHEN** a coleta roda sem nenhuma página raspada
- **THEN** o CNPJ vem da BRAPI

#### Scenario: Conflito com a CVM
- **GIVEN** um CNPJ da BRAPI diferente do conciliado com a CVM
- **WHEN** o app lê os indicadores do ativo
- **THEN** o CNPJ devolvido é o da CVM, com a identidade em conflito

### Requirement: Raspagem desligável uma por uma
A API SHALL permitir desligar cada raspagem de fundamentos sem afetar as outras fontes e SHALL informar a ausência como escolha, e não como falha.

#### Scenario: Uma raspagem desligada
- **GIVEN** `investidor10` em `DISABLED_MARKET_ADAPTERS`
- **WHEN** a coleta de fundamentos executa
- **THEN** nenhum pedido vai ao Investidor10 e as outras fontes são coletadas
- **AND** a resposta traz `investidor10` em `disabled` e não conta a posição como faltante por isso

#### Scenario: Nome de uma fonte que não existe mais
- **GIVEN** `investidor10` e um nome desconhecido em `market.disabledAdapters`
- **WHEN** o serviço lê a configuração
- **THEN** `investidor10` continua desligado e o nome desconhecido é ignorado, com aviso no registro
- **AND** o mesmo nome em `DISABLED_MARKET_ADAPTERS` interrompe o deploy com a lista aceita

#### Scenario: Dado gravado de uma página removida
- **GIVEN** documentos de mercado com leituras e comparações de uma página que não existe mais
- **WHEN** a coleta ou o relatório os lê
- **THEN** nada dessa página é usado nem devolvido, e a leitura não falha

### Requirement: Raspagem desligada depois da comparação
A API SHALL comparar por pelo menos 14 dias os indicadores da BRAPI com os da raspagem, sem que a raspagem alimente a resposta, e SHALL deixar de raspar depois da decisão registrada do titular.

#### Scenario: Período de comparação
- **GIVEN** a raspagem em execução durante a comparação
- **WHEN** o app lê os indicadores de um ativo
- **THEN** nenhum valor devolvido tem a raspagem como origem

#### Scenario: Relatório
- **GIVEN** 14 dias de coletas comparadas
- **WHEN** o administrador pede o relatório
- **THEN** cada indicador traz quantos pares foram comparados, a mediana da diferença e os ativos acima de 5%
