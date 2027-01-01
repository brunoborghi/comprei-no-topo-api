# Design: BRAPI como fonte principal da B3 (API)

Ler `estudo.md` e `referencia-brapi.md` antes. Prefixos de caminho: `Infra/` = `src/CompreiNoTopo.Infrastructure/`, `Api/` = `src/CompreiNoTopo.Api/`, `App/` = `src/CompreiNoTopo.Application/`, `Tests/` = `tests/CompreiNoTopo.Tests/`.

## Regras gerais

- Teste de aceite antes do código, no molde dos testes vizinhos (`HttpMessageHandler` privado que roteia por host e devolve JSON).
- Nenhum ticker, saldo ou valor do titular em código, teste, log, commit ou PR. Os testes usam `PETR4`, `VALE3`, `ITUB4`, `MGLU3`, `MXRF11`, `HGLG11` e livros sintéticos.
- Diferenciar zero, ausente e estimado. Campo que a BRAPI devolve nulo fica nulo.
- A chave só vai no cabeçalho `Authorization: Bearer`. Nunca em query, log ou resposta gravada.
- Toda requisição com a chave passa por `SendBrapiAsync` (contador, pausa, teto). Rotas sem cota (`/api/v2/tickers*`, `/api/v2/market/*`, `*/available`, `/api/v2/user/usage`) passam pelo mesmo cliente, sem contar.
- Não alterar expectativa de teste existente, exceto as listadas em `tasks.md` 3.2.
- Cada onda é um PR. As ondas 1A, 1B e 1C não mudam `Tests/contracts.runtime.json`, `Api/Security/access.csv` nem `Api/Extensions/ServiceCollectionExtensions.cs`: o que precisarem desses arquivos entra na Onda 0.
- Erro da BRAPI nunca é engolido: `catch` registra fonte, rota e status, e a resposta diz qual fonte serviu.

## Onda 0 · Fundação (sozinha)

### D0.1 Sondagem com a chave Pro

Teste de integração `Tests/Integration/BrapiLiveProbeTests.cs`, categoria `Integration`, que só roda com `BRAPI_TOKEN` no ambiente. Chama, para os tickers de teste, cada endpoint da tabela 3 de `estudo.md` e grava a resposta em `Tests/Fixtures/brapi/v2/<rota>.<ticker>.json`. Responde os pontos S1 a S12 de `estudo.md` em `sondagem.md`, nesta pasta, um por linha: confirmado, descartado ou em aberto, com o campo que provou.

- S1 se mede lendo `RateLimit-Remaining` antes e depois de um lote de 20.
- S5 usa uma ação de teste com bonificação no histórico. Compara `rawRate` com o valor que `ParseBrapiCashDividends` reconstitui hoje. Fecha a tarefa 1.4a de `pendencias-da-carteira`.
- A chave em produção é conferida por `GET /api/v1/admin/system/status`, sem imprimir o valor.

Critério de saída: nenhum ponto de S1 a S5 e S8 em aberto. Se S1 contar 20 por lote, rever D0.3 antes de seguir.

### D0.2 Cliente tipado

Pasta nova `Infra/Market/Brapi/`:

| Arquivo | Conteúdo |
|---|---|
| `BrapiClient.cs` | Um método por endpoint v2 usado. Recebe `IHttpClientFactory`, usa o cliente nomeado `BrapiUpstream` |
| `BrapiModels.cs` | Registros de resposta, só com os campos lidos |
| `BrapiBatcher.cs` | Parte uma lista de símbolos em lotes de `BRAPI_BATCH_SIZE` (padrão 20) e junta as respostas |
| `BrapiBudget.cs` | Teto, contador e corte por cota restante (D0.3). Recebe o que hoje está em `SpendBrapiAsync` |
| `BrapiSymbols.cs` | Conversão entre ticker canônico, símbolo BRAPI e símbolo Yahoo (D0.4). Fica em `Application/UseCases/Market`, porque `TwrMarketRefresh` é da Application e não pode referenciar a Infrastructure |

`BrapiUpstream` em `ServiceCollectionExtensions.cs`: tempo total 10 s, 1 repetição só em `500`, `503` e tempo esgotado, nunca em `429`. A repetição fica em `BrapiClient`, não na política do host, para cada tentativa entrar na contagem da cota. `SpendsQuota` continua impedindo repetição automática de `429`. Dentro de job vale `JobProviderHandler` (2 chamadas por host).

`MarketProxyService` passa a receber `BrapiClient` no construtor. As costuras de teste (`brapiToken`, `brapiDailyBudget`, `brapiQuoteBudget`) continuam.

### D0.3 Orçamento

| Variável | Padrão | Antes |
|---|---|---|
| `BRAPI_DAILY_BUDGET` | 12000 | 30 |
| `BRAPI_QUOTE_DAILY_BUDGET` | 6000 | 5 |
| `BRAPI_RECONCILE_BUDGET` | 200 | 10 |
| `BRAPI_BATCH_SIZE` | 20 | 1 |
| `BRAPI_MAX_CONCURRENCY` | 8 | não havia |
| `BRAPI_MONTHLY_QUOTA` | 500000 | não havia |

