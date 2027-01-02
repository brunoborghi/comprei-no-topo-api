# Design: Fundamentos pela BRAPI (API)

Ler antes `openspec/changes/brapi-fonte-principal/estudo.md`, `referencia-brapi.md` e `sondagem.md` da mesma pasta. Prefixos de caminho como em `brapi-fonte-principal/design.md`.

## Regras gerais

- As de `brapi-fonte-principal/design.md`.
- Percentual sai da API em pontos percentuais (18, não 0,18). Dinheiro de empresa sai em bilhões de reais, com o sufixo `Bn`, como o contrato atual.
- Nulo da fonte é nulo na resposta. Nunca zero.
- Toda resposta leva `source`, `fetchedAt` e, quando o dado tem competência, `referenceDate`.
- As ondas 1 a 5 só mexem nos arquivos de que são donas. `BrapiClient.cs`, `BrapiModels.cs`, DTOs, `access.csv`, `contracts.runtime.json`, `ServiceCollectionExtensions.cs` e o `openapi.yaml` do app são da Onda 0.

## Onda 0 · Contrato e rotas vazias (sozinha)

Cria tudo que as ondas seguintes compartilhariam:

- Métodos e modelos em `Infra/Market/Brapi/BrapiClient.cs` e `BrapiModels.cs` para: `income-statement`, `balance-sheet`, `cash-flow`, `financial-data` (`mode=history`), `statistics`, `fii/indicators`, `fii/indicators/history`, `fii/properties`, `fii/properties/history`, `fii/portfolio`, `stocks/screener`, `funds/screener`, `funds/holdings`.
- DTOs em `App/DTOs/FundamentalsReadingsDtos.cs`, com as formas abaixo.
- Um arquivo de rotas por leitura em `Api/Endpoints/Market/`: `FinancialsEndpoints.cs` (o tratador sai de `MarketAndIntelligenceEndpoints.cs` L246), `FiiEndpoints.cs`, `ScreenerEndpoints.cs`; e `Api/Endpoints/PortfolioExposureEndpoints.cs`.
- Uma classe leitora por rota, já registrada, devolvendo `404` com `reason = not_available`: `BrapiFinancialsReader`, `BrapiFiiReader`, `BrapiScreenerReader` (em `Infra/Market/Brapi/`) e `PortfolioExposure` (em `App/UseCases/Portfolio/`). As ondas 1 a 4 preenchem o corpo.
- Rotas novas em `Api/Security/access.csv`, política `AllowlistedInvestor`; a de comparação, `admin`.
- Captura de `Tests/contracts.runtime.json` e `openapi.yaml` no app.

### Formas

`GET /api/v1/market/financials/{ticker}?period=annual|quarterly` (apelido `/api/market/...`). É `CvmFinancialsPayload` com acréscimos:

| Campo | Regra |
|---|---|
| `period` | `annual` (padrão) ou `quarterly` |
| `source` | `brapi` |
| `incomes[]`, `balances[]`, `cashFlows[]` | ganham `endDate`, `filingDate` (nulo antes de 2011) e `consolidation` |
| `incomes[].epsBrl` | lucro por ação do período |
| `ratios` | os campos atuais; `asOf` novo |
| `documents[]` | vazio; a BRAPI não traz documentos |

Anual: 10 exercícios. Trimestral: 12 trimestres isolados.

`GET /api/v1/market/fii/{ticker}`:

```
ticker, name, cnpj, segmentType, segment, managementType, source, fetchedAt, reasons[]
indicators { asOfDate, price, navPerShare, pvp, dividendYield12mPct, dividendYield1mPct,
             totalInvestors, equityBn }
history[]  { referenceDate, pvp, dividendYield12mPct, navPerShare, totalInvestors }   // mensal, até 60 meses
vacancy    { referenceDate, vacancyPct, averageVacancyPct, propertyCount, totalAreaM2 }
vacancyHistory[] { referenceDate, vacancyPct }                                        // trimestral
properties[] { name, propertyClass, areaM2, vacancyPct, delinquencyPct, revenueSharePct }  // até 50, por peso na receita
allocations { referenceDate, items[] { assetClass, valueBn, sharePct } }
```

`GET /api/v1/market/screener`:

- Parâmetros: `market` (`acoes`, `fiis`, `fundos-listados`), `search`, `sector`, `sortBy`, `sortOrder`, `page`, `limit` (até 60) e `{chave}Min`, `{chave}Max`.
- Chaves de ações: `pl`, `pvp`, `dividendYieldPct`, `roePct`, `netMarginPct`, `ebitdaMarginPct`, `netDebtToEbitda`, `evEbitda`, `revenueGrowthPct`, `marketCapBn`.
- Chaves de FIIs e de Fundos Listados: `pvp`, `dividendYieldPct`, `lastDividend`, `equityBn`, `totalInvestors`, `dailyTradedValueMn`, `change12mPct`.
- Chave fora da lista: `400` com a lista aceita.
- Resposta: `items[] { symbol, name, assetClass, sector, price, changePct, metrics{chave: valor} }`, `totalCount`, `page`, `hasMore`, `sectors[]`, `source`, `fetchedAt`.

`GET /api/v1/portfolio/exposure`:

```
asOf, coveragePct, source, reasons[]
companies[]    { symbol, name, weightPct, directPct, indirectPct, via[] }   // até 30
sectors[]      { name, weightPct }
countries[]    { name, weightPct }
funds[]        { symbol, referenceDate, covered }
```

Só percentuais. Nenhum valor em reais.

