# portfolio-api-and-persistence Specification

## Purpose
Define a arquitetura em camadas da API `.NET 10`, a persistência server-side da carteira no Firestore da API (`/api/v1/portfolio/*`), os cálculos de saldo, proventos, retorno e risco, a segregação entre dados compartilhados de mercado e dados privados do investidor, e o controle de acesso (`investor` e `admin`).

## Requirements

### Requirement: Endpoints versionados semanticamente com compatibilidade retroativa
A API `.NET 10` MUST expor suas rotas agrupadas semanticamente sob `/api/v1/` (`health`, `auth`, `oauth`, `market`, `intelligence`, `portfolio`, `ai`, `admin`) e MUST manter aliases retrocompatíveis `/api/*` para os endpoints legados de saúde, autenticação, mercado e IA durante a transição dos clientes.

#### Scenario: Consulta via rota semântica v1 e alias legado
- **GIVEN** um investidor autenticado com Bearer JWT válido
- **WHEN** o cliente consulta `GET /api/v1/health` ou `GET /api/health` e `GET /api/v1/market/quotes` ou `GET /api/market/quotes`
- **THEN** ambos os caminhos retornam `200 OK` com payload compatível com `openspec/contracts/openapi.yaml` do app

#### Scenario: Isolamento de rotas de domínio na documentação OpenAPI
- **GIVEN** a API `.NET 10` em execução
- **WHEN** o documento `/openapi/v1.json` ou o sandbox `/scalar` é acessado
- **THEN** as rotas aparecem organizadas por domínio semântico (`Sistema`, `Autenticação`, `Mercado`, `Inteligência`, `Carteira`, `IA`, `Administração`)

### Requirement: Persistência server-side da carteira no Firestore da API
A API `.NET 10` MUST persistir e consultar os dados privados da carteira (`/users/{uid}/*`) exclusivamente no banco da API definido em `financialAuthority` de `openspec/contracts/firestore-contract.json` do app, impondo isolamento estrito por `uid` do token autenticado (`ownerId == uid`).

#### Scenario: Leitura do snapshot consolidado da carteira
- **GIVEN** um investidor autenticado com transações e ativos persistidos em `/users/{uid}`
- **WHEN** o cliente chama `GET /api/v1/portfolio`
- **THEN** a API retorna `200 OK` com ativos, transações, produtos customizados, alertas, overrides e metas pertencentes exclusivamente ao `uid` do token

#### Scenario: Registro de transação e reconsolidação de posição
- **GIVEN** um investidor autenticado enviando uma transação válida (Compra, Venda, Aporte, Retirada, Dividendo, Rendimento, JCP ou Taxa/Corretagem)
- **WHEN** o cliente chama `POST /api/v1/portfolio/transactions`
- **THEN** a API persiste a transação com `ownerId == uid`, reconsolida quantidade, preço médio e saldo investido do ativo correspondente e retorna `201 Created`

#### Scenario: Remoção de transação e reconsolidação
- **GIVEN** uma transação existente pertencente ao `uid` autenticado
- **WHEN** o cliente chama `DELETE /api/v1/portfolio/transactions/{id}`
- **THEN** a API remove a transação, reconsolida os ativos afetados e retorna `200 OK` com o resumo atualizado

#### Scenario: Atualização de metas de alocação por classe
- **GIVEN** um investidor autenticado enviando um mapa de metas percentuais por `AssetClass`
- **WHEN** o cliente chama `PUT /api/v1/portfolio/targets`
- **THEN** a API valida o intervalo numérico, persiste `classTargets` em `/users/{uid}` e retorna `200 OK`

### Requirement: Importação, exportação e limpeza segura da carteira via API
A API `.NET 10` MUST fornecer operações server-side para importar transações com deduplicação, exportar a carteira em formato canônico (JSON ou CSV) e zerar a carteira do investidor mediante confirmação explícita retornando backup prévio.

#### Scenario: Importação em lote com deduplicação
- **GIVEN** um lote de transações contendo itens novos e itens já existentes na carteira do investidor
- **WHEN** o cliente chama `POST /api/v1/portfolio/import`
- **THEN** a API descarta duplicatas determinísticas, persiste apenas as transações inéditas, reconsolida os ativos e retorna contagens de importados e ignorados

#### Scenario: Exportação canônica da carteira
- **GIVEN** um investidor autenticado com dados na carteira
- **WHEN** o cliente chama `GET /api/v1/portfolio/export?format=json` ou `format=csv`
- **THEN** a API retorna o snapshot completo da carteira no formato solicitado pronto para backup ou reimportação

#### Scenario: Limpeza segura da carteira com backup prévio
- **GIVEN** um investidor autenticado chamando `POST /api/v1/portfolio/reset` com `confirmPhrase: "ZERAR"`
- **WHEN** a requisição é processada
- **THEN** a API captura o snapshot completo de backup, remove todas as coleções da carteira do usuário (`assets`, `transactions`, `customProducts`, `corporateEventOverrides`) e retorna `200 OK` contendo o backup gerado e a contagem de registros removidos

#### Scenario: Recusa de limpeza sem frase de confirmação válida
- **GIVEN** uma chamada a `POST /api/v1/portfolio/reset` com `confirmPhrase` ausente ou diferente de `"ZERAR"`
- **WHEN** a requisição é validada
- **THEN** a API retorna `400 Bad Request` e nenhum dado da carteira é removido

### Requirement: Segregação entre dados compartilhados de sistema/mercado e dados privados do usuário
O sistema MUST armazenar dados públicos compartilhados de sistema e mercado nas coleções globais (`/system/config`, `/market/shared/snapshots/{snapshotKey}`, `/market/catalog/{ticker}`, `/market/financials/{ticker}`), mantendo `/users/{uid}/*` estritamente restrito aos dados pessoais da carteira do investidor.

#### Scenario: Leitura de snapshots globais compartilhados por qualquer investidor autenticado
- **GIVEN** snapshots de mercado (`macro`, `treasury`, `investor_flow`) persistidos em `/market/shared/snapshots/{snapshotKey}`
- **WHEN** qualquer investidor autenticado consulta `GET /api/v1/intelligence/macro`, `treasury` ou `investor-flow`
- **THEN** a API serve os dados compartilhados sem duplicar documentos dentro de `/users/{uid}`

#### Scenario: Bloqueio de escrita direta do cliente em coleções globais
- **GIVEN** as regras de segurança do Firestore para `/market/**` e `/system/**`
- **WHEN** um cliente autenticado tenta gravar diretamente nessas coleções via SDK cliente
- **THEN** a escrita é negada, permitindo alterações apenas por meio da API `.NET 10`

### Requirement: Recusa de operações manuais encerradas

A API MUST verificar a política `AdminInvestor` e a sessão atual antes de recusar a prévia e a confirmação de proventos, o envio de arquivos nos dois caminhos e a atualização manual de snapshots. O catálogo, os diagnósticos, as rotinas oficiais e a reconciliação pessoal mantêm seus contratos próprios.

#### Scenario: Identidade ausente ou sem autorização
- **WHEN** um cliente anterior tenta uma das cinco operações
- **THEN** sem identidade a resposta é 401 e com um investidor sem permissão é 403, sem efeitos sobre os dados

#### Scenario: Administrador autorizado
- **WHEN** uma sessão administrativa válida solicita qualquer dessas operações, mesmo com corpo inválido
- **THEN** a API responde 410 sem ler o corpo, iniciar consulta ou criar revisão, recibo ou publicação

### Requirement: Importação em lote sem truncamento de transações
A API `.NET 10` MUST aceitar grandes históricos em lotes por `POST /api/v1/portfolio/import` e MUST ler a carteira inteira ao consolidar, sem cortar em 250 transações.

#### Scenario: Importação de histórico superior a 1.000 movimentações
- **GIVEN** um histórico com 1.500 transações válidas enviado em lotes de até 400 itens
- **WHEN** o último lote é recebido
- **THEN** a API lê integralmente o histórico existente e consolida todas as posições sem erro `429` nem truncamento

### Requirement: Deduplicação segura com `externalId`, multi-moeda (`BRL`/`USD`), conversões e eventos corporativos
O motor de consolidação e importação MUST preservar ordens idênticas executadas no mesmo dia quando diferenciadas por `externalId`, respeitar a moeda original (`BRL`/`USD`), normalizar aliases de classe de ativo, interpretar conversões de ticker via `efeito_na_quantidade`, evitar saldo negativo em resgates de Renda Fixa com rendimento e aplicar splits, grupamentos e bonificações sem descartar linhas com `totalBrl == 0`.

#### Scenario: Duas compras idênticas no mesmo pregão com `externalId` distintos
- **GIVEN** duas compras do mesmo ativo, mesma data, mesma quantidade e mesmo preço com `externalId` diferentes (`inv10:8` e `inv10:11`)
- **WHEN** o lote é importado e reimportado
- **THEN** na primeira importação ambas são gravadas (somando as quantidades corretamente) e na reimportação do mesmo arquivo ambas são ignoradas como duplicatas

#### Scenario: Importação de ativo em dólar (`USD`) e aliases de classe
- **GIVEN** transações contendo `moeda = USD` (ex.: `NVDA`, `REITs`, `ETFs Internacionais`), `classe_ativo = Tesouro Direto` e `classe_ativo = Outros`
- **WHEN** a importação é consolidada
- **THEN** os ativos em dólar mantêm `currency = USD`, `Tesouro Direto` é normalizado para `Tesouro`, `REITs` para `Stocks EUA` (em `USD`) e `Outros` para `Previdência / Outros`

#### Scenario: Conversão de ticker ou incorporação (`tipo_operacao = Conversão`)
- **GIVEN** um par de lançamentos de `Conversão` onde o ticker antigo possui `efeito_na_quantidade = Saída` e o novo ticker possui `efeito_na_quantidade = Entrada`
- **WHEN** o preset mapeia e o motor consolida as movimentações
- **THEN** a linha de `Saída` é tratada como baixa (`Venda`) encerrando/reduzindo o ativo antigo e a linha de `Entrada` é tratada como aquisição (`Compra`) no novo ativo

#### Scenario: Replay de desdobramento, grupamento ou bonificação com valor zero
- **GIVEN** uma posição consolidada seguida cronologicamente por um evento corporativo (`Desdobramento`, `Grupamento` ou `Bonificação`) com `totalBrl == 0` e `fator_multiplicador` válido (`> 1` em desdobramentos ou `0 < fator < 1` em grupamentos) ou `quantidade` adicional/retirada
- **WHEN** o motor consolida as posições
- **THEN** o evento não é descartado, a quantidade é ajustada corretamente pelo fator multiplicador (ou delta de quantidade em fallback) e o custo investido (`investedBrl`) permanece preservado ajustando proporcionalmente o preço médio