- O contador de `market/shared/usage/brapi` ganha `monthRemaining` e `monthLimit`, lidos de `RateLimit-Remaining` e `RateLimit-Limit` de cada resposta, e `monthReset`.
- Classes de uso: `quote`, `history`, `events`, `profile`, `detail` (FII, demonstrações, opções, notícias). Com `monthRemaining` abaixo de 10% de `monthLimit`, `detail` é recusado. Abaixo de 3%, só `quote` e `events`.
- Recusa por teto devolve o que está guardado, com a data original, como hoje.
- As seis variáveis entram em `KEYS` de `tools/deploy/cloud_run.py` e em `PUBLIC_SETTINGS` de `tools/deploy/render_worker.py`, com teste em `tools/deploy`.
- `GET /api/v1/admin/system/status` passa a mostrar `sent`, `monthRemaining`, `monthLimit` e a pausa. Campo novo, capturado no contrato desta onda.

### D0.4 Identidade do símbolo

`BrapiSymbols` é a única conversão: `PETR4` ⇄ `PETR4` (BRAPI) ⇄ `PETR4.SA` (Yahoo); `^BVSP` nos dois; `IFIX` (BRAPI) ⇄ `IFIX.SA` (Yahoo). A BRAPI responde `IFIX.SA` a um pedido de `IFIX`, inclusive em `requestedSymbol`: casar pedido e resposta sempre por `Canonical`.

`Infra/.../TwrMarketRefresh.cs` L66-70 aceita hoje só série cujo `ResolvedSymbol` é `{ticker}.SA`. Passa a comparar o ticker canônico de `BrapiSymbols`, para aceitar a série de qualquer fonte. Teste: série da BRAPI com `ResolvedSymbol = "PETR4"` é aceita; série de outro ativo continua recusada.

### D0.5 Ordem das fontes

`App/UseCases/Market/MarketSourcePolicy.cs`: tabela de (mercado do ativo, tipo de dado) para a lista ordenada de fontes.

| Mercado | Dado | `brapi` (padrão) | `yahoo` (retorno) |
|---|---|---|---|
| B3 | cotação, velas | BRAPI, Yahoo, guardado | Yahoo, BRAPI, guardado |
| B3 | proventos novos | BRAPI, B3, Yahoo, CVM | B3, BRAPI, Yahoo, CVM |
| B3 | eventos de quantidade | BRAPI, Yahoo | Yahoo, BRAPI |
| B3 | fechamento mensal | COTAHIST, BRAPI até a Onda 2 | COTAHIST, Yahoo |
| EUA, cripto, índices de fora, câmbio | tudo | sem mudança | sem mudança |

`MARKET_B3_PRIMARY` (`brapi` ou `yahoo`) escolhe a coluna. Na Onda 0 o padrão é `yahoo`: o comportamento não muda. Cada onda 1 troca o padrão do seu dado para `brapi`. A variável entra nos dois scripts de deploy.

## Onda 1 · Troca de fonte (três trilhas em paralelo)

### Onda 1A · Cotações e velas

Dono: `Infra/Market/MarketProxyService.cs` (cotação e velas) e `MarketProxyService.Brapi.cs` (cotação e índice).

- `GET /quotes`: tickers da B3 vão em lotes de 20 a `/api/v2/stocks/quote`. O que a BRAPI não devolver vai ao Yahoo; depois, ao último valor guardado. `Source` = `brapi`.
- Campos: `Price` = `regularMarketPrice`; `ChangePct` = `regularMarketChangePercent`; `Clock.PreviousClose` = `regularMarketPreviousClose`; `Clock.TradedAt` = `regularMarketTime`; `Clock.Session` pelo calendário de D2.4 quando houver, senão pela regra atual.
- Guarda em memória: 120 s com o pregão aberto, 30 min fora. A regra "mais de 30 minutos não é `Operational`" continua.
- `Sparkline`: 5 fechamentos de `/stocks/historical?range=5d&interval=1d`, guardados 1 h, no mesmo lote.
- `GET /candles` da B3: `/api/v2/stocks/historical` com `includeRaw=true` no diário. `Bars` usa o preço bruto no intraday e o ajustado no diário, como hoje com o Yahoo. O `interval` da resposta é o pedido, porque o app recusa a série com `symbol`, `range` ou `interval` diferentes.
- Intraday que a BRAPI não tem vai ao Yahoo com o intervalo pedido, e `Clock.Source` = `yahoo`. São dois casos: início há mais de 7 dias (limite do plano Pro para 1m a 90m, `referencia-brapi.md`) e índice só com fechamento. A BRAPI não é consultada nesses pedidos. Só se o Yahoo também falhar a série cai para `1d`, com `Interval = 1d` e `IsIntraday = false`.
- Correção de 30/12/2026: a primeira entrega rebaixava para `1d` sem consultar o Yahoo, e o app publicado mostrava "Série incompatível com a consulta" no 1M. Ver `validacao.md`.
- `ResolvedSymbol` da série da BRAPI é o ticker canônico.
- Índices `^BVSP`, `IFIX`, `IDIV`, `SMLL`: BRAPI. Os índices de código B3 fora o `^BVSP` só têm fechamento diário; no diário são servidos como o IFIX já é hoje (`MarketProxyService.Brapi.cs` L299-374), sem estimar máxima nem mínima; no intraday, pelo Yahoo. A recusa de IFIX abaixo de 500 continua.
- Sem a chave, cotação e velas da B3 vão direto ao Yahoo. A lista fixa de quatro tickers de teste sai.
- Desvio na entrega: o caminho novo não consulta essa lista, mas ela fica no caminho antigo (`MARKET_B3_PRIMARY=yahoo`, perfil e proventos) até a Onda 3, porque `BrapiCeilingTests` a afirma e o trecho de perfil é da 1C.