`GET /api/v1/admin/market/fundamentals/compare`: por indicador, `compared`, `medianDiffPct`, `above5Pct[]` (tickers), `since`, `until`.

`FundamentusRow` e a resposta de `/fundamentals/{ticker}` não mudam de forma. `Source` ganha o valor `brapi`.

### Como ficou (30/12/2026)

As ondas 1 a 5 preenchem estes arquivos, já registrados. Construtor novo não pede mudança no registro.

| Onda | Porta em `App/Abstractions/FundamentalsReadings.cs` | Arquivos de que a onda é dona |
|---|---|---|
| 1 | `IFinancialStatementsReader` | `Infra/Market/Brapi/BrapiFinancialsReader.cs`, `App/UseCases/Market/AnalyzeAsset.cs` |
| 2 | `IRealEstateFundReader` | `Infra/Market/Brapi/BrapiFiiReader.cs` |
| 3 | `IScreenerReader` | `Infra/Market/Brapi/BrapiScreenerReader.cs` |
| 4 | `IPortfolioExposure`, `IFundHoldingsReader` | `App/UseCases/Portfolio/PortfolioExposure.cs`, `Infra/Market/Brapi/BrapiHoldingsReader.cs` |
| 5 | `IFundamentalsComparisonReader` | `Infra/Jobs/FundamentalsComparisonReader.cs`, `Infra/Jobs/FundamentalsWorker.cs`, `Infra/Jobs/PortfolioFundamentalsWorker.cs`, `Infra/Jobs/MarketEnrichment.cs` e a leitura de `/fundamentals/{ticker}` |

- O leitor devolve `SourceReading<T>`: o valor, ou `new(ReadingReasons.…)` com o motivo. A rota já traduz para `200` ou `404 { reason, error }`.
- A validação do pedido já está nas rotas: período, ticker, mercado, chaves, ordenação e limites do buscador. O leitor recebe `ScreenerQuery` conferida, com os limites em pontos percentuais.
- Cada onda acrescenta os próprios testes em arquivo novo. Em `FundamentalsReadingsHttpTests`, o teste `…NotFilledYet` de cada rota prova que ela está vazia: a onda que preenche a rota remove só o dela.

### Desvios em relação ao que estava escrito

1. **`/financials` em produção.** O `404` é incondicional: o construtor usado no registro não carrega o arquivo antigo. As duas rotas que já existiam eram `/api/market/financials` e `/api/v1/intelligence/financials`; `/api/v1/market/financials` é nova. As três respondem igual. O `400` e o texto de `error` não mudaram; o `404` ganhou `reason`.
2. **Campos que passam a aceitar nulo.** `revenueBn`, `netIncomeBn` e os quatro do fluxo de caixa eram obrigatórios. Sem isso, nulo da fonte viraria zero ou a linha sumiria. O app já os lê como opcionais.
3. **`equityBn` = `shareholdersEquity`.** `totalStockholderEquity` vem nulo em todas as linhas gravadas de PETR4 e ITUB4. `shareholdersEquity` inclui a participação de minoritários; sem ela, `controllerShareholdersEquity`.
4. **`epsBrl` = `basicEarningsPerCommonShare`.** `earningsPerShare` vem nulo. No quarto trimestre isolado a fonte não publica o valor: fica nulo.
5. **Fundo de papel pode ter imóveis.** MXRF11 tem `segmentType = papel` e 18 imóveis, sem taxa de vacância. `no_properties` depende da lista de imóveis, não do tipo. Com imóveis e sem taxa, `vacancy` vem com as taxas nulas.
6. **Alocação sem valor.** Em `fii/portfolio`, a classe `real_estate` traz a contagem e `value` nulo. `valueBn` e `sharePct` ficam nulos nela, e as frações das demais não podem ser lidas como parte do fundo inteiro.
7. **`sectors[]` do buscador.** A BRAPI não devolve a lista de setores em nenhum dos dois buscadores. Sai do catálogo guardado (`BrapiCatalog`), e o filtro da BRAPI usa o nome do setor em inglês. Para FII não há `sector`: o cliente envia o valor em `segment`, que exige o nome exato.
8. **Ordenação.** `sortBy` aceita as chaves do mercado e as colunas `symbol`, `name`, `price` e `changePct`. Padrão: `marketCapBn` em ações e `dailyTradedValueMn` em FIIs, decrescente. `limit` acima de 60 vira 60, como no catálogo. O `400` traz `error`, `parameter` e `accepted[]`.
9. **`exposure` ganhou `fetchedAt`,** pela regra geral. `companies[].symbol` aceita nulo: empresa estrangeira pode vir sem código.
10. **Comparação.** A resposta é `{ indicators[] }`, cada item com `indicator` e os campos acima.
11. **Apelidos.** `/fii/{ticker}` e `/screener` também respondem em `/api/market`, o prefixo que o app usa.
12. **Guarda compartilhada.** `ISharedMarketRepository` já tem `GetSharedListAsync` e `SaveSharedListAsync`, por nome. As ondas usam essas duas, com nomes como `financials-{ticker}-annual`, em vez de coleções próprias. Assim nenhuma onda mexe no repositório, que é compartilhado. O documento fica em `market/shared/catalog/_{nome}-{parte}`.
13. **Classe de cota.** Demonstrações, FII e composição são `Detail`. Os buscadores são `Profile`, porque alimentam os indicadores.
14. **Caminho.** `AnalyzeAsset.cs` fica em `App/UseCases/Market/`. Ele exige também `Method = "annual.v1"`.