#### Scenario: Resgate de Renda Fixa contendo rendimento acumulado
- **GIVEN** um ativo de Renda Fixa onde os aportes foram registrados com `quantidade = valor em R$` e `preco_unitario = 1`, seguido de um resgate cujo valor em R$ inclui rendimentos e excede o principal aplicado
- **WHEN** o motor consolida a posição
- **THEN** a quantidade consolidada é limitada a no mínimo `0` (sem gerar posição negativa) e o custo investido é zerado proporcionalmente ao encerramento da posição

### Requirement: Rentabilidade de Renda Fixa por curva contratada e PU de mercado secundário do Tesouro Direto
A API `.NET 10` MUST persistir e hidratar `yieldCurve`, calcular a rentabilidade composta diária de `Renda Fixa` e `Previdência / Outros` usando séries históricas oficiais do BCB (CDI diário SGS 12 com calendário ANBIMA e IPCA mensal SGS 433), expor saldos e rendimentos **Brutos** e **Líquidos de IR regressivo estimado** (respeitando isenção LCI/LCA/CRI/CRA), e resolver o PU de resgate do `Tesouro` via API do Tesouro Direto + fallback oficial do Tesouro Transparente (CKAN).

#### Scenario: RDB com curva `120% CDI`
- **GIVEN** um ativo de `Renda Fixa` (`RDB-EXEMPLO`) com `yieldCurve = { curveType: "pct_cdi", rateValue: 120 }` e aportes realizados em datas anteriores
- **WHEN** o motor consolida a carteira
- **THEN** o `yieldCurve` permanece persistido no Firestore e o `balanceBrl` reflete o principal ajustado pela rentabilidade composta acumulada de `120%` do CDI histórico no período (maior que o `investedBrl`)

#### Scenario: Título do Tesouro Direto com PU de mercado secundário
- **GIVEN** uma posição consolidada de `TESOURO-IPCA45` com quantidade `10` títulos
- **WHEN** o motor consolida ou reconcilia a carteira com a taxa/PU do mercado secundário disponível
- **THEN** `currentPrice` é atualizado com o PU de mercado secundário vigente e `balanceBrl` reflete `quantidade × PU`

#### Scenario: RDB pós-fixado (`100% CDI` ou `120% CDI`) com aportes e resgates históricos
- **GIVEN** um ativo de `Renda Fixa` (`RDB-EXEMPLO`, `100% CDI`) com aportes e resgates ao longo de múltiplos anos e a série histórica diária do BCB SGS 12 carregada no backend
- **WHEN** o motor consolida a posição
- **THEN** cada dia útil bancário real entre movimentações aplica o fator diário histórico correspondente do CDI (sem usar a taxa atual retroativamente e sem contar feriados nacionais), e o `PortfolioAsset` expõe `balanceBrl` (bruto), `grossProfitBrl`, `grossProfitPct`, `estimatedIrBrl`, `estimatedIrRatePct`, `netBalanceBrl`, `netProfitBrl` e `netProfitPct`

#### Scenario: Título do Tesouro Direto suspenso para compra / apenas resgate (`TESOURO-IPCA45`)
- **GIVEN** uma posição consolidada de `TESOURO-IPCA45` com quantidade `10` títulos cujo PU não consta na listagem de compra ativa ou cuja consulta direta à API do Tesouro Direto falha
- **WHEN** o motor consolida ou reconcilia a carteira
- **THEN** o serviço resolve o PU oficial de resgate a partir do dataset do Tesouro Transparente (CKAN) em cache compartilhado, atualiza `currentPrice` com o PU vigente (diferente de `avgPrice`), calcula `balanceBrl = quantidade × PU` e expõe rendimento bruto e líquido estimado

### Requirement: Consolidação fiel de Previdência Privada e ativos sem cotação em bolsa
O motor de consolidação MUST NOT congelar o preço de `Previdência / Outros` no primeiro aporte. Quando houver `yieldCurve` configurada sem `manualBalanceBrl` ativo, MUST aplicar capitalização composta global sobre todas as movimentações históricas; sem curva nem saldo manual, `balanceBrl` MUST igualar `investedBrl`. Quando `manualBalanceBrl` for informado, prevalece até ser limpo explicitamente.

#### Scenario: 24 aportes mensais de Previdência Privada (`PREV-EXEMPLO`)
- **GIVEN** 24 aportes mensais de `PREV-EXEMPLO` com `quantidade = 1` por aporte e soma total de `R$ 12.600,00`
- **WHEN** o motor consolida a posição sem curva nem saldo manual prévio
- **THEN** `investedBrl` é `R$ 12.600,00` e `balanceBrl` é `R$ 12.600,00` (jamais `24 × valor_do_primeiro_aporte`)

#### Scenario: Atualização manual de saldo atual da Previdência Privada
- **GIVEN** a posição consolidada `PREV-EXEMPLO` com `investedBrl = R$ 12.600,00`
- **WHEN** o investidor atualiza o saldo atual para `R$ 14.000,00` via `PUT /api/v1/portfolio/assets/PREV-EXEMPLO/valuation`
- **THEN** o ativo passa a refletir `balanceBrl = R$ 14.000,00` e mantém o valor atualizado após novas leituras e consolidações

#### Scenario: Previdência Privada com curva configurada e sem saldo manual
- **GIVEN** a posição `PREV-EXEMPLO` com 24 aportes mensais totalizando `R$ 12.600,00`, `yieldCurve = { curveType: "pct_cdi", rateValue: 100 }` e `manualBalanceBrl = null`
- **WHEN** o motor consolida a posição
- **THEN** `balanceBrl` reflete a capitalização composta acumulada sobre cada um dos 24 aportes conforme suas datas reais (maior que `investedBrl`), e `grossProfitBrl` / `netBalanceBrl` são calculados automaticamente

#### Scenario: Limpeza de saldo manual para reativar cálculo por curva
- **GIVEN** a posição `PREV-EXEMPLO` previamente salva com `manualBalanceBrl = 14000.00`
- **WHEN** o investidor envia `PUT /api/v1/portfolio/assets/PREV-EXEMPLO/valuation` com `yieldCurve` preenchida e `clearManualBalance: true`
- **THEN** a API limpa `manualBalanceBrl` para `null`, recalcula o saldo pela curva composta sobre as movimentações e retorna o ativo atualizado

### Requirement: Posição consolidada materializada e série histórica mensal real desde a 1ª movimentação
A API `.NET 10` MUST materializar o resumo consolidado da carteira (incluindo a curva mensal de patrimônio e capital aplicado desde o mês da primeira movimentação cadastrada até o mês atual) sempre que uma movimentação for adicionada, importada, excluída ou reconciliada (`POST /api/v1/portfolio/reconcile`).

#### Scenario: Carteira com movimentações antigas
- **GIVEN** um histórico de movimentações iniciado em `2019-03-01`
- **WHEN** a API consolida e materializa o resumo em `users/{uid}/consolidated/summary`
- **THEN** a série histórica contém pontos mensais reais a partir de `2019-03`, sem corte nos anos mais recentes

### Requirement: Cache compartilhado de proventos e busca resiliente em lotes
A API `.NET 10` MUST persistir os eventos corporativos e proventos (dividendos, JCP e rendimentos) na coleção compartilhada `market_corporate_events/{ticker}` no Firestore com validade de 24 horas, filtrar tickers não-listados (`RDB-*`, `PREV-*`, `TESOURO-*`) e executar consultas externas com concorrência controlada para evitar timeouts em carteiras com 30+ ativos.

#### Scenario: Carteira com ativos listados e não listados
- **GIVEN** um pedido com 12 tickers listados, parte deles já em `market_corporate_events`
- **WHEN** o aplicativo solicita os proventos
- **THEN** a API serve instantaneamente os tickers já cacheados e persiste os novos, obtidos de Dumps/Yahoo/Brapi

### Requirement: Cálculo de proventos pela quantidade histórica na `data-com`
O motor de proventos MUST calcular o valor recebido de cada dividendo, JCP ou rendimento multiplicando o `amountPerShare` pela quantidade do ativo efetivamente detida pelo investidor até a `exDate` (`data-com`), considerando o replay cronológico de compras, vendas, desdobramentos, grupamentos e bonificações até aquela data.

#### Scenario: Ativo comprado após uma `data-com` histórica e ampliado antes de outra
- **GIVEN** uma compra de `100` cotas de `ITUB4` em `2025-03-01` e outra de `50` cotas em `2025-08-01`
- **WHEN** a API retorna proventos com `exDate = 2025-02-01` (`R$ 0,50/ação`), `exDate = 2025-05-01` (`R$ 0,50/ação`) e `exDate = 2025-10-01` (`R$ 0,50/ação`)
- **THEN** o provento de `2025-02-01` é ignorado (`qty = 0`), o de `2025-05-01` gera `R$ 50,00` (`100 × 0,50`) e o de `2025-10-01` gera `R$ 75,00` (`150 × 0,50`)

### Requirement: Cotações ao vivo na reconciliação
A API `.NET 10` MUST aplicar cotações ao vivo de mercado aos ativos listados durante `POST /api/v1/portfolio/reconcile`.

#### Scenario: Reconciliação com ativos listados e não listados
- **GIVEN** uma carteira com ativos listados e ativos sem cotação em bolsa
- **WHEN** o investidor chama `POST /api/v1/portfolio/reconcile`
- **THEN** os ativos listados usam a cotação ao vivo e os demais mantêm o próprio método de avaliação

### Requirement: Identidade canônica de provento multi-fonte
A API `.NET 10` MUST consolidar dividendos, JCP e rendimentos de FIIs provenientes de B3, Yahoo, Brapi e CVM em um único fato econômico por `ticker`, tipo, competência mensal e valor por cota. Eventos do mesmo pagamento MUST NOT permanecer duplicados só porque a `exDate` ou a fonte diferem em um dia ou um mês.

#### Scenario: FII com rendimento mensal publicado por B3 e CVM
- **GIVEN** `HGRU11` com rendimento de competência `2026-06` presente na B3 com `exDate` de fim de mês e na CVM com `exDate` de referência deslocada
- **WHEN** a API sincroniza ou consulta os eventos corporativos do ticker
- **THEN** o cache `market_corporate_events/HGRU11` contém um único evento daquela competência, com a fonte oficial B3 prevalecendo quando disponível