Testes: lote de 45 tickers faz 3 chamadas; ticker ausente na resposta vai ao Yahoo; `429` liga a pausa e a resposta vem do Yahoo com `Source = yahoo`; cotação com `regularMarketTime` de 40 minutos atrás é `Operational = false`; `MARKET_B3_PRIMARY=yahoo` restaura a ordem antiga.

### Onda 1B · Proventos e eventos de quantidade

Dono: `MarketProxyService.Dividends.cs`, o canonicalizador de eventos e `B3OfficialMarketDataService.cs` (só a ordem do merge). Começa depois de `pendencias-da-carteira` Onda 2.

- Roteamento por tipo, lido do catálogo (1C) ou, sem ele, de `/api/v2/tickers/coverage`: ação, unit e BDR em `/stocks/dividends?includeRaw=true`; FII em `/fii/dividends`; ETF, FI-Infra e Fiagro em `/funds/dividends`. Lotes de 20.
- Valor do evento: `rawRate`. `RestatementRule` passa a 2 ("valor da época vindo da fonte"). Documento com regra 1 é reposto na expiração escalonada de D1.2 de `pendencias-da-carteira`. `ParseBrapiCashDividends` fica só para ler documento antigo, até a Onda 3.
- **O identificador não muda.** Teste com as respostas gravadas na sondagem: o identificador calculado com `rawRate` é igual ao calculado pela regra 1 para todos os eventos das ações de teste. Se algum diferir, o evento guarda o identificador antigo em `aliases` e os ajustes manuais continuam apontando para ele.
- `label`: `DIVIDENDO` = `dividend`; `JCP` = `jcp`; `RENDIMENTO` = `dividend` com `Label` original; `AMORTIZAÇÃO` fica fora da renda e do DY, e é emitida com `Kind = amortization` só no documento compartilhado, sem ir ao livro nesta mudança.
- `lastDatePrior` = `RecordDate`; `exDate` = `ExDate`; `paymentDate` = `PaymentDate`. `paymentDateIsDeadline = true` marca a data como estimada (`payment_date_deadline`). `approvedOn` = `Announcement`.
- JCP: bruto ou líquido conforme S2. Se líquido, o evento leva o valor bruto calculado pela alíquota vigente na data e o código `gross_from_net`.
- FII com `remarks` indicando data preenchida pelo relatório mensal: a data é aproximada, como a da CVM, e o evento da B3 para a mesma competência vence.
- `stockDividends`: `DESDOBRAMENTO`, `GRUPAMENTO`, `BONIFICAÇÃO` viram eventos `split` e `bonus`, com `Numerator` e `Denominator` de `completeFactor` (reserva: `factor`). O Yahoo passa a reserva desses eventos.
- `subscriptions` é guardado no documento compartilhado (`sources.brapiSubscriptions`) e não é emitido. A agenda usa em `brapi-acompanhamento`.
- Precedência em duplicata: BRAPI, B3, Yahoo, CVM, com a tolerância atual (3 dias, 1%). Decisão do titular em 31/12/2026, a rever com a contagem por fonte da tarefa 1B.6.
- **Janela conciliada.** Onde há escolha administrativa ou conciliação, nada é regravado. A diferença entre o evento guardado e o da BRAPI (valor acima de 2%, pagamento acima de 5 dias, evento que só um lado tem) é guardada em `sources.divergences[]` do documento do ticker.
- `sync-official` ganha o passo BRAPI para os tickers em carteira, antes do passo B3.

Testes: FII pedido em `/stocks/dividends` nunca acontece; lote misto vira três chamadas; bonificação emite `bonus` com fator certo e não divide proventos anteriores; identificador estável; janela conciliada intacta com divergência registrada; `paymentDateIsDeadline` marca estimativa; amortização fora do DY.

### Onda 1B · Revisão de 31/12/2026, antes de começar

O texto acima é anterior à sondagem com a chave, a `pendencias-da-carteira` e a `brapi-acompanhamento`. Onde esta seção e ele diferem, vale esta.

**Antes de começar.** A coleta oficial precisa ter respondido `synced=true` e `pending=[]` no executor com a correção do PR 106. A 1B mexe nesse job: sem a prova, uma falha depois dela não diz de quem é.

**O que já existe e não se reescreve**