### Não verificado

`stocks/screener`, `funds/screener` e `funds/holdings` recusam pedido sem chave. Os modelos seguem `openapi.json` da BRAPI, lido em 30/12/2026, e os testes usam resposta sintética. As três entraram em `BrapiLiveProbeTests`, para gravar na próxima rodada com chave. As ondas 3 e 4 conferem a gravação antes de publicar.

## Onda 1 · Resultados

Dono: `Infra/Market/Brapi/BrapiFinancialsReader.cs`, `App/UseCases/Market/AnalyzeAsset.cs`.

- Quatro chamadas por ticker e período: `income-statement`, `balance-sheet`, `cash-flow`, `financial-data?mode=history`. Guardado 24 h em memória e 7 dias na lista compartilhada `financials-{ticker}-annual` e `-quarterly`.
- Mapa: `revenueBn` = `totalRevenue`; `grossProfitBn` = `grossProfit`; `ebitBn` = `ebit`; `ebitdaBn` = `cleanEbitda`; `netIncomeBn` = `netIncome`; `totalAssetsBn` = `totalAssets`; `cashAndEquivalentsBn` = `cash` + `shortTermInvestments`; `grossDebtBn` = `loansAndFinancing` + `longTermLoansAndFinancing`; `netDebtBn` = dívida bruta menos caixa; `equityBn` = `shareholdersEquity`; `epsBrl` = `basicEarningsPerCommonShare`; `operatingCfBn`, `investingCfBn`, `financingCfBn`, `freeCashFlowBn` dos campos de mesmo sentido.
- `ratios`: `roePct`, `roicPct`, `netMarginPct`, `ebitdaMarginPct`, `netDebtToEbitda`, `currentLiquidity` de `financial-data`. Banco e seguradora: `roicPct` e os de dívida ficam nulos, com o motivo em `reasons`.
- CAGR de 5 anos: só com seis exercícios positivos seguidos, como a regra atual.
- Só para ações, units e BDRs da B3. Outras classes: `404` com `reason = not_applicable`.
- `AnalyzeAsset` passa a aceitar demonstrações com `Source = "brapi"`.

Testes: ticker de teste devolve 10 exercícios; trimestre isolado, não acumulado; banco com `roicPct` nulo e motivo; segunda leitura no dia não chama a BRAPI; cota abaixo de 10% devolve o guardado.

### Como ficou (30/12/2026)

- **Classe.** Vem do `subType` do catálogo (`BrapiCatalog`). Sem o ticker no catálogo, os finais 3 a 8 e os de BDR são consultados; final 11 pode ser unit ou fundo, e a resposta é `not_available`, sem consulta.
- **Tudo ou nada.** Se uma das quatro consultas falha, nada é gravado. Sai o guardado, com a data original, mesmo com mais de 7 dias; sem guardado, `not_available`. Nova tentativa em 15 minutos.
- **Validade.** A lista compartilhada vale 7 dias, então um resultado novo pode levar até 7 dias para aparecer.
- **Custo.** 4 consultas `Detail` por ticker e período a cada 7 dias (até 8 se todas repetirem). Uma leitura e uma gravação de um documento na lista compartilhada, sem índice novo. Nada roda depois da resposta.
- **Ordem.** Do período mais antigo para o mais recente, como o app já lê. `incomes[].period` é `Anual` ou `3T25`. `method` é `annual.v1` ou `quarterly.v1`.
- **Indicadores trimestrais.** `financial-data?mode=history&period=quarterly` já traz os 12 meses encerrados no trimestre (conferido em PETR4). O CAGR só existe na leitura anual.
- **Banco.** Reconhecido pelo plano de contas: sem `ebit` e sem empréstimos. Além de ROIC e dívida, `currentLiquidity` e `ebitdaMarginPct` ficam nulos com `financial_institution`: o `currentRatio` do ITUB4 é o ativo total sobre o passivo total. O caixa do banco é só `cash`, porque `shortTermInvestments` não existe no plano dele. Seguradora é reconhecida pelo setor do catálogo.
- **BDR.** As demonstrações vêm da SEC e a BRAPI não documenta a moeda. Como o contrato é em reais, os valores em dinheiro saem nulos, com `reasons.amounts = currency_unverified`. Margens, retornos e CAGR saem normalmente.
- **Soma.** Caixa e dívida bruta com uma das parcelas nula ficam nulos.
- **Travas.** `DISABLED_FUNDAMENTALS` e `OfficialIndicators.Restricted` valem na saída (`disabled`, `restricted`). `lpa` esconde `epsBrl`.
- **Análise por IA.** `AnalyzeAsset` lê de `IFinancialStatementsReader`; o leitor antigo de arquivos não tem dado em produção. A origem `dump` continua aceita.

## Onda 2 · FII

Dono: `Infra/Market/Brapi/BrapiFiiReader.cs`.

- Chamadas: `fii/indicators`, `fii/indicators/history` (60 meses), `fii/properties`, `fii/properties/history`, `fii/portfolio?include=allocations`. Guardado 24 h; imóveis e alocação, 7 dias, na lista compartilhada `fii-{ticker}`.
- Taxas da BRAPI são frações: multiplicar por 100.
- Fundo sem imóveis: `vacancy` nulo e `reasons` com `no_properties`. Com imóveis e sem taxa: `vacancy` com as taxas nulas.
- Ticker que não é FII: `404` com `reason = not_applicable`.

Testes: fundo de tijolo com vacância e imóveis ordenados por peso; fundo de papel sem vacância; histórico mensal em ordem crescente; data de referência presente em cada bloco.