#### Scenario: Duas fontes com a mesma exDate e valores arredondados diferentes
- **GIVEN** o mesmo dividendo de `PETR4` retornado pela B3 e pelo Yahoo com `amountPerShare` diferindo apenas no arredondamento
- **WHEN** o merge de eventos é persistido
- **THEN** um único evento é mantido e o valor por cota da B3 é o utilizado no cálculo

### Requirement: Ledger e TWR consomem a mesma série deduplicada de proventos
O motor de consolidação MUST usar a série canônica de proventos, já deduplicada por competência, tanto no ledger `dividendsSummary` quanto no cálculo de `totalDividendsBrl` e `profitabilityPct` de cada ativo listado e de cada classe listada.

#### Scenario: Rendimento de FII duplicado nas fontes não infla TWR nem ledger
- **GIVEN** `VISC11` com dois eventos brutos da mesma competência mensal e posição histórica de `100` cotas
- **WHEN** a carteira é reconciliada
- **THEN** o ledger registra um único pagamento daquela competência e o TWR do ativo e da classe `FIIs` incorpora esse rendimento uma única vez

### Requirement: Status Pago e A Receber preservado no resumo consolidado
O resumo `dividendsSummary.entries` MUST expor `status` `Pago` quando a data de pagamento for menor ou igual à data de corte e `A Receber` quando a data de pagamento for posterior. Totais de renda recebida MUST NOT incluir lançamentos `A Receber`.

#### Scenario: Dividendo de PETR4 com pagamento futuro
- **GIVEN** um evento de `PETR4` com `paymentDate` posterior à data de reconciliação e quantidade histórica elegível
- **WHEN** o BFF materializa `consolidated/summary`
- **THEN** o lançamento aparece com `status = A Receber`, entra em `upcomingTotalBrl` e fica de fora dos totais de renda já recebida

### Requirement: Paridade de Rentabilidade das classes listadas após reconciliação
Após `POST /api/v1/portfolio/reconcile`, `classSummaries[].profitabilityPct` das classes listadas (`FIIs`, `Ações BR`, `Stocks EUA`, `BDRs`, `Cripto`) MUST refletir o TWR da classe com proventos canônicos, fechamentos mensais e, quando aplicável, PTAX. A `variationPct` da classe permanece o retorno simples sobre o custo remanescente.

#### Scenario: Classe FIIs da carteira real após correção de proventos
- **GIVEN** a carteira real com posições de FIIs e série canônica de rendimentos mensais sem duplicata
- **WHEN** a API reconcilia a carteira
- **THEN** `classSummaries` de `FIIs` expõe `variationPct` próxima da variação de preço sobre o custo e `profitabilityPct` distinta, alinhada ao TWR da classe e sem o salto causado por rendimento contado duas vezes

### Requirement: Notícias paginadas no endpoint de mercado
`GET /api/market/news` e o alias `/api/v1/market/news` MUST aceitar `page` e `limit` além de `tickers`. A resposta MUST incluir `items`, `page`, `limit`, `total`, `cached` e `fetchedAt`. O teto fixo de 28 itens MUST deixar de ser o único recorte. A busca MUST considerar mais do que os 3 primeiros tickers da carteira, até o limite seguro já usado para quotes. `total` MUST ser o tamanho do feed deduplicado, não o tamanho da página.

#### Scenario: Segunda página de notícias
- **GIVEN** o feed deduplicado tem 45 itens
- **WHEN** o cliente chama `GET /api/market/news?page=2&limit=10`
- **THEN** a API retorna os itens 11 a 20, `total = 45` e `page = 2`

### Requirement: Endpoint autenticado de calendário de mercado
A API MUST expor `GET /api/market/calendar` (e alias v1) autenticado, com filtros `from`, `to`, `tickers`, `category`, `page` e `limit`. Os itens MUST incluir data, título, categoria e ticker quando houver. Eventos macro sem ticker MUST ser retornados mesmo com filtro de carteira, salvo `portfolioOnly` estrito documentado. A resposta MUST incluir Copom, Fed, balanços e datas-com quando essas origens tiverem eventos no intervalo.

#### Scenario: Calendário da carteira no mês corrente
- **GIVEN** um investidor autenticado com `WEGE3` na carteira
- **WHEN** o cliente chama `GET /api/market/calendar?tickers=WEGE3&from=2026-12-01&to=2026-12-31`
- **THEN** a resposta inclui eventos de `WEGE3` no intervalo e os eventos macro do mesmo período
- **AND** um cliente sem Bearer recebe `401`

#### Scenario: Calendário com mais de uma origem
- **GIVEN** o intervalo pedido contém reunião do Copom, evento do Fed, balanço e data-com
- **WHEN** o cliente autenticado consulta o calendário sem filtro de categoria
- **THEN** a resposta inclui as quatro origens

### Requirement: Focus com horizontes 2028 e 2029
`GET /api/market/macro` MUST devolver, para cada indicador Focus, os anos 2026, 2027, 2028 e 2029 quando a fonte oficial publicar esses horizontes.

#### Scenario: Macro com quatro anos
- **GIVEN** o Boletim Focus publica medianas de IPCA, Selic, PIB e Câmbio para 2028 e 2029
- **WHEN** o cliente autenticado consulta `GET /api/market/macro`
- **THEN** cada um desses indicadores inclui `y2028` e `y2029` além de 2026 e 2027

### Requirement: Diagnóstico administrativo de proventos por fonte
A API `.NET 10` MUST expor, só para `admin`, a consulta de um ticker listado brasileiro com o resultado ao vivo de B3, Yahoo, Brapi e CVM quando aplicável, o overlay de dump e o documento atual do cache compartilhado. A consulta MUST NOT gravar o cache. Cada fonte MUST informar status, tempo, quantidade de eventos, cobertura de `paymentDate` e último `exDate`.

#### Scenario: Admin consulta PETR4 com B3 indisponível
- **GIVEN** um administrador autenticado e a B3 sem resposta útil para `PETR4`
- **WHEN** um cliente compatível chama `GET /api/v1/admin/market/dividends/PETR4/sources`
- **THEN** a resposta identifica a falha da B3 com o tempo decorrido, a série Yahoo sem `paymentDate` quando for o caso, e o cache gravado, sem alterar o documento compartilhado

#### Scenario: Investidor comum não acessa o diagnóstico
- **GIVEN** um investidor autenticado com `isAdmin: false`
- **WHEN** ele chama a rota administrativa de diagnóstico de proventos
- **THEN** a API responde `403 Forbidden` e nenhum fetch de fonte nem leitura privilegiada do cache é executado

### Requirement: Preservação de escolhas anteriores

O servidor MUST preservar o histórico de escolhas, revisões e recibos existentes, sem expor uma nova via de publicação manual.

#### Scenario: Cliente sem o painel antigo
- **WHEN** o cliente acessa o extrato e a carteira
- **THEN** continuam disponíveis proventos e ajustes pessoais sem recálculo administrativo automático

### Requirement: Sync oficial só substitui conciliação quando a B3 traz paymentDate
Quando há uma escolha administrativa histórica, `POST /api/v1/admin/market/sync-official` MUST substituir a janela daquele ticker somente se a B3 devolver proventos com `paymentDate`. Se a B3 falhar, voltar vazia ou sem `paymentDate`, o cache conciliado MUST permanecer e o fallback Yahoo/Brapi MUST NOT regravar essa janela.

#### Scenario: Sync preserva a escolha do admin quando a B3 falha
- **GIVEN** o cache de `PETR4` gravado pelo admin a partir de uma fonte com `paymentDate`
- **WHEN** o sync oficial executa e a B3 não devolve proventos com `paymentDate`
- **THEN** o documento compartilhado de `PETR4` permanece o da conciliação administrativa

#### Scenario: Sync substitui a janela quando a B3 oficial responde
- **GIVEN** o cache de `PETR4` gravado pelo admin
- **WHEN** o sync oficial obtém da B3 proventos com `paymentDate`
- **THEN** a janela até o presente é atualizada com a série oficial, preservando o histórico anterior

### Requirement: Contrato BFF segregado por classe de ativo (`displayProfile` e capacidades explícitas)
A API `.NET 10` MUST incluir em cada ativo de carteira um objeto `displayProfile` com o identificador do perfil (`equities_br`, `fii`, `equities_intl`, `etf`, `fixed_income`, `treasury`, `crypto`), flags booleanas de capacidades (`hasUnitPrice`, `hasQuantity`, `hasAvgPrice`, `hasDailyChange`, `hasGrossAndNetYield`, `hasScore`, `hasValuation`, `hasMultiples`, `hasDividends`, `hasAiAnalysis`, `hasLiveChart`) e a lista ordenada `tabs`, evitando inferências no cliente.

#### Scenario: Ativo de Renda Fixa ou Previdência / Outros
- **WHEN** a API serializa um ativo de classe `Renda Fixa` ou `Previdência / Outros`
- **THEN** `displayProfile.profileKind` MUST ser `"fixed_income"`, `hasUnitPrice`, `hasQuantity`, `hasAvgPrice`, `hasDailyChange`, `hasScore`, `hasValuation`, `hasMultiples`, `hasDividends` e `hasAiAnalysis` MUST ser `false`, `hasGrossAndNetYield` MUST ser `true`, e `tabs` MUST conter apenas `["statement"]`

#### Scenario: Ativo de Tesouro Direto
- **WHEN** a API serializa um ativo de classe `Tesouro`
- **THEN** `displayProfile.profileKind` MUST ser `"treasury"`, `hasUnitPrice`, `hasQuantity`, `hasAvgPrice` e `hasGrossAndNetYield` MUST ser `true`, `hasDailyChange`, `hasScore`, `hasValuation`, `hasMultiples`, `hasDividends` e `hasAiAnalysis` MUST ser `false`, e `tabs` MUST conter apenas `["statement"]`

#### Scenario: Ativo de ETF ou Cripto
- **WHEN** a API serializa um ativo de classe `ETFs` ou `Cripto`
- **THEN** `displayProfile.profileKind` MUST ser `"etf"` ou `"crypto"`, `hasScore`, `hasValuation`, `hasMultiples` e `hasAiAnalysis` MUST ser `false`, `hasUnitPrice`, `hasQuantity`, `hasAvgPrice`, `hasDailyChange` e `hasLiveChart` MUST ser `true`, `tabs` de `etf` MUST ser `["dividends_statement"]` e `tabs` de `crypto` MUST ser `["statement"]`