- Cliente: `BrapiClient.DividendsAsync` (`/stocks/dividends`, com `rawRate`, `stockDividends` e `subscriptions`), `RealEstateDividendsAsync` (`/fii/dividends`) e `FundDividendsAsync` (`/funds/dividends`), em lotes, com os modelos `BrapiDividends`, `BrapiCashDividend`, `BrapiStockDividend` e `BrapiFundDividend`. A 1B não toca em `BrapiClient.cs` nem em `BrapiModels.cs`.
- Tipo do ativo: `BrapiCatalog.Find` e `ListedKind`, da 1C. `tickers/coverage` fica só para o ativo fora do catálogo guardado.
- Ordem das fontes: `MarketSourcePolicy.Order` já tem as linhas de `Dividends` e de `QuantityEvents`. A 1B só põe os dois em `Moved`.
- Uma consulta de proventos à BRAPI por ativo por dia, orçamento por reconciliação e falha registrada por fonte (`pendencias-da-carteira` D1.3). Continuam valendo: o lote de 20 conta como a consulta do dia de cada ativo dele.
- Identificador com a data de pagamento e parcelas por data de pagamento (`pendencias-da-carteira` D1.1), e a reposição escalonada por versão (D1.2). "Identificador" abaixo é esse.

**Dono, como o código está.** `MarketProxyService.Brapi.cs` (só `ReadBrapiDividendsAsync` e `RequestBrapiDividendsAsync`, que hoje pedem a API antiga e leem o texto com `ParseBrapiCashDividends`), `MarketProxyService.Dividends.cs`, `MarketProxyService.CorporateEvents.cs` (só a ordem e a junção das fontes), `Domain/Services/CorporateDividendCanonicalizer.cs`, `B3OfficialMarketDataService.cs` (só a ordem), `DividendSourceReconciliationService.cs` (só o registro de divergência), `Jobs/OfficialMarketCollector.cs` (só o passo BRAPI) e `MarketSourcePolicy.cs` (só `Moved`).

**Rota por tipo.** `fii` em `/fii/dividends`. `etf`, `fi-infra`, `fi-agro`, `fip` e `fidc` em `/funds/dividends`. O resto em `/stocks/dividends?includeRaw=true`. FII em `/funds/dividends` responde `400 FII_DIVIDENDS_MISUSE`: o teste garante que não acontece. O fracionário é pedido pelo código canônico, porque `tickers/coverage` nega `stockDividends` a ele.

**Valor**

- `rawRate`, com `RestatementRule = 2`.
- A sondagem mediu em ITUB4: a regra 1 e o `rawRate` coincidem nos 307 proventos com registro a partir de 30/06/2008. Nos 186 anteriores a regra 1 dá 1,25 ou 2,5 vezes o `rawRate`, e não se sabe qual dos dois está certo. Para registro anterior a 30/06/2008, o evento novo leva o `rawRate` e o código `raw_rate_unchecked`, e nunca substitui um evento já guardado de outra fonte nem um conciliado: a diferença vai para `sources.divergences[]`.
- JCP vem bruto (S2 confirmado). O caminho `gross_from_net` do texto acima não é implementado.

**Identificador.** Ele muda em casos conhecidos: os de valor diferente antes de 2008 e dois em que o valor coincide e a quarta casa decimal não (09/12/2025 e 21/11/2008 em ITUB4; `BrapiRecordedDividendsTests` os guarda). O evento guarda o identificador anterior em `aliases`, só no documento compartilhado de eventos, e não na resposta de `/events`: a captura do contrato não muda. Ajuste manual, escolha administrativa e conciliação que apontam para um identificador antigo são resolvidos pelo `aliases` na leitura. Teste: ajuste manual gravado com o identificador antigo continua aplicado depois da reposição.

**Datas de fundo.** `/fii/dividends` e `/funds/dividends` trazem `exDate` nulo. A data ex segue a regra que o código já usa para o evento que só tem a data de registro, sem regra nova. S12 ficou em aberto: nenhum `remarks` de relatório mensal apareceu em 249 rendimentos. A regra de "data aproximada pelo relatório mensal" do texto acima não é implementada; `verified = false` é guardado como `source_unverified` e não muda a precedência.

**Subscrições.** A agenda de `brapi-acompanhamento` já as lê da BRAPI, com cache próprio de 24 horas. A 1B não guarda `sources.brapiSubscriptions` e não emite subscrição.

**Coleta oficial.** O passo BRAPI entra em `OfficialMarketCollector`, antes do passo da B3, em lotes de 20 pelos tickers em carteira, dentro do orçamento de reconciliação. Falha da BRAPI entra em `Issues` como `brapi_dividends_unavailable` e não impede o passo da B3. `pending` só recebe `dividends` quando nenhuma fonte respondeu para o ticker: a 1B não pode voltar a deixar a coleta em `synced=false` por uma fonte que tem reserva.

**Depois do merge.** O passo roda no executor de rotinas, que o deploy da API não atualiza: revisão nova do executor antes de medir. Retorno: `MARKET_B3_PRIMARY=yahoo` devolve a ordem anterior sem novo deploy de código; os documentos repostos com a regra 2 ficam.