Como ficou (30/12/2026):

- O tipo vem do catálogo guardado (`subType`). Outro tipo, inclusive `fi-infra` e `fi-agro`, recebe `not_applicable` sem gastar cota. Ticker sem tipo no catálogo é perguntado à BRAPI; se ela não o conhece, a resposta é `not_available`, porque ninguém disse que ele é de outra classe.
- Cada um dos cinco blocos guarda a própria hora de coleta. Bloco que falhou é servido como estava, ou vem ausente com `not_available` em `reasons`, e é pedido de novo, sozinho, depois de 5 minutos. Falha em `fii/properties` não vira `no_properties`.
- `fetchedAt` é a coleta mais antiga entre indicadores e histórico. Imóveis e alocação podem ter até 7 dias a mais e se datam por `referenceDate`.
- `sharePct` da alocação é sobre a soma das classes com valor declarado (desvio 6).
- `vacancyHistory` cobre os mesmos 60 meses do histórico. Imóvel sem nome vem como "Imóvel confidencial" ou "Imóvel sem nome".

## Onda 3 · Buscador

Dono: `Infra/Market/Brapi/BrapiScreenerReader.cs`.

- `market=acoes` chama `stocks/screener`; `market=fiis` chama `funds/screener?assetType=fii`.
- Tradução das chaves: `pl` = `trailingPE`; `pvp` = `priceToBook` ou `priceToNav`; `dividendYieldPct` = `dividendYield` × 100; `roePct` = `returnOnEquity` × 100; `netMarginPct` = `netMargin` × 100; `ebitdaMarginPct` = `ebitdaMargin` × 100; `evEbitda` = `enterpriseToEbitda`; `revenueGrowthPct` = `revenueGrowth` × 100; `marketCapBn` = `marketCap` / 1e9; `dailyTradedValueMn` = `averageDailyTradedValue` / 1e6; `change12mPct` = `priceChange12m` × 100. Os limites `Min` e `Max` recebidos em pontos percentuais são convertidos para fração antes de ir à BRAPI.
- Guardado 15 min por combinação de parâmetros, com no máximo 200 combinações em memória (`BoundedCache.Store`).
- Indicador oculto por `OfficialIndicators.Restricted` sai nulo em `metrics`, e o ativo não é devolvido quando o filtro é por esse indicador.

Testes: filtro `roePctMin=15` envia `returnOnEquityMin=0.15`; chave desconhecida devolve `400`; mesma consulta em 15 min não chama a BRAPI; indicador restrito não vaza.

### Como ficou (30/12/2026)

- **O que vai à BRAPI.** Só os limites. O leitor pede todas as páginas do que passa por eles (`limit=200`, por `symbol`), e classe, setor, texto, ordem e página são resolvidos na API. Com uma página da BRAPI por página do app, o total contaria ativos retirados aqui e a ordem por um indicador restrito mostraria a posição dele.
- **Guardado.** 15 min por mercado e limites, em cache próprio de 200 combinações, para não disputar as 512 entradas do cache comum. Mudar página, ordem, setor ou texto não consome cota. Pedidos simultâneos iguais dividem as chamadas.
- **Cota.** Uma chamada por 200 linhas. Pelo catálogo público de 30/12/2026 (331 FIIs; 759 linhas de ações, das quais 389 fracionárias): 2 por consulta de FIIs e de 2 a 4 por consulta de ações sem limites; com limites, em geral 1. O número real depende de o buscador devolver ou não os fracionários.
- **Do catálogo guardado:** classe, nome, setor da B3 e situação ativa. A linha da BRAPI só vale para o ativo que ainda não está no catálogo. **Da BRAPI:** preço, variação e indicadores.
- **Setor de FII.** Nenhum dos 331 FIIs do catálogo tem setor da B3. `sector` e `sectors[]` de FII são o segmento da CVM, que vem em `fund.segment`. O desvio 7 continua valendo para ações.
- **`sectors[]`** traz os setores do que passa pelos limites, antes do setor e do texto escolhidos.
- **Falha.** Uma página sem resposta derruba a leitura inteira: `404 not_available`, com o motivo no log, e nada é guardado.
- **Fundos Listados** (decisão do titular em 30/12/2026, depois da Onda 0): `market=fundos-listados`, com as chaves e a ordem padrão de FII. O leitor chama `funds/screener` uma vez por tipo (`fiinfra`, `fiagro`, `fip`, `fidc`): 4 chamadas por conjunto de limites, porque os 93 fundos cabem em uma página por tipo. Um tipo sem resposta derruba a leitura. Nenhum deles tem setor da B3, então `sector` e `sectors[]` são o tipo, com o nome do catálogo: `FI-INFRA`, `FI-AGRO`, `FIP`, `FIDC`. A captura do contrato não muda, porque `market` é texto nela; muda o `openapi.yaml` do app.

### Conferido com a chave (31/12/2026)

`BrapiLiveProbeTests`, rodado pelo titular depois da publicação. As respostas de PETR4 e HGLG11 estão em `Tests/Fixtures/brapi/v2/*-screener.*` e os testes do leitor passam a lê-las.