#### Scenario: Ativo de Ações BR, FIIs, Stocks EUA ou BDRs
- **WHEN** a API serializa um ativo de `Ações BR`, `FIIs`, `Stocks EUA` ou `BDRs`
- **THEN** `displayProfile.profileKind` MUST ser `"equities_br"`, `"fii"` ou `"equities_intl"` com `hasUnitPrice`, `hasQuantity`, `hasAvgPrice`, `hasDailyChange`, `hasScore`, `hasValuation`, `hasMultiples`, `hasDividends`, `hasAiAnalysis` e `hasLiveChart` iguais a `true`

### Requirement: Separação estrita de moeda nativa vs BRL para ativos em USD
O motor de consolidação e o contrato `PortfolioAsset` MUST separar rigorosamente os valores em moeda nativa (`currency`, `avgPrice`, `currentPrice`, `investedNative`, `balanceNative`) dos valores consolidados em reais (`investedBrl`, `balanceBrl`, `fxRate`), convertendo compras em `USD` para `BRL` no cálculo de `investedBrl` de modo que `profitPct` reflita o retorno real sem distorção cambial.

#### Scenario: Stock EUA (`ACME`) com compras em USD e cotação atual em USD
- **GIVEN** compras de `100` ações de `ACME` (`assetClass = Stocks EUA`, `currency = USD`) ao preço médio de `US$ 8,00` (`investedNative = 800.00 USD`) e cotação atual de `US$ 12,00` com câmbio `USDBRL = 5.00`
- **WHEN** o motor consolida e reconcilia a posição
- **THEN** `avgPrice` MUST ser `8.00` (USD), `currentPrice` MUST ser `12.00` (USD), `balanceNative` MUST ser `1200.00` (USD), `balanceBrl` MUST ser `6000.00` (BRL), `investedBrl` MUST refletir o custo convertido em BRL (jamais `800.00`), e o retorno percentual MUST refletir a valorização real (não `+650,00%`)

### Requirement: Exposição de variação diária (`dailyChangePct`) no contrato `PortfolioAsset`
A API `.NET 10` MUST preencher e retornar `dailyChangePct` no `PortfolioAsset` para ativos listados durante a reconciliação e enriquecimento de cotações ao vivo, mantendo-o `null` para classes sem negociação intradiária (`Renda Fixa`, `Previdência / Outros`, `Tesouro`).

#### Scenario: Reconciliação de ativo listado com variação do pregão
- **GIVEN** um ativo listado (`Ações BR`, `FIIs`, `Stocks EUA`, `BDRs`, `ETFs` ou `Cripto`) cuja cotação ao vivo reporta variação diária de `-2.60%`
- **WHEN** a API reconcilia ou retorna o snapshot da carteira
- **THEN** `dailyChangePct` MUST ser `-2.60` no ativo correspondente

### Requirement: Separação de Variação (`variationPct`) e Rentabilidade TWR (`profitabilityPct`) por ativo
A API `.NET 10` MUST calcular e expor em cada `PortfolioAsset` tanto a **Variação** (`variationPct`, retorno simples sobre o custo dos lotes remanescentes) quanto a **Rentabilidade acumulada** (`profitabilityPct`, calculada via Método da Cota / TWR para Renda Fixa, Previdência com curva e Tesouro Direto, e Total Return Modified Dietz + proventos para Renda Variável e Cripto), acompanhados de `totalDividendsBrl` e `profitabilityMethod`.

#### Scenario: RDB pós-fixado com aportes e resgates frequentes ao longo de anos
- **GIVEN** um ativo de `Renda Fixa` (`RDB-EXEMPLO`, `100% CDI`) com aportes e resgates ao longo de 4 anos e série diária do BCB SGS 12 disponível
- **WHEN** o motor consolida a posição
- **THEN** `variationPct` reflete o retorno sobre o custo dos lotes remanescentes (ex.: ~`+3%`), enquanto `profitabilityPct` reflete a rentabilidade acumulada da cota diária TWR em todos os dias úteis com saldo `> 0` (ex.: ~`+40%`), sem ser distorcida pelos aportes ou resgates

#### Scenario: Ativo de Renda Variável com proventos recebidos e vendas parciais
- **GIVEN** uma posição de `Ações BR` ou `FIIs` com compras, vendas parciais e transações de `Dividendo`/`Rendimento`/`JCP`
- **WHEN** o motor consolida a posição
- **THEN** `variationPct` reflete `(balanceBrl - investedBrl) / investedBrl * 100` e `profitabilityPct` inclui os proventos recebidos e o resultado realizado via Total Return (Modified Dietz), com `totalDividendsBrl` preenchido

#### Scenario: Título do Tesouro Direto com série histórica de PU (CKAN)
- **GIVEN** uma posição de `TESOURO-IPCA45` com histórico de compras e a série histórica de PU do Tesouro Transparente disponível
- **WHEN** o motor consolida a posição
- **THEN** `profitabilityPct` é calculado pelo Método da Cota (TWR) sobre os subperíodos entre movimentações usando os PUs históricos correspondentes

### Requirement: Rentabilidade consolidada por classe (`classSummaries`) e série mensal Carteira TWR vs CDI
A API `.NET 10` MUST materializar em `PortfolioConsolidatedSummary` os campos `totalVariationPct`, `totalProfitabilityPct`, `classSummaries` (agregando `balanceBrl`, `investedBrl`, `weightPct`, `variationPct` e `profitabilityPct` por `AssetClass`) e `monthlyProfitability` (série mensal desde a 1ª movimentação com `portfolioTwrPct` e `cdiTwrPct` acumulados).

#### Scenario: Resumo consolidado com classes de Renda Fixa e Renda Variável
- **GIVEN** uma carteira contendo ativos em `Renda Fixa`, `Ações BR` e `FIIs` desde 2021
- **WHEN** a API materializa `consolidated/summary`
- **THEN** `classSummaries` contém uma entrada por classe com `variationPct` e `profitabilityPct` distintos, e `monthlyProfitability` contém pontos mensais comparando a rentabilidade TWR acumulada da carteira com o CDI histórico acumulado no mesmo período

### Requirement: Série histórica oficial de câmbio USD/BRL via BCB PTAX (`SGS 1`)
A API `.NET 10` MUST obter e cachear a série histórica oficial da taxa de câmbio USD/BRL do Banco Central (PTAX `bcdata.sgs.1`) e utilizá-la como fonte primária de câmbio histórico mensal no cálculo de Rentabilidade TWR em reais de ativos em `USD` (`Stocks EUA`), com fallback para `USDBRL=X` caso o BCB esteja indisponível.

#### Scenario: Cálculo de TWR em BRL para Stock EUA usando PTAX oficial do BCB
- **GIVEN** uma posição de `GOOG` (`currency = USD`) comprada em 2022 e a série histórica da PTAX BCB (`SGS 1`) disponível
- **WHEN** o motor reconcilia a carteira
- **THEN** o TWR em BRL utiliza o fechamento mensal oficial da PTAX BCB para cada mês desde a compra até o mês atual sem depender de `USDBRL=X` do Yahoo

### Requirement: Coleta oficial e gratuita de proventos B3 (Ações e FIIs) com cache em `market_corporate_events`
A API `.NET 10` MUST consultar os endpoints públicos oficiais da B3 para dividendos, JCP e rendimentos de FIIs como fonte primária de eventos corporativos de ativos B3 (mesclando com Yahoo/Brapi/Dumps sem duplicar), persistindo os eventos consolidados em `market_corporate_events/{ticker}` no Firestore compartilhado.

#### Scenario: FII B3 (`HGRU11`) com rendimentos mensais omitidos pelo Yahoo
- **GIVEN** o ticker `HGRU11` (`FIIs`) cujos proventos mensais não constam no Yahoo Finance nem no Brapi Free
- **WHEN** a API sincroniza ou consulta eventos corporativos para `HGRU11`
- **THEN** os rendimentos mensais oficiais da B3 (com `exDate`, `paymentDate` e `amountPerShare`) são retornados, persistidos em `market_corporate_events/HGRU11` e contabilizados no `totalDividendsBrl` e `profitabilityPct` (TWR)

### Requirement: Fechamentos mensais oficiais B3 via COTAHIST persistidos em `market_monthly_closes`
A API `.NET 10` MUST suportar o parsing em stream dos arquivos oficiais **B3 COTAHIST** (`COTAHIST_A{ANO}.ZIP` / `COTAHIST_D{DATA}.ZIP`) para extrair o preço de fechamento mensal oficial de tickers B3 (Ações, FIIs, BDRs, ETFs), persistindo-os na coleção global `market_monthly_closes/{ticker}` no Firestore compartilhado para consumo instantâneo pelo motor de Rentabilidade TWR.

#### Scenario: Parsing de arquivo COTAHIST da B3 para fechamentos mensais
- **GIVEN** registros de pregão no layout posicional oficial COTAHIST da B3 contendo `HGRU11` e `PETR4` em múltiplos dias do mês
- **WHEN** o parser processa o arquivo em stream
- **THEN** apenas o preço de fechamento do último pregão de cada mês (`yyyy-MM`) é retido por ticker e salvo em `market_monthly_closes/{ticker}`

### Requirement: Sincronização administrativa de dados oficiais (`POST /api/v1/admin/market/sync-official`)
A API `.NET 10` MUST expor o endpoint `POST /api/v1/admin/market/sync-official` restrito a usuários `admin` (ou token de automação configurado) para sincronizar PTAX BCB, Proventos B3 e Fechamentos COTAHIST no Firestore `/market/*` de forma assíncrona ao clique de reconciliação do usuário.

#### Scenario: Execução de sincronização oficial por administrador
- **GIVEN** uma requisição autenticada com role `admin` para `POST /api/v1/admin/market/sync-official` informando uma lista de tickers B3 e anos COTAHIST
- **WHEN** a sincronização é executada
- **THEN** a API atualiza PTAX BCB, grava proventos B3 em `market_corporate_events/{ticker}` e fechamentos mensais em `market_monthly_closes/{ticker}`, retornando um resumo com a contagem de registros atualizados

### Requirement: Completude do livro e consistência das posições
Uma operação integral SHALL recusar insumos truncados ou revisões incompatíveis antes de produzir qualquer efeito definitivo.

#### Scenario: Há 5001 movimentos e o mais antigo determina o custo de uma posição
- **WHEN** há 5001 movimentos e o mais antigo determina o custo de uma posição
- **THEN** o cálculo completo inclui todos uma vez ou é bloqueado com motivo e sem sobrescrever a projeção

