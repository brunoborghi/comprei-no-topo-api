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

- Parâmetros: `market` (`acoes`, `fiis`), `search`, `sector`, `sortBy`, `sortOrder`, `page`, `limit` (até 60) e `{chave}Min`, `{chave}Max`.
- Chaves de ações: `pl`, `pvp`, `dividendYieldPct`, `roePct`, `netMarginPct`, `ebitdaMarginPct`, `netDebtToEbitda`, `evEbitda`, `revenueGrowthPct`, `marketCapBn`.
- Chaves de FIIs: `pvp`, `dividendYieldPct`, `lastDividend`, `equityBn`, `totalInvestors`, `dailyTradedValueMn`, `change12mPct`.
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

## Onda 1 · Resultados

Dono: `Infra/Market/Brapi/BrapiFinancialsReader.cs`, `App/UseCases/Ai/AnalyzeAsset.cs`.

- Quatro chamadas por ticker e período: `income-statement`, `balance-sheet`, `cash-flow`, `financial-data?mode=history`. Guardado 24 h em memória e 7 dias em `market/shared/financials/{ticker}` (`annual` e `quarterly`).
- Mapa: `revenueBn` = `totalRevenue`; `grossProfitBn` = `grossProfit`; `ebitBn` = `ebit`; `ebitdaBn` = `cleanEbitda`; `netIncomeBn` = `netIncome`; `totalAssetsBn` = `totalAssets`; `cashAndEquivalentsBn` = `cash` + `shortTermInvestments`; `grossDebtBn` = `loansAndFinancing` + `longTermLoansAndFinancing`; `netDebtBn` = dívida bruta menos caixa; `equityBn` = `totalStockholderEquity`; `operatingCfBn`, `investingCfBn`, `financingCfBn`, `freeCashFlowBn` dos campos de mesmo sentido.
- `ratios`: `roePct`, `roicPct`, `netMarginPct`, `ebitdaMarginPct`, `netDebtToEbitda`, `currentLiquidity` de `financial-data`. Banco e seguradora: `roicPct` e os de dívida ficam nulos, com o motivo em `reasons`.
- CAGR de 5 anos: só com seis exercícios positivos seguidos, como a regra atual.
- Só para ações, units e BDRs da B3. Outras classes: `404` com `reason = not_applicable`.
- `AnalyzeAsset` passa a aceitar demonstrações com `Source = "brapi"`.

Testes: ticker de teste devolve 10 exercícios; trimestre isolado, não acumulado; banco com `roicPct` nulo e motivo; segunda leitura no dia não chama a BRAPI; cota abaixo de 10% devolve o guardado.

## Onda 2 · FII

Dono: `Infra/Market/Brapi/BrapiFiiReader.cs`.

- Chamadas: `fii/indicators`, `fii/indicators/history` (60 meses), `fii/properties`, `fii/properties/history`, `fii/portfolio?include=allocations`. Guardado 24 h; imóveis e alocação, 7 dias, em `market/shared/fii/{ticker}`.
- Taxas da BRAPI são frações: multiplicar por 100.
- Fundo de papel sem imóveis: `vacancy` nulo e `reasons` com `no_properties`.
- Ticker que não é FII: `404` com `reason = not_applicable`.

Testes: fundo de tijolo com vacância e imóveis ordenados por peso; fundo de papel sem vacância; histórico mensal em ordem crescente; data de referência presente em cada bloco.

## Onda 3 · Buscador

Dono: `Infra/Market/Brapi/BrapiScreenerReader.cs`.

- `market=acoes` chama `stocks/screener`; `market=fiis` chama `funds/screener?assetType=fii`.
- Tradução das chaves: `pl` = `trailingPE`; `pvp` = `priceToBook` ou `priceToNav`; `dividendYieldPct` = `dividendYield` × 100; `roePct` = `returnOnEquity` × 100; `netMarginPct` = `netMargin` × 100; `ebitdaMarginPct` = `ebitdaMargin` × 100; `evEbitda` = `enterpriseToEbitda`; `revenueGrowthPct` = `revenueGrowth` × 100; `marketCapBn` = `marketCap` / 1e9; `dailyTradedValueMn` = `averageDailyTradedValue` / 1e6; `change12mPct` = `priceChange12m` × 100. Os limites `Min` e `Max` recebidos em pontos percentuais são convertidos para fração antes de ir à BRAPI.
- Guardado 15 min por combinação de parâmetros, com no máximo 200 combinações em memória (`BoundedCache.Store`).
- Indicador oculto por `OfficialIndicators.Restricted` sai nulo em `metrics`, e o ativo não é devolvido quando o filtro é por esse indicador.