- Busca sem resultado responde `200` com `results: []` e `totalItems: 0`. Os limites, `sortBy=symbol` e `limit=200` são aceitos, e os percentuais são frações.
- **Tamanho sem limites:** 375 linhas de ações, das quais 4 fracionárias, em 2 páginas; 330 FIIs em 2 páginas; 34 FI-Infra, 40 Fiagro, 17 FIP e 1 FIDC, em uma página cada. O custo por consulta é de 2 chamadas em ações, 2 em FIIs e 4 em Fundos Listados.
- **Sem dado na fonte:** nenhum FIP ou FIDC tem `priceToNav`, `equity` ou `totalInvestors`, então um limite por um deles exclui todos. `dividendYield` veio em 226 das 375 linhas de ações.

## Onda 4 · Exposição real

Dono: `App/UseCases/Portfolio/PortfolioExposure.cs`, `Infra/Market/Brapi/BrapiHoldingsReader.cs`.

- Para cada ETF ou fundo listado em carteira, `funds/holdings?view=lookthrough&limit=500`, guardado 30 dias na lista compartilhada `holdings-{symbol}`. **Só o código do fundo vai à BRAPI.** `funds/exposure` não é usado, porque exigiria enviar o peso de cada posição.
- Peso de cada posição: saldo em reais sobre o total da carteira, da leitura já publicada.
- `companies`: peso direto (ação em carteira) mais indireto (peso do fundo × peso da empresa no fundo). `via` lista os fundos.
- `coveragePct`: parte da carteira com composição conhecida. Renda fixa, Tesouro, previdência, cripto e FII entram como a própria classe, fora de `companies`.
- Fundo sem composição: `covered = false` e `reasons` com `holdings_unavailable`.

Como ficou:

- **Cobertura.** Os setores e os países somam `coveragePct`. O que não abriu fica fora dos dois: fundo sem composição, fundo que a fonte deixou fechado dentro de outro, posição confidencial e linha sem classe ou sem peso.
- **Motivos novos em `reasons`.** `holdings_partial`: o que abriu fica a mais de 1 ponto de 100%. `holdings_stale`: data de referência com mais de 180 dias, ou ausente. `positions_unpriced`: posição sem valor, fora do total. A forma da resposta não muda.
- **Soma acima de 100%.** A composição é reduzida ao peso do fundo.
- **Empresa.** Os papéis da B3 com os mesmos quatro primeiros caracteres são uma empresa. BDR e a ação estrangeira correspondente ficam separados: a fonte não os liga.
- **Quem é fundo.** O catálogo da B3 decide antes da classe do livro. BDR de final 39 é de ETF e é consultado. Fundo de outra bolsa não é consultado e aparece sem composição.
- **Setor.** O do catálogo da B3; sem ele, o da BRAPI traduzido; sem os dois, `Sem classificação`. Porta `IListedSectorReader`, com uma linha de registro.
- **Fundo desconhecido da fonte:** nova consulta em 7 dias. Falha: 5 minutos, ou 6 horas depois da primeira página, com a última composição guardada em uso.
- **Fundo grande.** Até 25 páginas de 500. Linha abaixo de 0,01% do fundo mantém peso, setor e país e perde o nome.
- **`asOf` e `fetchedAt`** são da leitura publicada da carteira. A data de cada composição está em `funds[].referenceDate`.

Testes com carteira sintética: ação direta mais ETF que a contém somam; fundo sem composição reduz a cobertura; nenhuma requisição à BRAPI carrega peso ou valor.

### Conferido com a chave (31/12/2026)

As respostas reais estão em `Tests/Fixtures/brapi/v2/funds-holdings.*` e os testes passam a lê-las. As de `WRLD11` (páginas 1 e 20) foram reduzidas de 500 para 22 e 13 linhas, inteiras e na ordem, sem mudar mais nada: ficaram as maiores, as menores, as de peso zero, as sem código, as do Brasil e as de código repetido.

- **Certo.** Pesos em pontos percentuais, somando 100; dívida negativa; data de referência; nome do país. ETF de ações, fundo de debêntures e ETF global abrem inteiros.
- **Sem composição.** FII, BDR de ETF e código desconhecido respondem `200` com `funds: []`, e não `404`. Saem como fundo não coberto e só são pedidos de novo em 7 dias.
- **Corrigido: FII informado como ação.** `XFIX11` traz 44 linhas, 31% do fundo, com `assetClass: equity`, sem código, e nome como "Ações - BTLG11" ou "Recibo - KNSC13". Apareciam como empresas. O código passa a ser lido do nome, e o catálogo diz que é FII. Vale também para a composição já guardada.
- **Corrigido: código repetido entre países.** No ETF global, `SU` é de Schneider (França) e Suncor (Canadá), e `BN` é de Danone e Brookfield. Eram somadas como uma empresa. Quando o mesmo fundo mostra o código em dois países, o país passa a separar. Uma ação em carteira com um desses códigos fica separada das duas, porque a fonte não diz de qual é.
- **Sem exemplo real:** posição confidencial com peso, `node` de tipo `etfBdr` ou `foreignFund`, linha sem peso ou sem classe, data de referência ausente.

**Custo de um fundo grande.** `WRLD11` tem 10.177 posições em 21 páginas; as 500 maiores somam 73%.

| Situação | Pedidos |
|---|---|
| Leitura sem nada guardado | 21 por esse fundo, 4 de cada vez; 1 por fundo de até 500 linhas |
| Leituras seguintes, de qualquer titular ou instância | 0 por 30 dias |
| Uma página depois da primeira não vem | até 21, sem guardar nada, e de novo depois de 6 horas |