Testes a mais: fracionário pedido pelo canônico; lote com falha parcial não derruba os outros tickers; passo BRAPI falhando e B3 respondendo deixa `synced=true`; registro anterior a 30/06/2008 com `raw_rate_unchecked` e sem substituir evento guardado; ajuste manual por identificador antigo.

### Onda 1B · Como ficou no código (31/12/2026)

Onde o plano e o código diferiam, sem mudar contrato nem regra de valor:

- **Coleta oficial.** O laço de proventos e o `pending` estão em `Jobs/MarketRoutines.cs`, e a resposta por ticker em `OfficialDividendCacheSyncService.cs`. O passo BRAPI entrou ali, e `OfficialMarketCollector.cs` não mudou. A falha sai em `partitions`, na entrada `brapi.dividends`, com `issues`. Por decisão do titular em 31/12/2026, nenhuma recusa da B3 (falha, limite do histórico ou falta da data de pagamento) deixa o ativo em `pending` quando a BRAPI respondeu no dia. Vale para todo ativo da B3. A recusa sai em `partitions`, na entrada `b3.dividends`: `tickers` consultados, quantos `refused` e os motivos em `issues` (`http_error`, `timeout`, `error`, `missing_payment_date`, `history_cap`), sem o ticker. A entrada aparece também quando o ativo fica pendente. Falha ao gravar o documento continua pendente.
- **Data do provento em dinheiro.** `ExDate` continua sendo o último dia com direito, como na regra 1. Usar o `exDate` da fonte mudaria todos os identificadores. O evento de quantidade usa o `exDate` da fonte, que é o primeiro dia com a quantidade nova.
- **Tolerância da duplicata.** 3 dias e 1%, como no código. O titular confirmou em 31/12/2026, e a decisão será revista com a contagem por fonte da tarefa 1B.6. Os limites de 5 dias e 2% valem para o registro de divergência.
- **Janela conciliada.** Só entra na lista o provento posterior ao último guardado, com folga de 5 dias. O evento de quantidade entra sempre.
- **Yahoo fora.** Quando `/stocks/dividends` informou `stockDividends`, a coleta do ativo conta como completa sem o Yahoo. Fundo não tem esse dado na rota dele e continua dependendo do Yahoo.
- **Sem chave.** Continua a rota antiga, com a regra 1.
- **Ativo sem tipo conhecido.** Com cara de fundo, não é pedido naquele dia. Os outros vão sozinhos, para não derrubar um lote.
- **`source_unverified` não foi feito.** `BrapiModels.cs`, que é da Onda 5B, não lê o campo `verified`. Fica para depois dela.

### Onda 1C · Catálogo, busca, perfil e logos

Dono: `MarketProxyService.Catalog.cs`, `CatalogWindow.cs`, a parte de perfil de `MarketProxyService.Brapi.cs` (`KeptProfile`, `FetchBrapiDetailedQuoteAsync`) e a parte de logos de `NewsAndLogoService.cs` e `LogoPolicy.cs`.

- Catálogo: `/api/v2/tickers?limit=2000`, paginado até o fim, uma vez por dia, gravado em `market/shared/catalog`. Não conta cota. `GET /catalog` e `GET /search` leem do que está guardado; EUA e cripto continuam em presets e Yahoo search.
- Classe: `subType` decide. `stock` e `unit` = Ações BR; `fii` = FIIs; `etf` = ETFs; `bdr` = BDRs; `fi-infra`, `fi-agro`, `fip`, `fidc` = Fundos Listados, com o subtipo em `quoteType`. Classe nova da carteira (`PortfolioConstants.ListedFunds`), tratada como ETF em exibição, cotação e rentabilidade; o imposto não tem regra para ela e não a apura. Posições existentes não migram. A lista `KnownB3Etfs` sai.
- Setor: `b3Classification.sector`; `sectors` de `facets`. `isin`, `logoUrl` e `isActive` entram no documento do catálogo.
- Fracionário: continua fora do catálogo; a cotação usa o próprio ticker, como S4 confirmou. O histórico do fracionário vem sem preço bruto, então o fechamento bruto não sai dele.
- Troca de código: `/api/v2/tickers/renames` uma vez por dia; o que não estiver em `Domain/Services/TickerSuccessions.cs` vai para `GET /api/v1/admin/system/status` como aviso. O código não muda sozinho.
- Perfil: `/stocks/profile`, `/stocks/statistics` e `/stocks/financial-data`, guardados 24 h em `sources.brapiProfile`. Preenche `Name`, `Sector`, e `Fundamentals`: `Pl` = `trailingPE`; `Pvp` = `priceToBook`; `Lpa` = `earningsPerShare`; `Vpa` = `bookValue`; `ValorMercadoBi` = `marketCap` / 1e9; `RoePct` = `returnOnEquity` × 100; `DividendYieldPct` = `dividendYield` × 100. `OfficialIndicators.Restricted` continua filtrando.
- `Dy12m`, `AnnualDps5y` e `Events` do perfil passam a vir dos eventos de 1B guardados; a faixa de 52 semanas e a `Sparkline`, das velas de 1A. O Yahoo de 5 anos vira reserva.
- Logos: `logoUrl` do catálogo primeiro; o host entra na lista permitida de `LogoPolicy` conforme S9.