Testes: filtro `roePctMin=15` envia `returnOnEquityMin=0.15`; chave desconhecida devolve `400`; mesma consulta em 15 min não chama a BRAPI; indicador restrito não vaza.

## Onda 4 · Exposição real

Dono: `App/UseCases/Portfolio/PortfolioExposure.cs`, `Infra/Market/Brapi/BrapiHoldingsReader.cs`.

- Para cada ETF ou fundo listado em carteira, `funds/holdings?view=lookthrough&limit=500`, guardado 30 dias em `market/shared/holdings/{symbol}`. **Só o código do fundo vai à BRAPI.** `funds/exposure` não é usado, porque exigiria enviar o peso de cada posição.
- Peso de cada posição: saldo em reais sobre o total da carteira, da leitura já publicada.
- `companies`: peso direto (ação em carteira) mais indireto (peso do fundo × peso da empresa no fundo). `via` lista os fundos.
- `coveragePct`: parte da carteira com composição conhecida. Renda fixa, Tesouro, previdência, cripto e FII entram como a própria classe, fora de `companies`.
- Fundo sem composição: `covered = false` e `reasons` com `holdings_unavailable`.

Testes com carteira sintética: ação direta mais ETF que a contém somam; fundo sem composição reduz a cobertura; nenhuma requisição à BRAPI carrega peso ou valor.

## Onda 5 · Indicadores e relatório da raspagem

Dono: `Infra/Jobs/FundamentalsWorker.cs`, `Infra/Jobs/PortfolioFundamentalsWorker.cs`, `Infra/Jobs/MarketEnrichment.cs`, a leitura de `/fundamentals/{ticker}` e a rota de comparação.

- O job `sync-fundamentals` ganha o passo BRAPI antes dos demais: `stocks/screener` e `funds/screener?assetType=fii`, paginados até o fim, gravados em `marketFundamentals/brapi-stocks` e `marketFundamentals/brapi-fiis`. Para as posições em carteira, completa com `financial-data` (ROIC) e, para FIIs, com a vacância da Onda 2.
- `FundamentusRow`: `pl`, `pvp`, `roePct`, `dividendYieldPct`, `evEbitda`, `roicPct`, `lpa`, `vpa` da BRAPI; `vacancyPct` de `fii/properties`; `ffoYieldPct` ausente.
- Ordem em `/fundamentals/{ticker}` para ações e FIIs da B3: BRAPI; depois o cálculo CVM e B3. O cálculo próprio continua rodando e preenche `Checks`: diferença relativa acima de 5% marca o indicador como divergente, sem trocar o valor.
- Por 14 dias a raspagem continua rodando, sem alimentar a resposta, e cada coleta grava a diferença por indicador em `marketFundamentals/_compare`. `fundamentals/compare` lê daí.

## Onda 6 · Desligar a raspagem (sozinha, depois do relatório)

- Com o relatório lido pelo titular: `DISABLED_MARKET_ADAPTERS` com as três raspagens, nos dois scripts de deploy.
- Depois de 7 dias sem uso: sai o código de Fundamentus, Investidor10 e Status Invest, os clientes `MarketPages` e `Fundamentus`, e a vacância manual de `appsettings.json`.
- Indicador com mediana de diferença acima de 5% no relatório não troca de fonte sem decisão escrita do titular em `validacao.md`.

## Validação

O aceite comum de `brapi-fonte-principal/design.md`. Depois de cada onda publicada, a rota responde para um ticker de teste e `fetchedAt` de uma segunda leitura no mesmo dia não muda.