- Em condição normal são 21 de 12.000 pedidos do dia, uma vez por mês: 0,2%.
- **Falha depois da primeira página** (decisão do titular em 31/12/2026): nova tentativa em 6 horas, com a última composição guardada em uso, ou o fundo sem composição se não houver. São no máximo 4 tentativas por dia, 84 pedidos por instância. Com os 5 minutos de antes seriam 288 tentativas e cerca de 6.050 pedidos, metade do teto diário, que a classe `detail` divide com as cotações.
- **Falha na primeira página:** continua em 5 minutos, com um pedido por tentativa.
- **Em aberto:** se quem pediu desiste no meio, as páginas já lidas se perdem e a próxima leitura começa do zero, sem espera. Terminar a coleta mesmo assim não foi implementado.

## Onda 5 · Indicadores e relatório da raspagem

Dono: `Infra/Jobs/FundamentalsWorker.cs`, `Infra/Jobs/PortfolioFundamentalsWorker.cs`, `Infra/Jobs/MarketEnrichment.cs`, a leitura de `/fundamentals/{ticker}` e `Infra/Jobs/FundamentalsComparisonReader.cs`.

- O job `sync-fundamentals` ganha o passo BRAPI antes dos demais: `stocks/screener` e `funds/screener?assetType=fii`, paginados até o fim, gravados em `marketFundamentals/brapi-stocks` e `marketFundamentals/brapi-fiis`. Para as posições em carteira, completa com `financial-data` (ROIC) e, para FIIs, com a vacância da Onda 2.
- `FundamentusRow`: `pl`, `pvp`, `roePct`, `dividendYieldPct`, `evEbitda`, `roicPct`, `lpa`, `vpa` da BRAPI; `vacancyPct` de `fii/properties`; `ffoYieldPct` ausente.
- Ordem em `/fundamentals/{ticker}` para ações e FIIs da B3: BRAPI; depois o cálculo CVM e B3. O cálculo próprio continua rodando e preenche `Checks`: diferença relativa acima de 5% marca o indicador como divergente, sem trocar o valor.
- Por 14 dias a raspagem continua rodando, sem alimentar a resposta, e cada coleta grava a diferença por indicador em `marketFundamentals/_compare`. `fundamentals/compare` lê daí.

Como ficou na entrega, com os desvios:

- **Ordem por indicador.** `pl`, `pvp`, `roePct`, `dividendYieldPct`, `evEbitda`, `lpa` e `vpa`: buscadores da BRAPI, depois CVM e B3. `roicPct`: `financial-data`, depois CVM e B3. `vacancyPct`: `fii/properties`, depois o relatório do gestor em `appsettings.json`. `ffoYieldPct`: ausente. O cálculo próprio ocupa o lugar de um valor que falta na BRAPI ou de uma coleta com mais de um dia. `source` traz as fontes que de fato saíram, como `brapi` ou `brapi+CVM+B3`, e `checks[].selected` a de cada indicador.
- **Nada raspado na resposta.** `sources[]` traz só a BRAPI. O cálculo próprio usa o Investidor10 em parte do DY e do EV/EBITDA; esses valores saem da resposta de `/fundamentals/{ticker}`.
- **Indicador restrito.** O valor da BRAPI também é retido, inclusive em `sources[]`. A exceção conferida continua valendo só para o número do cálculo próprio.
- **Diferença.** Relativa ao maior dos dois em módulo. Até 0,01 conta como zero. Vale para `checks` e para o relatório, e também para percentuais.
- **Complemento por posição.** ROIC e vacância ficam em `marketFundamentals/brapi-complements`, com validade de 7 dias, e são pedidos uma vez por janela de seis horas, só para os ativos que o buscador trouxe: um código de outra rota faz a BRAPI recusar o lote inteiro. Com a classe fechada pela cota, o pedido é adiado com aviso, sem contar como falha.
- **Diferenças por dia.** Um documento por dia em `marketFundamentals/_compare/days/{dia}`. Um documento só passaria do limite do Firestore em 14 dias. A leitura traz até 46 documentos. A Onda 6 apaga a coleção.
- **Só a mesma coleta.** O par exige as duas leituras com até uma hora entre elas. O preço muda os múltiplos, e uma página lida horas antes mediria o mercado.
- **Zero na página.** Múltiplo, retorno, LPA e VPA iguais a zero são tratados como ausentes, porque o Fundamentus escreve assim o que não tem. DY e vacância zero são valores.
- **Posição atualizada.** `missing` passa a contar a posição sem dado da BRAPI nem do cálculo próprio. Antes, ter só a página raspada bastava. A resposta de `sync-fundamentals` é `503` quando uma das tabelas falha, a BRAPI incluída, depois de rodar todo o resto.

Fica fora desta onda, porque os arquivos não são dela, e precisa ser resolvido antes da Onda 6:

- `GET /portfolio/fundamentals` (`OfficialMarketCollector`) ainda responde pelo cálculo próprio, com DY e EV/EBITDA completados pelo Investidor10.
- `GET /profile/{ticker}` (`QueryAssetProfile`) prefere o cálculo próprio à BRAPI quando os dois existem. É a rota que o app usa.
- O CNPJ que liga a ação à CVM vem do Investidor10, fora os onze tickers fixados no código. `stocks/profile` traz o CNPJ, e o modelo do cliente ainda não o lê.

## Onda 5B · Tirar a raspagem do caminho do CNPJ e das rotas do app (sozinha, antes da Onda 6)

Fecha os três itens que a Onda 5 deixou de fora. Sem ela, desligar a raspagem tira o CNPJ de quase todas as ações, e com ele a conferência contra a CVM, e muda o que `/profile` e `/portfolio/fundamentals` respondem.