Testes: catálogo de 2.300 itens em 2 páginas sem contar cota; FII e FI-Infra com classes diferentes; perfil com `returnOnEquity = 0.18` devolve `RoePct = 18`; indicador restrito continua oculto; busca sem a BRAPI devolve o catálogo guardado.

### Onda 1T · Imposto dos Fundos Listados

Decisões do titular em 30/12/2026, por questionário. A apuração vive em `src/CompreiNoTopo.Application/UseCases/Portfolio/TaxCalculation.cs`, que hoje escolhe a regra só pela classe: `FIIs` é `fii` (20%), todo o resto é `common` (15%). Sem esta onda, uma venda de `Fundos Listados` cairia em `common`, o que é errado para os quatro tipos.

A classe guarda só `Fundos Listados`. O tipo vem do `subType` do catálogo guardado (`market/shared/catalog`, da 1C), lido pelo ticker canônico na hora do cálculo. A apuração não chama a BRAPI.

| Tipo (`subType`) | Regra | Na apuração |
|---|---|---|
| `fi-infra` | Ganho na venda com alíquota zero para pessoa física | Entra como ganho isento, não gera DARF, prejuízo não compensa com nenhum grupo |
| `fi-agro` | 20%, sem a isenção de R$ 20 mil | Modo `fii`: mesmo grupo, mesmo DARF e mesma compensação de prejuízo dos FIIs |
| `fip`, `fidc` | Depende do tipo do fundo, que a BRAPI não informa | Fora do cálculo, linha marcada "a conferir", sem imposto estimado |
| Fora do catálogo | Desconhecida | Igual a FIP e FIDC |

Leitura do tipo, conforme a 1C deixou:
- O catálogo fica em blocos JSON nos documentos `_tickers-N` de `market/shared/catalog`; não há documento por ticker. A leitura é por `BrapiCatalog.ReadAsync` e `Find(ticker)`, que estão na Infrastructure. A apuração está na Application: criar uma porta de leitura (interface na Application, implementação na Infrastructure) que devolve o `subType` de um ticker, e nada mais.
- Fracionário não está no catálogo: buscar pelo ticker canônico de `BrapiSymbols`, sem o `F`.
- Só existe a última coleta. Fundo que saiu da lista da BRAPI não tem tipo e cai em "a conferir", inclusive em venda antiga. Não guardar cópia do tipo nesta onda.
- Catálogo ainda não coletado ou ilegível: todo ativo de `Fundos Listados` fica "a conferir"; a apuração das demais classes não falha.

Regras de implementação:
- "A conferir" usa o mesmo mecanismo que a apuração já tem para dado que falta (`Missing`, valor `null` e o texto "a conferir"). Nunca vira zero.
- O ganho isento de FI-Infra aparece no mesmo campo do ganho isento de ações, sem somar às vendas que contam para o limite de R$ 20 mil.
- `TaxInputs.Market` passa a aceitar `Fundos Listados`. Nenhum outro modo muda: `stock`, `common`, `day_trade` e `fii` seguem com as alíquotas atuais.
- Day trade de `fi-agro` segue a regra de day trade de FII que o código já aplica. Day trade de `fi-infra` fica "a conferir".
- Rendimentos distribuídos não mudam nesta onda: seguem o tratamento que proventos de FII já têm no motor de rentabilidade.
- Regra de 2026: por decisão do titular, vale o texto anterior à MP 1.303, assumindo que ela perdeu a validade. A conferência em fonte oficial (tarefa 1T.5) é feita no aceite; se a regra vigente for outra, a sessão para e avisa, sem ajustar alíquota por conta própria.
- Posições antigas gravadas como `FIIs` não são reclassificadas. Um FI-Infra gravado como `FIIs` continua apurado a 20% até o titular editar a classe; a resposta da apuração ganha um aviso quando o catálogo disser que um ativo da classe `FIIs` tem `subType` diferente de `fii`. Campo aditivo; capturar o contrato e descrever para o app.

Como ficou na entrega, com os desvios:
- A leitura usa `BrapiCatalog.PeekAsync`, não `ReadAsync`: este coleta da BRAPI quando a lista guardada não é do dia, e a apuração não pode chamar a fonte. A porta é `IListedFundKindReader`. O catálogo é lido do banco uma vez por processo e fica em memória; a apuração não acrescenta leitura por ticker.
- FI-Infra e "a conferir" saem em `assessment.periods[].listedFunds`, lista nova com o mesmo formato de `balances`, nas modalidades `fi_infra` e `review`. O ganho isento está no mesmo campo `exempt`. Não entram em `balances` porque o app publicado quebra com uma modalidade que não conhece, e o IRRF e a perda do grupo comum passariam a depender dessas vendas.
- No mês com venda "a conferir", os totais do mês, `settlement.principal` e `settlement.outstanding` ficam nulos: a guia é uma só e o app leria zero como "Sem DARF". As modalidades conhecidas seguem calculadas, e os meses seguintes saem como provisórios até a abertura de janeiro ser informada.
- FI-Infra com custo desconhecido: resultado nulo e aviso, imposto zero, porque a alíquota é zero para qualquer resultado.
- Fundo gravado em `Fundos Listados` que o catálogo diz ser de outro tipo (`fii`, `etf`): "a conferir".
- O aviso de classe sai em `assessment.classNotices`.
- `tools/firestore/named.rules` não valida `assetClass`: a carteira só é gravada pela API e as Rules negam a escrita direta. Nada a mudar ali.
- A conferência por informes (`TaxReconciliation`) continua sem regra para a classe e a mostra como pendente.