#### Scenario: Ocorre venda ou exclusão enquanto uma leitura paginada está em andamento
- **WHEN** ocorre venda ou exclusão enquanto uma leitura paginada está em andamento
- **THEN** a leitura reinicia ou acusa conflito e nenhum resumo de outra revisão é exibido como atual

#### Scenario: Resumo antigo depois de excluir
- **WHEN** um movimento é removido e o recálculo falha após a exclusão
- **THEN** os leitores detectam diferença entre revisão do livro e da projeção e não mostram o saldo antigo como confirmado

### Requirement: Tentativas de gravação e confirmação recuperável
O servidor SHALL distinguir tentativa, lançamento confirmado e atualização de projeção, garantindo um único efeito financeiro por chave válida e conta.

#### Scenario: Duas solicitações concorrentes têm a mesma chave e carga e a primeira resposta se perde
- **WHEN** duas solicitações concorrentes têm a mesma chave e carga e a primeira resposta se perde
- **THEN** há exatamente um lançamento identificável e a consulta retorna o mesmo recibo mesmo após reinício

#### Scenario: A chave é reutilizada com conteúdo distinto ou em outra conta
- **WHEN** a chave é reutilizada com conteúdo distinto ou em outra conta
- **THEN** conteúdo divergente gera conflito e outra conta não acessa o estado da primeira

### Requirement: Recuperação de fechamentos diários
A API SHALL conservar fechamentos diários válidos por símbolo, data e moeda no armazenamento compartilhado sem identificar carteiras.

#### Scenario: Reinício com fonte indisponível
- **WHEN** outro processo consolida a carteira após uma gravação bem-sucedida e a fonte de mercado não responde
- **THEN** recuperar os fechamentos persistidos antes da janela de consulta externa e preservar a referência privada
- **AND** converter preços em dólar somente com PTAX aplicável

#### Scenario: Cobertura desigual entre ativos
- **WHEN** um ativo já tem preço mais recente que outro
- **THEN** calcular o corte por ativo, excluir o dia em curso e preservar preços conhecidos
- **AND** restaurar a série persistida inclusive para ativos fora do limite da consulta externa

### Requirement: Leitura gerencial por indicador
A API SHALL publicar cada indicador utilizável com sua qualidade, independentemente da paridade com uma plataforma externa. Estimativas gerenciais SHALL preservar o histórico e os critérios fiscais.

#### Scenario: Atraso na publicação dos índices
- **WHEN** o último CDI está disponível há até sete dias corridos e falta a taxa de um dia útil posterior
- **THEN** identificar a estimativa gerencial e distinguir datas ausentes de produtos afetados
- **AND** manter a série observada do índice sem preenchimento artificial

#### Scenario: Duas fontes de pagamentos ou conversões
- **WHEN** a referência privada corresponde ao titular e ao histórico
- **THEN** comparar pagamentos na janela sem duplicar recebimentos e aplicar somente pares de conversão explícitos e válidos no cenário diário
- **AND** preservar as movimentações originais e o livro oficial

### Requirement: Seleção gerencial e referência privada
A API SHALL preferir o TWR diário em primaryManagement e oferecer Modified Dietz de controle com o mesmo escopo, sem alterar os retornos canônicos.

#### Scenario: Seleção de método por revisão
- **WHEN** a revisão contém dailyTwr
- **THEN** indicar dailyTwr como série gerencial principal e disponibilizar retorno mensal e acumulado de ambos os métodos
- **AND** não trocar de método automaticamente em mês sem exposição ou base válida

#### Scenario: Revisão anterior
- **WHEN** só existe managementScope
- **THEN** indicar o escopo legado sem RDB e omitir a comparação indisponível ou retorná-la nula

#### Scenario: Substituição exclusiva de pagamentos
- **WHEN** titular e histórico até o corte correspondem ao manifesto validado
- **THEN** usar exclusivamente os pagamentos de referência na janela inclusiva e preservar o livro oficial fora dela e nos demais cálculos
- **AND** invalidar o conjunto privado após edição ou exclusão coberta e preservar sua aplicação em lançamentos posteriores

### Requirement: Cotização gerencial diária com RDB
A API SHALL preservar o Modified Dietz existente e oferecer dailyTwr como série opcional da mesma revisão com controle Dietz de escopo idêntico.

#### Scenario: Carteira com marcações diárias
- **WHEN** há histórico diário configurado e movimentos ativos compatíveis
- **THEN** calcular a partir de cota inicial um, incorporar proventos pagos uma vez, emitir cotas por compras e resgatar por vendas
- **AND** identificar método, escopo, origem dos fluxos RDB, estimativas, impedimentos e mês parcial

#### Scenario: Saldos iniciais do Investidor 10
- **WHEN** existe saldo de referência de um RDB importado para o titular, produto e dia
- **THEN** aplicar o saldo apenas no dia indicado sem retroagir ou criar fluxo externo
- **AND** manter a conferência com o Nubank separada do cenário gerencial

#### Scenario: Compatibilidade e lacunas
- **WHEN** não há arquivo diário configurado ou a revisão é anterior à funcionalidade
- **THEN** aceitar ausência de dailyTwr e preservar managementScope sem RDB
- **AND** quando uma série diária contém impedimento de base não encadear o acumulado pela lacuna

### Requirement: Recuperação autônoma de transferências admitidas
A API SHALL retomar transferências admitidas sem depender de nova visita do titular e SHALL preservar titular, revisão, idempotência, cursor e integridade da cópia.

#### Scenario: Encerramento físico e ausência do cliente
- **WHEN** o processo termina após o commit do lote 25 de clearing ou restoring e o cliente não retorna
- **THEN** o executor recupera o progresso persistido, conclui a fase uma única vez e registra os tempos de detecção e conclusão

#### Scenario: Dois executores e um cliente repetem a mesma operação
- **WHEN** dois executores e o cliente tentam avançar o mesmo cursor ou um executor antigo retorna depois de perder a posse
- **THEN** apenas a transição válida é confirmada e o replay não duplica documentos, recibos ou revisões

#### Scenario: Prévia abandonada ou cópia inconsistente
- **WHEN** não existe autorização persistida para iniciar limpeza ou há divergência de titular, selo, revisão ou parte
- **THEN** não se inicia nova exclusão e o estado permanece diagnosticável, com contenção de operações parciais

### Requirement: Janela efetiva de restauração e descarte seguro
O serviço SHALL garantir a janela de recuperação autorizada após a limpeza e impedir descarte concorrente com uso da cópia.

#### Scenario: Vencimento durante limpeza
- **WHEN** o prazo de admissão expira antes de uma limpeza autorizada terminar
- **THEN** ao concluir a limpeza existe uma janela útil integral conforme política aprovada e os dados continuam verificáveis

#### Scenario: Disputa entre expiração e restauração
- **WHEN** restauração e descarte disputam a mesma cópia no limite de validade
- **THEN** somente uma decisão válida prevalece e nenhuma parte necessária à transferência admitida é removida

#### Scenario: Descarte interrompido
- **WHEN** o executor reinicia após remover parte de uma cópia vencida e elegível
- **THEN** retoma a exclusão sem atingir outra conta, confirma ausência de partes órfãs e registra o resultado sem dados financeiros

### Requirement: Visibilidade e reconciliação do livro segmentado
Todos os consumidores SHALL impedir acesso a saldos parciais e validar a publicação completa antes de liberar a revisão.

#### Scenario: Acesso simultâneo durante transferência
- **WHEN** titular, outra conta, cliente legado ou serviço privilegiado consulta ou tenta modificar o livro durante a transferência
- **THEN** nenhuma superfície revela ou publica dados parciais e a outra conta continua isolada

#### Scenario: Recuperação de carteira grande
- **WHEN** a massa de 20.000 compras TEST3 é restaurada após falhas
- **THEN** os 20.000 registros, identificadores, posições, época, projeções e R$ 200.000 são reconciliados sem divergência, com uma única publicação por fase

#### Scenario: Importação interrompida e edição posterior
- **WHEN** uma confirmação de lote se perde e a revisão é alterada por outra sessão
- **THEN** o cliente recupera o recibo quando aplicável e recusa continuação incompatível sem sobrescrever a gravação posterior

### Requirement: Comparação gerencial com cobertura parcial
A leitura de uma revisão autorizada SHALL disponibilizar o recorte mensal calculável quando faltar a taxa geral e houver memória compatível, mantendo a revisão, as exclusões e a qualidade identificáveis.

#### Scenario: Parte dos instrumentos sem preço
- **WHEN** uma competência sem taxa integral contém instrumentos calculáveis e outros com lacunas
- **THEN** a API publica a razão entre a soma dos resultados e a soma das bases elegíveis, a contagem de estimados e os motivos de exclusão, sem projetar o recorte no acumulado ou no resultado fiscal

#### Scenario: Nenhuma base positiva
- **WHEN** a competência não tem instrumento com resultado e base válida
- **THEN** a taxa do recorte fica ausente e a API conserva as exclusões conhecidas

#### Scenario: Revisão anterior e estimativa na abertura
- **WHEN** o titular consulta a revisão anterior disponível de um relatório Modified Dietz mensal com qualidade v1, abertura estimada e fechamento observado
- **THEN** o recorte identifica a revisão selecionada, conta a estimativa de abertura e preserva o resumo persistido e a revisão atual

#### Scenario: Alcance da leitura parcial
- **WHEN** a API responde ao GET da carteira com recorte gerencial
- **THEN** os contadores abrangem somente as séries de instrumentos representadas naquela competência, a resposta é privada e sem cache e as bases do risco, FIRE, exportação e tributos permanecem separadas

#### Scenario: Memória ausente ou série completa
- **WHEN** falta relatório compatível ou todas as competências têm retorno geral
- **THEN** o campo opcional managementComparison fica ausente, sem alterar a leitura normal

#### Scenario: Falha de autorização ou de revisão
- **WHEN** a sessão não está autorizada, a revisão pedida inexiste ou a carteira está em transferência
- **THEN** a leitura gerencial não contorna a recusa da leitura integral

### Requirement: Conferência limitada da transferência autorizada
Antes de publicar a nova revisão a API SHALL confrontar os registros com a cópia verificada na mesma transação e rejeitar excesso, ausência ou divergência de conteúdo.

#### Scenario: Documento posterior ao último identificador
- **WHEN** o livro contém as movimentações esperadas e uma linha adicional após o último ID da cópia
- **THEN** a consulta interna limitada à contagem verificada mais uma detecta o excesso, conserva o bloqueio e impede publicar a revisão