Dono: `Infra/Market/Brapi/BrapiModels.cs` e `BrapiClient.cs` (só o CNPJ de `stocks/profile`), `Infra/Jobs/BrapiIndicators.cs`, `Infra/Jobs/PortfolioFundamentalsWorker.cs`, `Infra/Jobs/OfficialMarketCollector.cs`, `Application/UseCases/Market/QueryAssetProfile*.cs` e `ConsolidatedMarket.cs`.

**CNPJ**

- Ordem das fontes do CNPJ de uma ação: os tickers fixados no código, depois o documento já conciliado com a CVM (`official.IssuerId`), depois `stocks/profile` da BRAPI, e a página raspada por último. Com a raspagem desligada, a quarta fonte some e nada mais muda.
- O CNPJ da BRAPI passa pela mesma validação de dígitos de `MarketPage.ValidCnpj` e pela mesma normalização de `BrapiIndicators.Cnpj`. CNPJ inválido é ausente. `ValidCnpj` é privado em `MarketPage`, que sai na Onda 6: a validação muda para um lugar que fica, sem mudar a regra.
- Guardado junto do complemento por posição (`marketFundamentals/brapi-complements`), com a mesma validade de 7 dias. O CNPJ de uma empresa não muda: um pedido por ativo a cada 7 dias, dentro do orçamento de fundamentos, sem pedido novo quando o complemento já foi lido na janela.
- Conflito: CNPJ da BRAPI diferente do conciliado com a CVM não troca a identidade. Vale o da CVM, e `IdentityStatus` fica `conflict`, como hoje acontece entre páginas.
- Medida antes de desligar: `fundamentals/compare` ganha `identity`, com a contagem das posições de ação por origem do CNPJ (`pinned`, `official`, `brapi`, `page`, `missing`) e a lista dos tickers em que a BRAPI e a página diferem. A Onda 6 só começa com `page` em zero e `missing` igual ao de hoje ou menor.

**Rotas que o app usa**

- `GET /profile/{ticker}`: para os indicadores que a Onda 5 já serve pela BRAPI, a ordem passa a ser a de `/fundamentals/{ticker}`: BRAPI na frente, cálculo próprio como conferência. Indicador retido continua retido. Os campos e os nomes da resposta não mudam.
- `GET /portfolio/fundamentals`: mesma ordem, e ganha `checks` por posição, no formato de `/fundamentals/{ticker}`, para o app marcar o divergente nas colunas. É campo novo: captura, SHA-256 e `openapi.yaml` no app no mesmo ciclo.
- DY e EV/EBITDA deixam de ser completados pelo Investidor10 nas duas rotas. Sem BRAPI e sem cálculo próprio, o indicador é ausente, com motivo.
- P/VP e valor patrimonial por cota de FII em `/profile/{ticker}` vêm de `indicators.pvp` e `indicators.navPerShare` da leitura de FII, e deixam de depender da base consolidada das últimas 24 horas.

**Testes**

- CNPJ: cada degrau da ordem, CNPJ inválido, conflito com a CVM, e a raspagem desligada por `DISABLED_MARKET_ADAPTERS` sem perder o CNPJ de um ticker fora dos fixados.
- Rotas: BRAPI e cálculo próprio presentes, só um deles, nenhum, indicador retido e divergente; FII com e sem a leitura de FII.
- A resposta de `/profile/{ticker}` para um ticker dos EUA e para cripto não muda.

Como ficou na entrega (31/12/2026), com os desvios:

- **Arquivos fora da lista de donos.** O complemento é guardado em `FundamentalsWorker.cs` e o relatório é gravado e lido em `FundamentalsComparisonReader.cs`. A montagem da resposta, comum às três rotas, fica em `MarketEnrichment.Answer`. Os campos novos ficam em `FundamentalsReadingsDtos.cs` e `OfficialIndicators.cs`. A validação dos dígitos e a ordem das fontes ficam em `IssuerIdentity.cs`, novo. `FundamentusRow.Fill` perdeu o único uso e saiu.
- **Conflito.** Vale só para ação e só contra a BRAPI. O CNPJ é o do documento da CVM, mesmo com o documento vencido, e `identityStatus` é `conflict`. Os indicadores da BRAPI continuam saindo e o cálculo próprio continua conferindo. Entre páginas, o conflito ainda apaga os valores, como antes.
- **Diferença não interrompe mais a coleta.** Antes, um ticker fixado com CNPJ diferente do da página ficava sem cálculo próprio. Agora vale a ordem das fontes. Conflito entre as duas páginas só interrompe quando nada melhor é conhecido. FII não mudou.
- **Validade do CNPJ.** Conta em separado (`CnpjAt`), porque o ROIC é pedido a cada janela de seis horas. Resposta sem CNPJ, ou com CNPJ inválido, também vale 7 dias. Se a BRAPI recusar a renovação, o CNPJ conhecido continua e o pedido se repete na janela seguinte. Essa recusa gera aviso e não conta a posição como pendente.
- **Só o que o buscador trouxe.** O CNPJ segue a regra do complemento: ação fora do buscador da BRAPI não é pedida, e fica com as outras fontes.
- **`identity`.** Contagem do último dia com coleta, um ativo por posição de ação, sem repetir entre titulares. Uma posição cuja coleta falhou não é contada: a soma das cinco origens precisa bater com o número de ações em carteira. `divergent` lista os ativos em que alguma página traz CNPJ diferente do da BRAPI. A origem é a do momento da coleta: depois da primeira conciliação, o ativo passa a `official`, qualquer que tenha sido a origem antes.
- **`checks` por posição.** Vem em toda linha de `/portfolio/fundamentals`, vazio em classes sem BRAPI. O campo está em `OfficialIndicators`, por isso o esquema de `official` em `/fundamentals/{ticker}` também o mostra, mas ali ele nunca é emitido.
- **Motivo do ausente.** Em `/portfolio/fundamentals`, `issues` ganha `dividend_yield_unavailable` e `ev_ebitda_unavailable`. `/profile/{ticker}` não tem campo de motivo, e a forma dela não muda.
- **`source`.** Em `/profile/{ticker}` traz só as fontes que saíram, sem repetir. O cálculo próprio que só conferiu não aparece.
- **Reserva de `/profile/{ticker}`.** Sem BRAPI e sem cálculo próprio na base, fica o valor que o perfil já tinha, que vem de `stocks/statistics` da BRAPI ou dos proventos dos 12 meses. Nenhum deles é raspado.
- **FII no perfil.** A leitura de FII não consulta `DISABLED_FUNDAMENTALS`. Desligar `pvp` ou `vpa` por essa variável deixa de valer para FII em `/profile/{ticker}`, como já não valia em `/fii/{ticker}`. Um FII sem leitura guardada custa até cinco pedidos de `Detail`, os mesmos de `/fii/{ticker}`, uma vez por dia.
- **Leituras do banco.** `/portfolio/fundamentals` lê três documentos (`brapi-stocks`, `brapi-fiis`, `brapi-complements`) por instância a cada meia hora, e não por pedido.