## Onda 2 · Fechamentos, índices, Tesouro e calendário (depois de 1A e 1B)

Dono: `TwrMarketRefresh.cs`, `Infra/Jobs/BenchmarkHistory.cs`, `Intelligence/IfixHistory.cs`, `OfficialMarketCollector.cs`, `DadosDeMercadoService.Treasury.cs`, `FirestoreSharedMarketRepository.cs`.

### D2.1 Fechamento diário guardado

`dailyCloses` (hoje só Tesouro) passa a guardar, por ticker da B3 em carteira, `date`, `rawClose`, `adjustedClose` e `source`, dos últimos 10 anos, com atualização diária no job `sync-official`. O retorno diário e `wealth-daily` leem daí antes de pedir à rede. Com `rawClose` guardado, o corte de `TwrMarketRefresh` L31-34 (não preencher antes da liberação de preço porque a vela é ajustada) sai para os ativos da B3.

### D2.2 Fechamento mensal

Por 14 dias, o job grava em `monthlyCloses` o valor do COTAHIST e, ao lado, o `rawClose` da BRAPI do último pregão do mês (`brapiClose`). Relatório em `GET /api/v1/admin/market/closes/compare`: meses com diferença acima de 0,5%. Depois, a ordem vira BRAPI, COTAHIST para os tickers sem divergência; os demais ficam no COTAHIST. O COTAHIST continua sendo baixado, como conferência.

### D2.3 Índices de comparação

IFIX mensal e diário: BRAPI, com maisretorno de reserva. `^BVSP`: BRAPI, com Yahoo de reserva. `GET /api/v1/portfolio/benchmarks` ganha `IDIV` e `SMLL`.

### D2.4 Calendário e pregão

`/api/v2/market/calendar` (ano corrente e seguinte) guardado 24 h; é a fonte de "dia de pregão" da API, no lugar das regras por padrão de ticker, para ativos da B3. D2.1 de `pendencias-da-carteira` passa a ler daqui.

### D2.5 Tesouro de reserva

`BuildReferenceTreasury()` sai. Sem Tesouro Transparente e sem valor guardado de até 2 dias, `GET /treasury` usa `/api/v2/treasury/indicators`, com `provenance = brapi`. Sem nenhuma das duas, a rota devolve vazio com o motivo, nunca a tabela fixa.

### D2.6 Divergência de proventos visível

`GET /api/v1/admin/market/dividends/{ticker}/sources` passa a devolver `divergences[]` de 1B. A pendência `source_divergence` entra na leitura da carteira para o ticker afetado.

Contrato desta onda: `closes/compare`, `IDIV` e `SMLL`, `provenance = brapi`, `divergences`, `source_divergence`. Captura em `Tests/contracts.runtime.json` e atualização de `openapi.yaml` no app, no mesmo ciclo.

### Revisão da Onda 2 (31/12/2026)

O que o código de hoje já faz, o que muda e onde o plano cede ao código.

| Item | Já existe | Muda |
|---|---|---|
| D2.1 | `dailyCloses` guarda só Tesouro. `TwrMarketRefresh` pede um ano de velas por ativo e usa `close`, ajustado por desdobramento. | `DailyCloses` ganha `Adjusted`, opcional. `MarketProxyService.DailyCloses.cs` coleta e lê. `TwrMarketRefresh` lê o guardado antes da rede. `MarketRoutines` ganha o passo `brapi.dailyCloses`. |
| D2.2 | `monthlyCloses` guarda `closes`, `origins` e revisões do COTAHIST. | Mapa `brapiClose` ao lado, sem tocar em `closes`, `origins`, `revision` nem `updatedAt`. Leitor e rota `closes/compare`. |
| D2.3 | `GetCandlesAsync` já pede a BRAPI primeiro, e já conhece `IDIV` e `SMLL`. `BenchmarkHistory` pede o maisretorno antes para o IFIX. | `BenchmarkHistory`: BRAPI antes do maisretorno no IFIX, dois índices novos, rótulo da fonte do Ibovespa conforme quem respondeu. |
| D2.4 | `BrapiTradingCalendar` já lê `/market/calendar`, e a cotação, a sessão e o widget já o usam. | `DailyTwr` e a barra do dia em `MarketProxyService.BrapiPrices` deixam a regra fixa. O prazo de coleta de `BrapiOptionsReader` fica como está: errar ali custa um pedido, nunca uma data. |
| D2.5 | Sem Tesouro Transparente e sem valor de até 2 dias, sai a tabela fixa. | `DadosDeMercadoService.Treasury` pede a BRAPI. Sem ela, `bonds` vazio com `reason`. |
| D2.6 | 1B já grava as divergências em `corporateEvents`. Nenhuma rota as mostra. | `divergences` no diagnóstico e `sourceNotices` na leitura da carteira. |