#### Scenario: Contagem igual e conteúdo diferente
- **WHEN** uma movimentação muda sem alterar a contagem
- **THEN** a comparação de conteúdo impede a conclusão e a paginação pública permanece inalterada

### Requirement: Disponibilidade parcial por domínio
A API SHALL conservar itens independentes que passaram nas validações do domínio e explicitar a cobertura incompleta.

#### Scenario: Continuação contraditória do catálogo
- **WHEN** a fonte declara outra página após consumir o total informado
- **THEN** os itens válidos continuam disponíveis em resposta parcial, sem anunciar outra página ou fixar o total inconsistente

#### Scenario: Câmbio não finito no FIRE
- **WHEN** existe um pagamento válido e outro que exige uma conversão com taxa infinita
- **THEN** o pagamento válido permanece no cálculo, o outro é contado como pendência e a cobertura é incompleta

### Requirement: Evidência oficial suficiente por fato
O serviço SHALL admitir uma fonte oficial competente por fato quando a revisão, a identidade e o período forem verificáveis, distinguindo fatos públicos de créditos individuais.

#### Scenario: Informe vigente sem consenso de calendários comerciais
- **WHEN** o evento tem informe vigente do emissor ou administrador, identificação inequívoca, prazo fechado e fechamento válido
- **THEN** a ausência de concordância de agregadores comerciais não impede o cálculo gerencial, permanecendo as verificações de posição, direitos, parcelas e valores

#### Scenario: Documento sem evidência de crédito ou de mês vazio
- **WHEN** o documento comprova apenas o evento anunciado ou falta uma declaração de ausência de distribuição
- **THEN** a API não atesta crédito individual, custo fiscal ou rendimento zero por inferência

#### Scenario: Reimportação com novos IDs locais
- **WHEN** as mesmas negociações com chaves externas estáveis são reimportadas com IDs locais diferentes
- **THEN** a ordem de cálculo por data, prioridade e chave da origem preserva os percentuais e a revisão mensal sem ajuste de tolerância

### Requirement: Conciliação documental de renda fixa doméstica
A API SHALL segregar contratos e rejeitar vínculos monetários incompatíveis na conferência de renda fixa doméstica e Tesouro.

#### Scenario: Dois CDBs da mesma instituição
- **WHEN** um contrato é encerrado e outro tem resgate parcial
- **THEN** os saldos documentais permanecem separados, sem quantidade de custódia imputada ou indicação de imposto mensal a pagar

#### Scenario: Moeda incompatível
- **WHEN** a operação de renda fixa doméstica está em moeda diferente de BRL
- **THEN** a conferência não informa conciliação bem-sucedida ignorando a comparação monetária

### Requirement: Rentabilidade mensal gerencial com escopo reduzido
A API SHALL permitir comparação mensal do subconjunto elegível sem exigir informes por exercício, comprovante individual da fração de IRDM11 ou comprovante cambial quando existir PTAX aplicável.

#### Scenario: RDB com retorno disponível ou lacuna
- **WHEN** uma série RDB ou RDB- com sufixo participa de um mês sem taxa integral
- **THEN** managementComparison conta uma exclusão rdb_deferred por série, sem incluir seu resultado ou capital e sem alterar o relatório original

#### Scenario: Evidência oficial disponível
- **WHEN** há PTAX de venda aplicável à negociação importada em USD ou termos oficiais da fração de IRDM11
- **THEN** a evidência gerencial pode ser usada sem comprovante individual, mantendo a estimativa distinta de custo efetivo ou crédito confirmado e preservando lacunas de preço e de base

#### Scenario: Nenhum instrumento elegível
- **WHEN** o capital elegível do mês é nulo ou inexistente
- **THEN** subsetReturnPct permanece nulo e os motivos são informados sem gerar taxa integral ou acumulada

### Requirement: Série integral gerencial sem RDB
A API SHALL publicar em consolidatedSummary.returns.managementScope uma série independente de escopo portfolio_ex_rdb com managementOnly verdadeiro, ligada à revisão do relatório. Os resultados observados, o recorte parcial anterior e a apuração fiscal permanecem separados.

#### Scenario: Carteira com RDB e instrumentos elegíveis
- **WHEN** o cálculo percorre as competências do relatório
- **THEN** excluir séries RDB e RDB- de todos os fluxos, saldos e rendimentos gerenciais, registrar deferredRdb e contabilizar os demais instrumentos em instruments
- **AND** calcular Modified Dietz sobre as somas e encadear taxas contíguas desde a origem, sem encadear o subconjunto managementComparison

#### Scenario: Evidência mensal incompleta
- **WHEN** há pagamentos conhecidos no livro ou referência de custo válida para estimar a posição sem preço
- **THEN** registrar cada hipótese em estimates, marcar a qualidade estimada e propagar a qualidade acumulada até o final da cadeia
- **AND** manter separado o cenário de pagamentos conhecidos, sem declarar ausência oficial de proventos

#### Scenario: Impedimento material
- **WHEN** falta fluxo, saldo sem estimativa sustentada ou base positiva, o escopo está vazio ou há posição órfã no escopo
- **THEN** registrar blockers e deixar a taxa indisponível sem substituir o instrumento por zero ou excluí-lo para completar o mês
- **AND** não reiniciar o acumulado desde a origem após lacuna

#### Scenario: Janela parcial e benchmark
- **WHEN** a data de corte antecede o último dia do mês
- **THEN** marcar provisional e limitar o horizonte ao corte do relatório
- **AND** expor commonPortfolioPct e commonCdiPct apenas em janelas coincidentes com CDI disponível

#### Scenario: Relatório antigo e reprocessamento
- **WHEN** uma revisão prévia sem managementScope é lida ou uma nova revisão é gravada
- **THEN** aceitar ausência do campo legado e preservar a série da revisão selecionada na persistência e no GET autenticado

#### Scenario: Evolução mensal da carteira com RDB
- **WHEN** há custo mensal e fechamento consolidado ou valor válido das posições ao fim do mês na mesma revisão
- **THEN** a API SHALL preservar o fechamento observado e preencher apenas lacunas com dailyTwr.months[].closingBalanceBrl
- **AND** manter ausentes saldos inválidos sem substituir por capital, interpolação ou zero e preservar os retornos auditados

### Requirement: Autorização antes do encerramento das operações manuais
A API MUST autorizar segundo a política anterior de cada rota antes de informar que a operação foi encerrada.

#### Scenario: Cliente antigo tenta publicar dados
- **GIVEN** uma conta administradora com sessão vigente
- **WHEN** solicita por POST a prévia ou confirmação de proventos, ingestão de arquivos por qualquer alias ou atualização de snapshots
- **THEN** recebe 410 sem gravar ou pesquisar dados de mercado

#### Scenario: Conta sem permissão
- **WHEN** uma conta sem privilégio administrativo tenta uma operação encerrada
- **THEN** a requisição autenticada recebe 403

### Requirement: Evidências na leitura da carteira
A API SHALL atender o pedido de inclusão a partir da mesma revisão da carteira e do retorno selecionado. A informação é exclusivamente gerencial.

#### Scenario: Evidência disponível
- **WHEN** o investidor solicita a inclusão e a fonte está disponível
- **THEN** a API lê o livro uma vez e inclui evidências com managementOnly verdadeiro e a revisão do livro

#### Scenario: Fonte indisponível
- **WHEN** a fonte opcional falha
- **THEN** a carteira responde com incomeEvidenceUnavailable

### Requirement: Paginação de movimentos no armazenamento
A API SHALL preservar a ordenação por data decrescente e identificador crescente e os totais de toda a consulta.

#### Scenario: Continuação com datas repetidas
- **WHEN** movimentos da mesma data ocupam mais de uma página
- **THEN** a próxima página continua após o último ID sem repetir ou omitir lançamentos e preserva os meses sem cobertura

#### Scenario: Consulta ou sessão diferente
- **WHEN** um cursor ou exportação é usado para outro titular, período, tamanho, dia civil ou revisão
- **THEN** o servidor recusa a continuação com 409 e o cliente solicita reinício

#### Scenario: Consulta sem equivalência
- **WHEN** faltam totais válidos, há busca ou filtros adicionais, renda, direitos ou exportação
- **THEN** o servidor mede o caminho integral, valida cobertura e aplica as regras completas da E04

### Requirement: Resumo e posições da revisão
O servidor SHALL autorizar a sessão antes de ler dados do titular e preservar os contratos integrais.

#### Scenario: Resumo vigente
- **WHEN** o livro contém revisão, resumo e histórico consistentes
- **THEN** a resposta contém contagens, revisão e valores em reais sem carregar as posições ou lançamentos

#### Scenario: Mudança entre páginas
- **WHEN** a revisão solicitada diverge da revisão vigente
- **THEN** a leitura de posições falha com 409 e nenhuma página de outra revisão é incorporada

#### Scenario: Abertura real
- **WHEN** o Flutter solicita a leitura projetada
- **THEN** a abertura mantém o corpo integral e só reaproveita lançamentos da mesma revisão e titular, sob uma visão consistente

#### Scenario: Projeção indisponível
- **WHEN** a carteira é legada ou a projeção não pode ser usada
- **THEN** a abertura aplica a validação integral e não transforma dados pendentes em saldo zero

### Requirement: Câmbio do fechamento mensal de cripto
A série mensal de retornos MUST converter para reais o fechamento mensal de um ativo da classe `Cripto` quando a cotação é em dólar, mesmo que as transações do ativo estejam em reais. A cotação é em dólar salvo quando o ticker termina em `-BRL`.

#### Scenario: Cripto cadastrada em reais
- **GIVEN** um ativo `Cripto` com transações em BRL e fechamento mensal em dólar
- **WHEN** o relatório de retornos é construído
- **THEN** o saldo do mês é `quantidade × fechamento × câmbio mensal`, com fonte `close_fx`

#### Scenario: Mês sem câmbio
- **GIVEN** o mesmo ativo em um mês sem câmbio mensal disponível
- **WHEN** o relatório é construído
- **THEN** o saldo do mês é nulo e o motivo é `missing_close`

### Requirement: Eventos de quantidade com fechamentos ajustados
Quando o contexto de mercado declara que os fechamentos mensais são ajustados por desdobramentos, a série mensal de retornos MUST conciliar os eventos de mercado ocorridos com a posição aberta com os lançamentos de `Desdobramento`, `Grupamento` e `Bonificação` do livro, e MUST tratar o saldo de fechamento conforme o resultado. Sem a declaração, o comportamento anterior MUST ser preservado.