**A chave de desligar, criada em 31/12/2026 por decisão do titular.** `DISABLED_MARKET_ADAPTERS` (ou `market.disabledAdapters` na configuração) aceita `fundamentus` e `investidor10`, os nomes que essas fontes já têm nos dados.

- Desligada, a raspagem não faz pedido e o que está guardado dela não é lido. As outras fontes seguem, e a rotina não falha por isso.
- O motivo aparece em `disabled`, campo novo da resposta de `sync-fundamentals`, e como `<raspagem>_disabled` em `unavailable` da leitura interna das páginas. O relatório `fundamentals/compare` mantém os pares já gravados e deixa de receber os dela.
- Religada, volta na coleta seguinte, sem esperar a nova tentativa de 6 ou 24 horas.
- O pedido ao Yahoo que completa ativos dos EUA usa o mesmo cliente `MarketPages` e não é afetado.

**A terceira página raspada saiu em 01/01/2027, por decisão do titular.** Ela recusava todos os pedidos (403) desde pelo menos 27/12/2026 e não entregava dado nenhum. O titular mandou desligar na hora e não deixar menção a ela no código, por isso este texto não traz o nome. Não houve espera pelos 14 dias nem pelo relatório. Fundamentus e Investidor10 continuam em comparação até 15/01/2027.

- **Indicadores.** Nenhum vinha só dela, e nenhum valor dela saía nas rotas desde a Onda 5. As respostas continuam com a BRAPI na frente e o cálculo próprio (CVM e B3) depois. Na comparação, P/L, ROE, EV/EBITDA, ROIC, P/VP, DY e vacância ficam com Fundamentus e Investidor10; LPA e VPA, só com o Investidor10. O CNPJ de último recurso (`page`) também vem só do Investidor10.
- **Conflito entre páginas.** Exigia duas páginas com CNPJ. A regra continua em `ConsolidatedMarket.Merge`, mas só uma página traz CNPJ agora. A diferença contra a BRAPI segue em `identity.divergent`.
- **Dados gravados.** As leituras dela em `marketFundamentals/stock-*` e `fii-*` e os pares em `marketFundamentals/_compare/days` são ignorados na leitura e somem na próxima gravação de cada documento. O relatório passa a contar só as páginas que existem.
- **Chave de desligar.** O nome saiu da lista aceita. Na variável do deploy, um nome desconhecido interrompe com mensagem. No serviço, é ignorado com aviso e não religa as outras fontes: antes, um nome desconhecido na plataforma recusava a lista inteira e valia a vazia.
- Um teste percorre a árvore e falha se o nome voltar.

## Onda 6 · Desligar a raspagem (sozinha, depois do relatório)

- Só depois da Onda 5B publicada, com `identity.page` em zero no relatório.
- Com o relatório lido pelo titular: desligar por `DISABLED_MARKET_ADAPTERS`, uma raspagem de cada vez (`fundamentus`, `investidor10`), nos dois scripts de deploy. Entre uma e outra, conferir `disabled`, `missing` e `identity` na coleta seguinte. O executor de rotinas é quem raspa. O valor vem da variável de repositório de mesmo nome: o deploy a grava na API e `tools/deploy/render_worker.py` a copia da revisão da API para o executor. Passo a passo em `docs/arquitetura/rotinas.md`.
- O cliente `MarketPages` também atende o Yahoo em `EdgarDisclosures.cs`: não sai junto com as raspagens sem dar outro cliente a ele.
- Depois de 7 dias sem uso: sai o código de Fundamentus e Investidor10, os clientes `MarketPages` e `Fundamentus`, e a vacância manual de `appsettings.json`.
- Indicador com mediana de diferença acima de 5% no relatório não troca de fonte sem decisão escrita do titular em `validacao.md`.

## Validação

O aceite comum de `brapi-fonte-principal/design.md`. Depois de cada onda publicada, a rota responde para um ticker de teste e `fetchedAt` de uma segunda leitura no mesmo dia não muda.