Desvios do plano:

1. **Só o bruto entra no cálculo.** `adjustedClose` desconta também os proventos, e a carteira já soma os proventos à parte: usá-lo contaria a renda duas vezes. Ele fica guardado, para conferência.
2. **O corte não some para todos.** Sai para o ativo da B3 com fechamento bruto guardado. Sem ele, e no modo `yahoo`, valem as velas ajustadas e o corte de hoje. O preço da liberação continua a mandar no dia que ele tem.
3. **O ajustado muda para trás a cada provento.** A coleta diária pede dez dias a mais do que falta. Se o ajustado de um dia já guardado mudou, a série do ativo é lida de novo por inteiro.
4. **Primeira carga em lotes de 5, não de 20.** Dez anos de 20 ativos passam do que cabe em 5 s por tentativa.
5. **Calendário em memória por 7 dias, não 24 h.** Já é assim desde a 1A, e a rota não conta na cota. Só vale para os anos que o provedor publicou. Nos demais fica a regra do domínio. Tesouro e renda fixa seguem o dia útil bancário.
6. **A BRAPI não lista títulos em `/treasury/indicators`.** Os códigos vêm de `/treasury/list`, de que não há exemplo gravado. Resposta em outro formato conta como falha, e a rota devolve vazio.
7. **`source_divergence` é um aviso da leitura, não um dado da carteira.** Segue `liquidityNotices`: calculado na hora, nunca gravado nem exportado. Só `GET /portfolio` o traz.
8. **`source_unverified` fica fora.** O contrato desta onda não o prevê. Precisa de um recorte antes. Ver a proposta abaixo.

**Proposta para `source_unverified` (não implementada, decisão do titular).** Recontagem das gravações em 01/01/2027:

| Ativo | `verified: false` |
|---|---|
| ITUB4 | Só até 2015. Os 307 eventos depois disso são todos `true` |
| HGLG11 | Até fevereiro de 2017 |
| MXRF11 | Um, em junho de 2019 |
| MGLU3 | Nenhum |

Regra proposta: avisar só quando as três condições valem.

1. O evento traz `verified: false` escrito. Campo ausente não conta.
2. A data-com está no futuro ou nos últimos 12 meses.
3. Nenhum evento da B3 confirma o mesmo tipo, com data-com a até 5 dias e valor a até 2%.

O aviso não muda valor, precedência nem cálculo. A conta é determinística, mas a condição 1 não está provada: nenhuma gravação tem um `false` recente, e a documentação da BRAPI não diz se ele significa erro ou só conferência pendente. Sem isso, o aviso pode acusar um provento certo que acabou de ser anunciado.

Recomendação: não publicar o aviso. Antes, contar por um mês, sem dado do titular, quantos `false` recentes aparecem e quantos a B3 desmente.

`MARKET_B3_PRIMARY=yahoo` desliga a leitura e a coleta de D2.1 e D2.2, devolve o IFIX ao maisretorno e deixa `IDIV`, `SMLL` e o Tesouro de reserva sem dados. A tabela fixa não volta.

## Onda 3 · Limpeza (sozinha, por último)

- Sai o caminho do plano gratuito: degraus de formato (`fundamental=true`, formato aprendido por 24 h), "uma cotação por dia", "perfil a cada 7 dias", chamadas a `/api/quote/{ticker}` e `/api/quote/list`.
- `ParseBrapiCashDividends` sai quando nenhum documento tiver `RestatementRule = 1`.
- maisretorno sai se D2.3 ficar 30 dias sem usar a reserva.
- Expectativas de teste reescritas: só as de `tasks.md` 3.2.
- `validacao.md`: consumo real do ciclo por classe, lido de `/api/v2/user/usage`, contra a tabela 6 de `estudo.md`.

## Retorno

`MARKET_B3_PRIMARY=yahoo` no Cloud Run devolve a ordem antiga de cotação, velas, proventos novos e eventos, sem deploy de código. Fechamento mensal volta por `Market__PauseOfficialPublication`, que já existe.

## Validação

Aceite comum: `node tools/architecture/check.cjs`, `dotnet format CompreiNoTopo.sln --verify-no-changes --no-restore`, `dotnet build CompreiNoTopo.sln -c Release --no-restore` sem avisos, `dotnet test CompreiNoTopo.sln -c Release --no-build --filter 'Category!=Integration'` 100% verde, `python3 -m unittest discover -s tools/deploy -v` e `openspec validate --all --strict`.

Depois de cada onda 1 publicada: `Source` das respostas de `/quotes`, `/candles` e `/events` para um ticker de teste é `brapi`, e o consumo do dia fica abaixo do teto.