#### Scenario: Evento fora do período da posição
- **GIVEN** um evento de mercado anterior à primeira compra ou ocorrido com a posição zerada
- **WHEN** o relatório é construído
- **THEN** nenhum mês do ativo recebe `split_basis` por causa desse evento

#### Scenario: Evento conciliado
- **GIVEN** um evento de mercado com a posição aberta e um lançamento no livro de fator compatível, dentro da janela de conciliação
- **WHEN** o relatório é construído
- **THEN** os meses encerrados antes do lançamento usam a quantidade multiplicada pelo fator, com a estimativa `split_adjusted`
- **AND** os meses a partir do lançamento são calculados sem `split_basis`

#### Scenario: Evento não conciliado
- **GIVEN** um evento de mercado com a posição aberta sem lançamento correspondente no livro, ou um lançamento no livro, dentro da faixa coberta pelo feed do ticker, sem evento de mercado
- **WHEN** o relatório é construído
- **THEN** todos os meses do ativo com fechamento de mercado têm saldo nulo e motivo `split_basis`, inclusive os anteriores ao evento

### Requirement: Resumo gerencial de rentabilidade por ativo
A API `.NET 10` MUST publicar em `consolidatedSummary.returns.managementScope.instruments` um registro por ativo em carteira com `key`, `linkedPct`, `linkedQuality`, `from`, `months`, `estimates`, `blocker` e `blockerMonth`. O acumulado MUST ser calculado com os mesmos resolvedores de saldo e de proventos usados nos meses de `managementScope`. O bloco MUST NOT alterar a série estrita (`instruments`, `classes`, `portfolio`), `dailyTwr` nem `managementScope.months`.

#### Scenario: Proventos sem cobertura confirmada
- **GIVEN** um ativo listado cujos meses na série estrita têm `gap = income_coverage`
- **AND** pagamentos registrados no livro
- **WHEN** o relatório é construído
- **THEN** o registro do ativo tem `linkedPct` calculado com os pagamentos conhecidos, `linkedQuality = estimated` e `estimates.known_payments_only` maior que zero
- **AND** o último ponto da série estrita do mesmo ativo continua com `linkedPct` nulo

#### Scenario: Série inteiramente comprovada
- **GIVEN** um ativo sem nenhuma estimativa de saldo ou de proventos
- **WHEN** o relatório é construído
- **THEN** `linkedPct` é igual ao acumulado da série estrita e `linkedQuality = verified`

#### Scenario: Ativo com desdobramento
- **GIVEN** um ativo com ao menos um mês `split_basis`
- **WHEN** o relatório é construído
- **THEN** todos os meses com fechamento de mercado usam o custo do livro (`split_cost`), inclusive os anteriores ao evento
- **AND** o mês da data de corte usa o saldo atual da posição (`position_mark`)

#### Scenario: Posição encerrada e reaberta
- **GIVEN** um ativo vendido por inteiro e comprado de novo meses depois
- **WHEN** o relatório é construído
- **THEN** os meses sem exposição não entram em `months` e a corrente continua na recompra, com `linkedPct` não nulo

#### Scenario: Mês que não permite cálculo
- **GIVEN** um mês com saldo ausente, fluxo sem conversão, base não positiva ou taxa menor ou igual a -100%
- **WHEN** o relatório é construído
- **THEN** `linkedPct` é nulo, `linkedQuality = unavailable`, `blocker` traz o motivo e `blockerMonth` traz o mês

#### Scenario: Persistência e revisão
- **WHEN** o relatório é gravado e lido do Firestore
- **THEN** `managementScope.instruments` é preservado
- **AND** duas construções com os mesmos insumos produzem a mesma `revision`

### Requirement: Histórico de eventos de mercado não regride
O cache compartilhado de eventos corporativos MUST guardar o início da faixa coletada com sucesso e MUST fundir cada coleta nova com o histórico salvo. Uma coleta parcial, de faixa menor ou com fonte em falha MUST NOT remover eventos salvos. Eventos de quantidade iguais em tipo, data e razão MUST aparecer uma única vez.

#### Scenario: Coleta de faixa menor
- **GIVEN** um histórico salvo com eventos de dez anos
- **WHEN** uma coleta de um ano é gravada
- **THEN** os eventos anteriores continuam no histórico e o início da faixa coberta não muda

#### Scenario: Fonte de desdobramentos em falha
- **GIVEN** um histórico salvo com um desdobramento
- **WHEN** a fonte de desdobramentos falha e a de proventos responde
- **THEN** o desdobramento salvo é mantido e o ticker é informado como em falha

#### Scenario: Desdobramento repetido
- **GIVEN** duas coletas que trazem o mesmo desdobramento
- **WHEN** o histórico é fundido
- **THEN** ele contém um único evento para aquela data e razão

### Requirement: Lançamento do livro anterior à cobertura do feed
A conciliação de eventos de quantidade MUST aceitar, com o fator do livro, um lançamento de `Desdobramento`, `Grupamento` ou `Bonificação` cuja data é anterior ao início da faixa coberta pelo feed do ticker. Quando o feed do ticker está em falha, a série MUST bloquear apenas os meses a partir do evento.

#### Scenario: Desdobramento antigo só no livro
- **GIVEN** um lançamento de desdobramento anterior ao início da cobertura do feed e nenhum evento de mercado
- **WHEN** o relatório de retornos é construído
- **THEN** os meses anteriores ao lançamento usam a quantidade multiplicada pelo fator do livro, com a estimativa `split_adjusted`
- **AND** nenhum mês recebe `split_basis`

#### Scenario: Lançamento sem par dentro da cobertura
- **GIVEN** um lançamento de desdobramento dentro da faixa coberta e nenhum evento de mercado
- **WHEN** o relatório é construído
- **THEN** os meses com fechamento de mercado recebem `split_basis`

### Requirement: Renda estimada no resumo gerencial
O resumo gerencial por ativo MUST contar, no mês da data-ex, o provento de um direito sem data de pagamento cujo valor unitário e quantidade são conhecidos, com a estimativa `ex_date_income`. Em dólar, MUST aplicar retenção de 30% e a PTAX de venda da data-ex. O livro oficial de proventos e a série mensal estrita MUST NOT mudar.

#### Scenario: Evento sem data de pagamento
- **GIVEN** um ativo com um evento de provento sem data de pagamento e posição na data-ex
- **WHEN** o resumo gerencial é construído
- **THEN** a renda do mês da data-ex inclui o provento e o ativo tem a estimativa `ex_date_income`
- **AND** `dividendsSummary` não inclui esse provento

#### Scenario: Evento equivalente ao oficial
- **GIVEN** um direito oficial pago e um evento sem pagamento do mesmo ticker, com datas a até 5 dias e valor unitário a até 2%
- **WHEN** o resumo gerencial é construído
- **THEN** o provento é contado uma vez

### Requirement: Custo em reais de compras em dólar
A consolidação MUST calcular o custo em reais de uma compra em dólar pela PTAX de venda da data da compra quando o total em reais do lançamento não permite derivar o câmbio, e MUST marcar o custo com a estimativa `ptax_cost`. Sem PTAX para a data, o custo MUST permanecer ausente com o motivo `missing_cost_fx`.

#### Scenario: Compra importada em dólar
- **GIVEN** uma compra em dólar cujo total em reais é igual ao total em dólar
- **WHEN** a carteira é consolidada com a PTAX da data disponível
- **THEN** o custo em reais é `quantidade × preço × PTAX` e o ativo não tem `missing_cost_fx`

### Requirement: Preço de título do Tesouro por data-base
A consolidação MUST usar o preço unitário mais recente de um título do Tesouro com data-base de até 10 dias corridos, e MUST informar essa data-base como data da avaliação. A classe cujos ativos não têm preço MUST devolver rentabilidade e variação nulas.

#### Scenario: Preço do dia anterior
- **GIVEN** um título com preço unitário de data-base anterior à data de corte em 3 dias
- **WHEN** a carteira é consolidada
- **THEN** o saldo usa esse preço e a avaliação informa a data-base

#### Scenario: Título sem preço
- **GIVEN** uma classe cujo único ativo não tem preço
- **WHEN** o resumo por classe é construído
- **THEN** a rentabilidade e a variação da classe são nulas

### Requirement: Ativos de curva no resumo gerencial
A série mensal MUST usar a curva do cadastro do ativo quando nenhum lançamento informa curva, com a estimativa `asset_curve`. O resumo gerencial de um ativo de curva única MUST usar o rendimento diário da curva nos dias com saldo, com a estimativa `daily_curve`.

#### Scenario: Curva só no cadastro
- **GIVEN** um ativo com aportes mensais sem curva nos lançamentos e curva no cadastro
- **WHEN** o relatório é construído
- **THEN** o saldo de cada mês segue a curva e o acumulado não se concentra no último mês

#### Scenario: Resgate total e reaplicação no mesmo mês
- **GIVEN** um ativo de curva resgatado por inteiro no dia 5 e reaplicado no dia 25
- **WHEN** o resumo gerencial é construído
- **THEN** a taxa do mês corresponde aos dias com saldo

### Requirement: Rentabilidade gerencial por classe
O relatório de retornos MUST incluir `managementScope.classes`, com o acumulado gerencial de cada classe com posição no período, sua qualidade, o número de meses contados e bloqueados, as estimativas e o primeiro bloqueio. Um mês bloqueado MUST NOT anular o acumulado: a classe fica com qualidade `partial`.

#### Scenario: Classe com um mês bloqueado
- **GIVEN** uma classe com um membro bloqueado em um mês
- **WHEN** o relatório é construído
- **THEN** o acumulado da classe é devolvido, a qualidade é `partial` e o mês bloqueado é contado

#### Scenario: Conversão dentro da classe
- **GIVEN** uma conversão entre dois ativos da mesma classe
- **WHEN** o relatório é construído
- **THEN** a conversão não é fluxo da classe

### Requirement: Rentabilidade do ativo encadeada nos negócios
A rentabilidade gerencial de um ativo com quantidade e preço por negócio SHALL avaliar a posição em cada compra ou venda pelo valor do próprio negócio e encadear os trechos.

#### Scenario: Compra grande depois de uma alta
- **GIVEN** um ativo comprado a 10, que vale 20 quando o titular compra quatro vezes a posição no fim do mês
- **WHEN** o resumo gerencial é calculado
- **THEN** a taxa do mês reflete a alta de 10 para 20 e a variação posterior, sem diluição pelo aporte

#### Scenario: Ativo sem cotação mensal
- **GIVEN** um ativo com os meses marcados a custo e duas compras em preços diferentes
- **WHEN** o resumo gerencial é calculado
- **THEN** a variação entre as duas compras entra no mês da segunda compra

### Requirement: Histórico do código anterior
A linha de um ativo que sucedeu outro por mudança de código catalogada SHALL encadear o histórico do antecessor e declarar a estimativa `predecessor`.

#### Scenario: Troca no mesmo dia
- **GIVEN** um par do catálogo, com a venda que zera o antecessor e a primeira compra do sucessor no mesmo dia
- **WHEN** o resumo gerencial é calculado
- **THEN** a rentabilidade do sucessor começa no primeiro mês do antecessor

#### Scenario: Par fora do catálogo
- **GIVEN** a venda total de um ativo e a compra de outro no mesmo dia, sem par no catálogo
- **WHEN** o resumo gerencial é calculado
- **THEN** os dois ativos seguem separados

### Requirement: Provento publicado por duas fontes
O livro de proventos e o total de proventos do ativo SHALL contar uma vez a distribuição que o feed publica como total e a fonte oficial publica em parcelas.

#### Scenario: Total coberto pelas parcelas
- **GIVEN** um total do feed sem data de pagamento e, um dia antes, duas parcelas de outra fonte que somam o mesmo valor unitário
- **WHEN** o livro de proventos é montado
- **THEN** o livro tem as duas parcelas e nenhum pagamento não encontrado

#### Scenario: Parcela que falta
- **GIVEN** um total do feed de 1,00 por cota e uma parcela de outra fonte de 0,60
- **WHEN** o livro de proventos é montado
- **THEN** o pagamento não encontrado é de 0,40 por cota

### Requirement: Avaliação por classe e produtos personalizados
A avaliação SHALL expor base, moeda, data e método aplicáveis à classe sem substituir ausência por preço fictício ou saldo presumido.

#### Scenario: Um produto tem saldo manual e outra posição da mesma classe usa curva
- **WHEN** um produto tem saldo manual e outra posição da mesma classe usa curva
- **THEN** cada posição explica sua base, data e método e apenas a elegível recebe atualização automática

#### Scenario: O preço do título não foi publicado ou o custo está em moeda diferente do saldo
- **WHEN** o preço do título não foi publicado ou o custo está em moeda diferente do saldo
- **THEN** a API não substitui preço por custo nem calcula retorno com moedas incompatíveis

#### Scenario: Duas posições do mesmo emissor
- **WHEN** dois instrumentos privados têm vencimentos e taxas distintos e um recebe ajuste manual
- **THEN** a revisão afeta somente o contrato selecionado e conserva a trilha da avaliação anterior

### Requirement: Direito a proventos, moeda e reconciliação
O consolidado SHALL ligar cada pagamento ao direito, à sua base monetária e à eventual contraparte manual, sem deduplicar apenas por data ou ticker.

#### Scenario: Um ativo foi vendido após a data de direito e recebeu duas parcelas em datas distintas
- **WHEN** um ativo foi vendido após a data de direito e recebeu duas parcelas em datas distintas
- **THEN** cada parcela mantém a quantidade histórica correta e não reaparece se já vinculada ao extrato

#### Scenario: A data de pagamento ou o câmbio de evento internacional está ausente
- **WHEN** a data de pagamento ou o câmbio de evento internacional está ausente
- **THEN** o evento não vira pagamento confirmado por data ex e o total em reais sinaliza cobertura incompleta

#### Scenario: Conferência de quantidade elegível
- **WHEN** o direito era de dez unidades, com valor unitário sintético de 2 BRL, retenção informada de 3 BRL e nenhuma outra despesa
- **THEN** a memória apresenta bruto de 20 BRL e líquido de 17 BRL mesmo que a posição atual esteja encerrada

### Requirement: Patrimônio, desempenho e comparação temporal
O desempenho SHALL separar fluxos externos, variação patrimonial e retorno, identificando a janela comparável e o método por ponto.

#### Scenario: Um aporte eleva o saldo sem valorização
- **WHEN** um aporte eleva o saldo sem valorização
- **THEN** o fluxo é identificado e o retorno do trecho não incorpora o aporte como ganho

#### Scenario: Falta o início de uma série ou há interrupção no benchmark
- **WHEN** falta o início de uma série ou há interrupção no benchmark
- **THEN** a comparação informa janela comum e lacunas sem preencher retorno ausente com zero

#### Scenario: Retificação retroativa
- **WHEN** uma cotação de competência passada é corrigida pela fonte
- **THEN** os pontos dependentes são recalculados e o resultado é equivalente ao processamento integral da mesma revisão

### Requirement: Backup verificável, reset e restauração
Um reset SHALL exigir cópia íntegra, recuperável e vinculada à revisão e ao proprietário antes de excluir o primeiro documento.

#### Scenario: Há falha após o lote 400 de 850 documentos ou perda de resposta após conclusão
- **WHEN** há falha após o lote 400 de 850 documentos ou perda de resposta após conclusão
- **THEN** uma consulta recupera o estado e o backup validado permite concluir ou restaurar sem apagar outra carteira

#### Scenario: O manifesto está incompleto, vencido, pertence a outra conta ou diverge da revisão
- **WHEN** o manifesto está incompleto, vencido, pertence a outra conta ou diverge da revisão
- **THEN** nenhuma exclusão é iniciada e a resposta informa o impedimento

#### Scenario: Backup maior do que o limite de leitura
- **WHEN** existem 5001 movimentos e o manifesto registra apenas 5000
- **THEN** o servidor rejeita o reset antes do primeiro delete e mantém alertas e perfil conforme o escopo acordado

### Requirement: Metas com revisão e alocação válida
A API SHALL preservar autoria e versão das metas por carteira, aceitar somente alocação válida após arredondar e sinalizar conflitos.

#### Scenario: Duas sessões editam o mesmo mapa e uma salva com revisão antiga
- **WHEN** duas sessões editam o mesmo mapa e uma salva com revisão antiga
- **THEN** a segunda recebe conflito com versão atual sem perda silenciosa e a soma inválida não é persistida

#### Scenario: Arredondamento e confirmação
- **WHEN** uma alocação passa antes de arredondar mas falha com a precisão homologada
- **THEN** o servidor rejeita o caso e preserva o mapa confirmado anterior

### Requirement: Regras do Firestore aceitam as preferências de acessibilidade
As regras do Firestore nomeado MUST aceitar `textScale`, `highContrast` e `reduceMotion` como campos opcionais do perfil do titular.

#### Scenario: Regras aceitam os campos opcionais de acessibilidade
- **GIVEN** um `/users/{uid}` já existente, com ou sem `textScale`, `highContrast` e `reduceMotion`
- **WHEN** o cliente autenticado grava `textScale` em `{100, 115, 130, 150, 200}`, `highContrast` booleano ou `reduceMotion` booleano
- **THEN** as regras do Firestore nomeado aceitam a criação e a atualização desses campos
- **AND** documento antigo sem os campos continua válido na leitura

### Requirement: Risco e correlações por observações comparáveis
O cálculo de risco SHALL usar observações temporais comparáveis e indicar amostra e origem em vez de preencher pares desconhecidos com números ilustrativos.

#### Scenario: Um par de ativos não tem pontos comuns suficientes
- **WHEN** um par de ativos não tem pontos comuns suficientes
- **THEN** a correlação é indisponível com número de observações e não recebe coeficiente ilustrativo

#### Scenario: Referência sem variância
- **WHEN** o benchmark permanece constante durante a janela comum
- **THEN** a estimativa dependente de sua variância é indisponível com explicação, sem erro de divisão

### Requirement: Importação retomável e conflitos explícitos
Uma importação SHALL registrar o estado por lote e linha e preservar confirmações anteriores ao repetir uma execução interrompida.

#### Scenario: A segunda parte falha antes de gravar ou duas operações válidas têm os mesmos valores
- **WHEN** a segunda parte falha antes de gravar ou duas operações válidas têm os mesmos valores
- **THEN** 400 confirmações são mantidas no primeiro caso e as operações distintas não são descartadas silenciosamente no segundo

#### Scenario: Identidade de linha alterada
- **WHEN** uma linha com mesma chave de importação recebe quantidade diferente
- **THEN** o sistema rejeita o conflito sem modificar as linhas anteriores nem avançar o marcador de progresso

### Requirement: Regras do Firestore aceitam a organização das telas
As regras do Firestore nomeado MUST aceitar `layout` como campo opcional do perfil do titular, alterável só por ele e só em atualização. O campo MUST ser um mapa com `v` inteiro e, opcionalmente, `phone`, `large` e `nav`. `phone` e `large` MUST ser mapas de até 64 chaves formadas por letras minúsculas, dígitos, hífen e ponto. `nav` MUST aceitar só `order`, lista de até 16 textos, e `bar`, lista de exatamente 4 textos. As regras MUST validar o campo só quando ele muda.

#### Scenario: Titular grava a organização de uma tela
- **GIVEN** um `/users/{uid}` existente, sem `layout`
- **WHEN** o titular autenticado grava `layout.v` igual a 1 e uma superfície em `layout.large`
- **THEN** as regras aceitam a atualização
- **AND** os demais campos do perfil continuam como estavam

#### Scenario: Perfil sem o campo
- **GIVEN** um perfil antigo, sem `layout`
- **WHEN** o titular lê o perfil ou atualiza o tema
- **THEN** as regras aceitam

#### Scenario: Forma recusada
- **WHEN** o titular grava `layout` sem `v`, com chave fora de `v`, `phone`, `large` e `nav`, com 65 superfícies numa forma, com chave de superfície em maiúsculas ou com `nav.bar` de 5 itens
- **THEN** as regras recusam a gravação

#### Scenario: Outro titular
- **WHEN** outra conta, um visitante ou uma conta com e-mail não verificado tenta ler ou gravar o `layout` de um titular
- **THEN** as regras recusam

#### Scenario: Restaurar tudo
- **GIVEN** um perfil com `layout`
- **WHEN** o titular apaga o campo
- **THEN** as regras aceitam

#### Scenario: Criação do perfil
- **WHEN** o perfil é criado já com `layout`
- **THEN** as regras recusam a criação

### Requirement: Organização das telas dentro do limite das regras
A validação de `layout` MUST ter custo fixo e MUST NOT fazer a maior gravação permitida do perfil passar do limite de expressões por pedido.

#### Scenario: Maior perfil
- **GIVEN** um perfil com o máximo de degraus, fechamentos, notas, listas e um `layout` com 64 superfícies em cada forma
- **WHEN** o titular troca uma superfície ou fecha um mês
- **THEN** as regras aceitam a gravação
