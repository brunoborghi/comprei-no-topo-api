# brapi.dev API reference (from the official docs, read 2026-12-30)

## 0. How this was verified

- I read about 130 docs pages through WebFetch, which summarises each page with a small model. Field and parameter names come from the pages' schemas and examples, not from raw JSON I inspected.
- `llms-full.txt` (3.5 MB) and `openapi.json` (830 KB) were too large to read; only their first 100k characters were seen. **`https://brapi.dev/openapi.json` is the authoritative source for exact enums and schemas** and the executing agents should use it.
- The `.mdx` docs pages omit parameter enums; the HTML pages (`/docs/...` without `.mdx`) include them.
- One live anonymous call to `GET /api/v2/stocks/quote?symbols=PETR4` returned a quote stamped 2026-12-30 15:11 UTC, so v2 works without a token for the sandbox tickers.
- Tags used below: **[DOC]** stated in the docs, **[INFERRED]** my inference, **[UNVERIFIED]** not found or ambiguous.

Things that matter most for the migration plan:
- **The API is now v2** (`/api/v2/...`, one data type per call). Legacy `/api/quote/{tickers}` still works with no removal date, but new data is only published under v2.
- **Quotes are delayed at least 15 minutes on every plan.** Pro refreshes every 5 minutes. There is no WebSocket or streaming.
- **`/api/v2/prime-rate` and `/api/v2/inflation` had a sunset date of 31/07/2026**, which has already passed. Use `/api/v2/macro` instead.
- **`/api/v2/stocks/dividends` rejects FII tickers (400).** FIIs use `/api/v2/fii/dividends`, and ETFs, FI-Infra and Fiagro use `/api/v2/funds/dividends`.
- **Bulk CSV files need Pro annual or Business**, not Pro monthly.

---

## 1. Basics: auth, envelope, errors, limits

Sources: https://brapi.dev/docs, /docs/authentication, /docs/versioning, /docs/troubleshooting, /faq/quais-as-limitacoes

**Base URL**: `https://brapi.dev/api` [DOC]

**Auth** [DOC]
- Preferred: header `Authorization: Bearer <key>`.
- Alternative: `?token=KEY` query parameter, for tools that cannot send headers. The docs warn it leaks into logs and history.
- MCP uses OAuth login with scope `mcp:read`.
- Sandbox without a key, 20 requests per minute per IP:
  - Stocks: `PETR4`, `MGLU3`, `VALE3`, `ITUB4`.
  - FIIs: `MXRF11`, `HGLG11`.
  - Treasury: `tesouro-selic-01032031`, `tesouro-prefixado-com-juros-semestrais-01012037`, `tesouro-ipca-com-juros-semestrais-15082060`.
  - Options: `underlying=PETR4` or symbols starting with `PETR`.
  - Futures: `WIN`, `WDO`. Options on futures: `BGI`.
- Mixing a sandbox ticker with any other ticker requires a token.
- A Free account gets 100 trial requests with Pro-level data (pricing FAQ).

**v2 envelope** [DOC]
- Top level: `results[]`, `requestedAt` (ISO 8601), `took` (ms).
- Each stock result: `requestedSymbol`, `symbol`, `changed` (true when an old ticker was mapped to the current one), `data`.
- Unknown tickers are omitted from `results`; if none resolve the response is 404.
- Some endpoints (macro, currency history) return 200 with `errors[]` and `warnings[]` for partial success.
- Other families use different top-level keys: `fiis`, `funds`, `dividends`, `reports`, `history`, `coins`, `currency`, `quotes`, `future`, `option`.

**Error body** [DOC]: `{ "error": true, "message": "...", "code": "..." }`, sometimes with `details` on 403.

| HTTP | Codes | Meaning | Retry |
|---|---|---|---|
| 400 | `BAD_REQUEST`, `VALIDATION_ERROR`, `QUOTES_PER_REQUEST_EXCEEDED`, `INVALID_RANGE`, `INVALID_INTERVAL` | Bad parameter, or a plan rule exceeded (too many tickers, range or interval outside the plan) | No |
| 401 | `MISSING_TOKEN`, `INVALID_TOKEN` | Auth failed | No |
| 403 | `FEATURE_NOT_AVAILABLE`, `MODULES_NOT_AVAILABLE`, others not listed | Plan does not include the data or parameter | No |
| 404 | `NOT_FOUND` | Route or asset not found | No |
| 429 | none listed | Monthly quota exhausted, concurrency limit hit, or sandbox limit | Yes, after `Retry-After` |
| 500 / 503 | none listed | Server failure / data source unavailable | Yes, with backoff and jitter |

**Headers** [DOC]
- Every response: `RateLimit-Limit`, `RateLimit-Remaining`, `RateLimit-Reset`.
- On 429: `Retry-After` (seconds).
- On a concurrency block: `X-Brapi-Concurrency-Limit`.
- On deprecated endpoints: `Deprecation: true`, `Sunset: <date>`, `Link: <url>; rel="successor-version"`.

**Limits per plan** [DOC]

| | Free | Startup | Pro | Business |
|---|---|---|---|---|
| Requests per month | 1,000 | 150,000 | 500,000 | 10,000,000 |
| Concurrent requests (per account, not per token) | 1 | 4 | 16 | 32 |
| Tickers per request | 1 | 10 | 20 | 100 |
| Data refresh | every 30 min | every 15 min | every 5 min | every 5 min |
| Price history | up to 3 months | up to 1 year | more than 10 years | more than 10 years |
| Tokens | 1 | 5 | unlimited | unlimited |

- There is no per-second or per-minute limit for authenticated accounts; only the monthly quota and concurrency apply.
- The quota resets on the billing renewal date, not on the 1st.
- When the quota runs out, data stops until renewal; nothing extra is charged.
- These calls do not count toward the quota: `/api/v2/tickers`, `/api/v2/tickers/*`, `/api/v2/market/*`, `/api/v2/dictionary`, all `*/available` endpoints, `/api/v2/user/usage` (source: /docs/authentication/preco-por-chamada).
- `/api/v2/user/usage` exists but its method and response are **[UNVERIFIED]**.

---

## 2. Pricing

Sources: https://brapi.dev/pricing, https://brapi.dev/pricing.md

| Plan | Monthly | Annual (per month equivalent) |
|---|---|---|
| Free | R$ 0 | R$ 0 |
| Startup | R$ 119,99 | R$ 1.199,90 (R$ 99,99) |
| Pro | R$ 139,99 | R$ 1.399,90 (R$ 116,66) |
| Business | R$ 1.399,99 | R$ 13.999,90 (R$ 1.166,66) |

**Feature matrix** [DOC, with gaps noted]

| Feature | Free | Startup | Pro | Business |
|---|---|---|---|---|
| Quotes (stocks, FIIs, ETFs, BDRs) | yes | yes | yes | yes |
| Intervals | `1d` only | 1m to 3mo | 1m to 3mo | 1m to 3mo |
| Intraday history (1m to 90m) | none | 7 days | 7 days | 1 month |
| Stock dividends | see note | up to 1 year | complete (10+ years) | complete |
| Splits and reverse splits | see note | up to 1 year | complete | complete |
| Fundamentals | see note | annual only, recent years | annual and quarterly | same as Pro |
| Currency (PTAX), macro, inflation, Selic/CDI/TR | see note | yes | yes | yes |
| Crypto history | see note | up to 1 year | complete | complete |
| FII detail (CVM reports, dividends, vacancy, portfolio) | no | no | yes | yes |
| Funds and index composition | no | no | yes | yes |
| Tesouro Direto, debentures | no | no | yes | yes |
| News | no | no | yes | yes |
| Stock options (EOD, since 2009) | no | no | yes | yes |
| Futures and options on futures (EOD, about 1 year) | no | no | yes | yes |
| Insider trades (CVM, since Dec 2018) | no | no | yes | yes |
| Bulk CSV files | no | no | annual plan only | yes |
| MCP server | discovery and sandbox | basic tools | all tools | all tools |
| AI assistant messages per month | 50 | 250 | 1,000 | 5,000 |
| Support | community | standard | priority | not stated |

Discrepancies between the two pricing sources **[UNVERIFIED]**:
- **Free tier**: `pricing.md` says Free has no dividends, fundamentals, currency, crypto or macro. The HTML table suggests some of these exist on Free with a 1-year cap. Not relevant for a Pro key.
- **Fundamentals depth**: the HTML table says "Trimestral e anual a partir de 2009"; `pricing.md` says annual since 2010 and quarterly since 2011. The endpoint docs say `filingDate` is null for periods before 2011.
- **Startup fundamentals**: the HTML table says "Somente anual (últimos 5 anos)", but the column mapping was lost in extraction.
- **Per-row gating of cash flow, DVA, financial-data history and statistics history**: the per-call price list labels `cash-flow`, `value-added`, `financial-data`, `insider-transactions`, `shareholders`, `ownership-network` and `derivatives` as "Pro plan data".

Other FAQ points [DOC]:
- Data is not real time and is not suitable for order execution.
- Commercial use is allowed on paid plans.
- Refund within 7 days of the first paid subscription.
- A separate pay-per-call option in USD exists for partners ($0.005, $0.01 or $0.02 per call depending on endpoint); it excludes bulk files.

---

## 3. Tickers and market (public, no token, no quota)

**`GET /api/v2/tickers`** — https://brapi.dev/docs/tickers
- Params:
  - `search` (ticker, name or old ticker).
  - `sortBy`: `symbol|name|close|change|volume|marketCap` (default `volume`); `sortOrder`: `asc|desc` (default `desc`).
  - `page` (default 1), `limit` (default 20, max 2000).
  - `sector`, `subsector` (values come from `facets`).
  - `type`: `stock|fund|bdr`.
  - `subType`: `stock|unit|fii|etf|fi-infra|fi-agro|fip|fidc|bdr|warrant`.
  - `bdrType`: `stock|reit|etf`.
  - `isin`.
- Response:
  - `results[]`: `symbol`, `isin`, `name`, `longName`, `assetType`, `subType`, `exchange`, `currency`, `sector`, `subsector`, `b3Classification{sector,subsector,segment}`, `isActive`, `logoUrl`, `bdrRatio`, `bdrType`, `bdrClassification`, `quote{lastPrice,changePercent,volume,marketCap}`.
  - `indexes[]`: `symbol`, `name`, `exchange`, `assetType`.
  - `facets{sectors,subsectors,assetTypes,subTypes}`.
  - `pagination{page,limit,totalItems,totalPages,hasNextPage}`.
- Does not cover options, futures, Tesouro, crypto, currency or macro. The docs example shows about 2,300 items.
- Fractional tickers ("F" suffix): the only statement is that the fractional ticker shares the round-lot ISIN and that the `isin` filter "includes the fractional". Whether quote and history accept `PETR4F` is **[UNVERIFIED]**.

**`GET /api/v2/tickers/resolve`** — /docs/tickers/resolver
- Param: `symbols` (max 20).
- Response items: `requestedSymbol`, `symbol`, `changed`, `status` (`renamed|active|unknown`), `effectiveDate`, `conversionRatio` (new shares per old; 1 when only the code changed).
- For share conversions and fund mergers, query history with the original ticker.

**`GET /api/v2/tickers/renames`** — /docs/tickers/renomes
- Params: `symbols` (max 20), `search`, `startDate`, `endDate`.
- Response: `results[]{oldSymbol,newSymbol,canonicalSymbol,effectiveDate,conversionRatio?}`, `count`.

**`GET /api/v2/tickers/coverage`** — /docs/tickers/cobertura
- Param: `symbols` (max 20).
- Response items: `requestedSymbol`, `symbol`, `changed`, `status` (`renamed|unknown|wrong_endpoint`, plus presumably `active`), `assetType`, `subType`, `availableData{...}`, `recommendedEndpoints{ticker,quote,historical,dividends}`.
- `availableData` keys: `ticker`, `quote`, `historical`, `stockDividends`, `fiiDividends`, `profile`, `statistics`, `financialStatements`, `fiiIndicators`, `fiiReports`, `fiiPortfolio`, `fiiProperties`, `fundReports`, `fundPortfolio`.
- Useful for routing dividends to the right endpoint per asset type.

**`GET /api/v2/market/calendar`** — /docs/mercado/calendario
- Param: `year` (2000 to current+2).
- Response: `year`, `results[]{date,name,type,sessionStart}`. `type` values seen: `national_holiday`, `exchange_holiday`, `partial_session`.
- Lists only non-trading weekdays and reduced sessions.

**`GET /api/v2/market/status`** — /docs/mercado/status
- Response: `date`, `isTradingDay`, `isOpen`, `phase` (only `"trading"` documented), `nextOpen`, `nextClose`, `timezone`.
- Cash equities only: pre-open 09:45, trading from 10:00, close 17:00 or 18:00 depending on US daylight saving; after-market excluded.

**`GET /api/v2/dictionary`** — /docs/dicionario
- Params: `search`, `category`.
- Response: `fields[]{key,label,description,calculation,endpoints,category,type,unit}`.
- 21 categories: `quote`, `historical`, `financial-data`, `balance-sheet`, `income-statement`, `cash-flow`, `value-added`, `statistics`, `dividends`, `fii`, `fii-reports`, `fii-portfolio`, `fii-properties`, `treasury`, `options`, `futures`, `future-options`, `crypto`, `currency`, `inflation`, `prime-rate`.
- Gives PT-BR labels, formulas and units; useful for mapping to `CntTerm`.

---

## 4. Stocks (v2)

All take `symbols` comma-separated. Coverage: stocks, units, FIIs, ETFs, BDRs and Brazilian indices. US stocks are not mentioned anywhere (only BDRs).

### 4.1 `GET /api/v2/stocks/quote` — /docs/acoes/cotacao (all plans)
- `data` fields: `shortName`, `longName`, `currency`, `regularMarketPrice`, `regularMarketDayHigh`, `regularMarketDayLow`, `regularMarketDayRange`, `regularMarketChange`, `regularMarketChangePercent`, `regularMarketTime` (ISO), `marketCap` (nullable), `regularMarketVolume`, `regularMarketPreviousClose`, `regularMarketOpen`, `fiftyTwoWeekRange`, `fiftyTwoWeekLow`, `fiftyTwoWeekHigh`, `logourl`.
- v2 has no `priceEarnings`, `earningsPerShare` or average-volume fields; those live in legacy or in `/statistics`.
- B3 indices by code (`IDIV`, `SMLL`) return the last close only.
- AXIA5 and AXIA6 return the AXIA3 quote.

### 4.2 `GET /api/v2/stocks/historical` — /docs/acoes/historico
- Params:
  - `range`: `1d,2d,5d,7d,1mo,3mo,6mo,1y,2y,5y,10y,ytd,max` (default `1mo`).
  - `interval`: `1m,2m,5m,15m,30m,60m,90m,1h,1d,5d,1wk,1mo,3mo` (default `1d`).
  - `startDate`, `endDate` (`YYYY-MM-DD`), as an alternative to `range`.
  - `sortOrder`: `asc|desc` (default `desc`).
  - `includeRaw=true` (Pro, daily only) adds `rawOpen`, `rawHigh`, `rawLow`, `rawClose`.
- Indices accepted: `^BVSP`, `IFIX` / `IFIX.SA`, and B3 codes such as `IDIV`, `SMLL`, `IBXX`.
- `data`: `usedInterval`, `usedRange` (`custom` with dates or when the plan trims an intraday series), `historicalDataPrice[]{date,open,high,low,close,volume,adjustedClose}`. `date` is Unix seconds.
- `adjustedClose` accounts for dividends, splits and reverse splits; use it for returns.
- Out-of-plan values return 400 `INVALID_RANGE` / `INVALID_INTERVAL`. Exception: intraday without `startDate` is silently trimmed to what the plan covers.
- With `interval=1m` and a start more than 7 days back, the limit is 10 symbols.
- B3 indices other than `^BVSP` have daily close only; `open`, `high`, `low`, `volume` are null and there is no intraday.
- Converted share classes keep separate histories (AXIA6, LCAM3, BRFS3; PRGA3 uses BRFS3, MRFG3 uses MBRF3).
- History can exist for delisted tickers with no current quote.

### 4.3 `GET /api/v2/stocks/dividends` — /docs/acoes/dividendos
- Params: `startDate`, `endDate`; `sortBy`: `paymentDate|lastDatePrior|approvedOn|rate` (default `paymentDate`); `sortOrder` (default `desc`); `includeRaw=true` (Pro) adds `rawRate`.
- Date filters apply to `paymentDate` for cash and `lastDatePrior` for stock events.
- **FII tickers return 400.**
- `data.cashDividends[]`:
  - `assetIssued`, `isinCode`, `label` (`DIVIDENDO` or `JCP`), `relatedTo`, `remarks`.
  - `rate`: BRL per share on the split-adjusted scale (matches `close`). For BDRs it is net per BDR.
  - `rawRate`: amount actually paid per share at the time.
  - `paymentDate`, `paymentDateIsDeadline` (true when the company gave only a deadline).
  - `verified` (confirmed by a company document), `approvedOn`.
  - `lastDatePrior` (data-com, last day with entitlement), `exDate` (first day without).
  - `bdr{currency,grossPerShare,ratio,grossPerBdr,fxRate,fxDate,grossBrlPerBdr,withholdingTaxPercent,iofPercent,depositaryFeePercent,final}`.
- `data.stockDividends[]`: `assetIssued`, `isinCode`, `label` (`DESDOBRAMENTO`, `GRUPAMENTO`, `BONIFICAÇÃO`), `factor`, `completeFactor` (e.g. "2 para 1"), `approvedOn`, `lastDatePrior`, `exDate`, `remarks`.
- `data.subscriptions[]`: `assetIssued`, `isinCode`, `label` (`SUBSCRICAO`, `PRIORIDADE SUBS`, `SUBS C/ RENUNC`), `percentage`, `priceUnit`, `tradingPeriodStart`, `tradingPeriodEnd`, `subscriptionDate`, `approvedOn`, `lastDatePrior`, `remarks`.
- For a portfolio engine, compute income received with `rawRate` × quantity held at the time (requires Pro `includeRaw`), or `rate` × adjusted quantity.
- JCP `rate` is presumably gross of withholding tax; the docs do not say **[UNVERIFIED]**.

### 4.4 `GET /api/v2/stocks/profile` — /docs/acoes/perfil
`data` fields:
- Address and contact: `address1..3`, `city`, `state`, `zip`, `country`, `phone`, `fax`, `website`, `twitter`.
- Classification: `industry`, `industryKey`, `industryDisp`, `sector`, `sectorKey`, `sectorDisp`, `b3Classification{sector,subsector,segment}`, `listingSegment` (NM, N1, N2...).
- Company: `name`, `startDate`, `description`, `longBusinessSummary`, `fullTimeEmployees`, `companyOfficers`, `logoUrl`, `cnpj`.
- Administrator (funds): `administratorName`, `administratorCnpj`, and address/phone/website/email fields.
- BDR: `bdrRatio`, `bdrClassification`.

### 4.5 `GET /api/v2/stocks/statistics` — /docs/acoes/estatisticas
- Params: `mode`: `current|history` (default `current`); `period`: `annual|quarterly` (default `annual`); `startDate`, `endDate`.
- `data` fields (from the example): `priceHint`, `enterpriseValue`, `forwardPE`, `profitMargins`, `floatShares`, `sharesOutstanding`, `sharesShort`, `sharesShortPriorMonth`, `sharesShortPreviousMonthDate`, `dateShortInterest`, `sharesPercentSharesOut`, `heldPercentInsiders`, `heldPercentInstitutions`, `shortRatio`, `shortPercentOfFloat`, `beta`, `impliedSharesOutstanding`, `category`, `bookValue`, `priceToBook`, `fundFamily`, `legalType`, `lastFiscalYearEnd`, `nextFiscalYearEnd`, `mostRecentQuarter`, `earningsQuarterlyGrowth`, `netIncomeToCommon`, `trailingEps`, `forwardEps`, `pegRatio`, `lastSplitFactor`, `lastSplitDate`, `enterpriseToRevenue`, `enterpriseToEbitda`, `enterpriseToEbit`, `52WeekChange`, `SandP52WeekChange`, `lastDividendValue`, `lastDividendDate`, `ytdReturn`, `beta3Year`, `totalAssets`, `yield`, `fundInceptionDate`, `threeYearAverageReturn`, `fiveYearAverageReturn`, `morningStarOverallRating`, `morningStarRiskRating`, `annualReportExpenseRatio`, `lastCapGain`, `annualHoldingsTurnover`, `marketCap`, `trailingPE`, `earningsPerShare`, `dividendYield`. Many are legacy-shaped and probably null.
- `mode=current` uses the last loaded daily close (available about 06:00 next morning), not the live quote.
- `dividendYield` is a fraction: cash dividends with data-com in the last 365 days divided by price; includes declared but unpaid; null if none.
- `enterpriseToEbit` is null for banks and insurers.

### 4.6 `GET /api/v2/stocks/financial-data` — /docs/acoes/dados-financeiros (labelled Pro data)
- Params: same as statistics (`mode`, `period`, dates).
- `data` fields: `endDate`, `currentPrice`, `targetHighPrice`, `targetLowPrice`, `targetMeanPrice`, `targetMedianPrice`, `recommendationMean`, `recommendationKey`, `numberOfAnalystOpinions`, `totalCash`, `totalCashPerShare`, `ebitda`, `totalDebt`, `quickRatio`, `currentRatio`, `totalRevenue`, `debtToEquity`, `revenuePerShare`, `returnOnAssets`, `returnOnEquity`, `returnOnInvestedCapital`, `netDebtToEbitda`, `netDebtToEquity`, `baselRatio`, `tier1Ratio`, `commonEquityTier1Ratio`, `capitalRatiosDate`, `grossProfits`, `freeCashflow`, `operatingCashflow`, `earningsGrowth`, `revenueGrowth`, `earningsGrowthAnnual`, `revenueGrowthAnnual`, `grossMargins`, `ebitdaMargins`, `operatingMargins`, `profitMargins`, `financialCurrency`.
- TTM basis. ROIC = EBIT(4 quarters) × (1 − 34%) ÷ (equity + gross debt − cash).
- Bank capital ratios come from the Central Bank and appear in `mode=current` only.
- ROIC and net-debt ratios are null for banks and insurers, and when the latest balance sheet is over 16 months old.

### 4.7 Financial statements (source: CVM filings; SEC for BDRs)
Common params: `period`: `annual|quarterly` (default `annual`), `startDate`, `endDate` (filter on period end). `data[]` is newest first. Every row has `type` (`yearly` or `quarterly`), `endDate`, `filingDate`, `consolidationType` (`consolidated|individual`).
- `filingDate` is the first CVM delivery date and is null before 2011 and for ETFs. Use it for point-in-time logic.
- Quarterly rows are isolated quarters, not year-to-date.

**`GET /api/v2/stocks/balance-sheet`** — /docs/acoes/balanco-patrimonial
- About 150 fields. Core ones: `cash`, `shortTermInvestments`, `netReceivables`, `inventory`, `totalCurrentAssets`, `longTermInvestments`, `propertyPlantEquipment`, `intangibleAssets`, `goodWill`, `totalAssets`, `accountsPayable`, `shortLongTermDebt`, `longTermDebt`, `loansAndFinancing`, `longTermLoansAndFinancing`, `debentures`, `leaseFinancing`, `totalCurrentLiabilities`, `nonCurrentLiabilities`, `totalLiab`, `commonStock`, `retainedEarnings`, `treasuryStock`, `profitReserves`, `capitalReserves`, `totalStockholderEquity`, `shareholdersEquity`, `controllerShareholdersEquity`, `nonControllingShareholdersEquity`, `minorityInterest`, plus bank and insurer lines (`technicalProvisions`, `thirdPartyDeposits`, `centralBankCompulsoryDeposit`...).
- Gross debt = `loansAndFinancing` + `longTermLoansAndFinancing` only; these already include debentures and leases.

**`GET /api/v2/stocks/income-statement`** — /docs/acoes/dre
- Fields: `totalRevenue`, `costOfRevenue`, `grossProfit`, `researchDevelopment`, `sellingGeneralAdministrative`, `nonRecurring`, `otherOperatingExpenses`, `totalOperatingExpenses`, `operatingIncome`, `totalOtherIncomeExpenseNet`, `ebit`, `interestExpense`, `incomeBeforeTax`, `incomeTaxExpense`, `minorityInterest`, `netIncomeFromContinuingOps`, `discontinuedOperations`, `extraordinaryItems`, `effectOfAccountingCharges`, `otherItems`, `netIncome`, `netIncomeApplicableToCommonShares`, `salesExpenses`, `lossesDueToNonRecoverabilityOfAssets`, `otherOperatingIncome`, `equityIncomeResult`, `financialResult`, `financialIncome`, `financialExpenses`, `currentTaxes`, `deferredTaxes`, `incomeBeforeStatutoryParticipationsAndContributions`, `basicEarningsPerCommonShare`, `dilutedEarningsPerCommonShare`, `basicEarningsPerPreferredShare`, `dilutedEarningsPerPreferredShare`, `profitSharingAndStatutoryContributions`, `claimsAndOperationsCosts`, `administrativeCosts`, `otherOperatingIncomeAndExpenses`, `earningsPerShare`, `basicEarningsPerShare`, `dilutedEarningsPerShare`, `insuranceOperations`, `reinsuranceOperations`, `complementaryPensionOperations`, `capitalizationOperations`, `cleanEbit`, `cleanEbitda`, `cleanNopat`, `cleanNetIncome`.
- `cleanEbitda` = `ebit` + D&A (from the DVA).

**`GET /api/v2/stocks/cash-flow`** — /docs/acoes/fluxo-de-caixa (Pro data)
- Fields: `operatingCashFlow`, `incomeFromOperations`, `netIncomeBeforeTaxes`, `adjustmentsToProfitOrLoss`, `changesInAssetsAndLiabilities`, `otherOperatingActivities`, `cashGeneratedInOperations`, `investmentCashFlow`, `financingCashFlow`, `exchangeVariationWithoutCash`, `foreignExchangeRateWithoutCash`, `increaseOrDecreaseInCash`, `initialCashBalance`, `finalCashBalance`, `freeCashFlow`, `capitalExpenditures`, `depreciationAndAmortization`.
- `freeCashFlow` = operating + investment cash flow. `capitalExpenditures` is negative and often null.

**`GET /api/v2/stocks/value-added`** — /docs/acoes/valor-adicionado (Pro data)
- About 60 DVA fields, including `revenue`, `grossAddedValue`, `depreciationAndAmortization`, `netAddedValue`, `addedValueToDistribute`, `teamRemuneration`, `taxes`, `federalTaxes`, `stateTaxes`, `municipalTaxes`, `remunerationOfThirdPartyCapitals`, `equityRemuneration`, `interestOnOwnEquity`, `dividends`, `retainedEarningsOrLoss`.

### 4.8 `GET /api/v2/stocks/shares` — /docs/acoes/acoes-por-especie
- Params: `mode`: `current|history`; `startDate`, `endDate`.
- `data`: `date`, `commonShares`, `preferredShares`, `totalShares`.
- Per company, as reported, not split-adjusted. Quarterly from 2020; earlier from the annual reference form.

### 4.9 `GET /api/v2/stocks/screener` — /docs/acoes/screener (Startup and above)
- Params: `search`, `type`, `subType`, `sector`, `subsector`, `sortBy` (indicator key), `sortOrder`, `page`, `limit`, plus `{key}Min` / `{key}Max` for each indicator.
- Startup indicators: `lastPrice`, `changePercent`, `volume`, `marketCap`, `trailingPE`, `priceToBook`, `enterpriseToEbitda`, `enterpriseToRevenue`, `pegRatio`, `earningsPerShare`, `bookValuePerShare`, `netMargin`, `enterpriseValue`, `fiftyTwoWeekChange`, `dividendYield`.
- Pro-only indicators: `returnOnEquity`, `returnOnAssets`, `grossMargin`, `ebitdaMargin`, `operatingMargin`, `debtToEquity`, `netDebtToEbitda`, `currentRatio`, `quickRatio`, `revenueGrowth`, `earningsGrowth`, `revenueGrowthAnnual`, `earningsGrowthAnnual`, `totalRevenue`, `ebitda`, `freeCashflow`, `totalDebt`, `totalCash`.
- Response: the ticker item fields from `/tickers`, plus `metrics{...}` and `pagination`.
- Units: `changePercent` is a percent (2.81); everything else percentage-like is a fraction (0.06).
- One call scans the whole market, which makes it a cheap way to bulk-load multiples.

### 4.10 `GET /api/v2/stocks/technical-indicators` — /docs/acoes/indicadores-tecnicos
- Params: `indicators`: `sma,ema,rsi,macd`; `period`; `range`; `interval` (`1d|1wk|1mo`); `sortOrder`.
- `data`: `usedRange`, `usedInterval`, `period`, `indicators`, `values[]{date,close,sma,ema,rsi,macd{macd,signal,histogram}}`.
- `meta`: `warmupBars`, `requiredWarmupBars`.
- RSI uses Wilder smoothing; MACD is fixed at 12/26/9; calculated on adjusted close.

### 4.11 `GET /api/v2/stocks/earnings-calendar` — /docs/acoes/calendario-de-resultados (all plans)
- Params: `symbols` (max 20), `cnpjs`, `from`, `to` (max 366 days, or 10 years with symbols), `types`: `quarterly,annual`, `status`: `scheduled,published,overdue`, `dateStatus`: `confirmed,estimated`, `updatedSince`, `page`, `limit` (1–100, default 50).
- `results[]`: `id`, `issuerCode`, `companyName`, `cnpj`, `tickers[]`, `debentures[]` (Pro), `fiscalYear`, `fiscalPeriod`, `periodEnd`, `date`, `dateStatus`, `status`, `plannedDate`, `reportedDate`, `filingDate`, `callDate`, `releaseTime`, `dateChanges[]{field,from,to,announcedAt}`, `links{calendar,document}`, `updatedAt`.
- Updated twice a day.

### 4.12 Pro-only company data
- **`GET /api/v2/stocks/insider-transactions`** — /docs/acoes/negociacoes-de-administradores
  - Params: `symbols` (max 20), `startDate`, `endDate`, `companyRelation`: `company|parent|subsidiary|all`, `direction`: `credit|debit`, `roleGroup`: `controller|board|director|fiscalCouncil|statutoryBody`, `movementType`, `allVersions`, `page`, `limit` (1–100).
  - `data`: `cnpj`, `companyName`, `disclosureLevel`, `firstReportDate`, `latestReportDate`, `latestFilingDate`, `transactions[]{id,reportDate,filingDate,version,transactionDate,companyRelation,securityCompany,roleGroup,roleDescription,direction,movementType,description,securityType,securityClass,intermediary,quantity,unitPrice,volume}`, `pagination`.
  - Numbers are strings. Updated weekly from monthly CVM reports. Grouped by role, no individuals.
- **`GET /api/v2/stocks/shareholders`** — /docs/acoes/acionistas
  - `data`: `cnpj`, `companyName`, `filing{archiveYear,referenceDate,version,filedAt,sourceUrl}`, `shareholders[]{id,kind,name,cnpj,symbol,nationality,isController,inShareholderAgreement,commonShares,commonPercent,preferredShares,preferredPercent,totalShares,totalPercent,shareClasses,date}`, `treasury`, `others`, `freeFloat`, `holderCounts{individuals,companies,institutions}`, `ultimateControllers[]`, `chain[]`, `stakes[]`.
  - Source: CVM Formulário de Referência, up to one week of lag.
- **`GET /api/v2/stocks/ownership-network`** — /docs/acoes/rede-de-participacoes
  - Params: `symbol`, `depth` (1–4), `minPercent`, `includePersons`, `listedOnly`, `limit`.
  - Response: `root`, `nodes[]`, `edges[]`, `cycles`, `controls`, `topControllers[]`, `truncated`.
- **`GET /api/v2/stocks/derivatives`** — /docs/acoes/derivativos
  - Params: `symbols`, `startYear`, `endYear`.
  - `data.statements[]{fiscalYear,periodEnd,filedAt,sourceUrl,status,totalFairValue,derivatives[]{name,table,instrument,risk,hedge,underlying,position,notional,notionalUnit,payNotional,payNotionalUnit,fairValue,fairValueAsset,fairValueLiability,page}}`.
  - From annual statement notes, starting 2022.

### 4.13 Revenue sources
- **`GET /api/v2/revenue-sources`** — /docs/acoes/fontes-de-receita (Startup and above; FIIs, Fiagros and funds need Pro)
  - Params: `symbols` (max 20), `cnpjs`, `startYear`, `endYear`, `period`: `annual|quarterly`.
  - Result: `type`, `issuerCode`, `cnpj`, `name`, `years[]`, `quarters[]`, `lookThrough`.
  - `years[]`: `fiscalYear`, `periodEnd`, `currency`, `segmentsTotal`, `status`, `totalCheck`, `segments[]`, `activities[]{activity,activityLabel,value,share,growth,segments}`.
  - `segments[]`: `member`, `axis`, `activity`, `activityLabel`, `scope`, `currency`, `value`, `priorValue`, `growth`, `valueExConstruction`, `growthExConstruction`, `flags`, `source{form,documentId,url,page}`.
  - `lookThrough` gives ETF and fund exposure by activity.
- **`GET /api/v2/revenue-sources/compare`** — params `activity` (required), `startYear`, `endYear`. Response: `activity{code,label,cnae,parent,constructionRevenue,comparable}`, `issuers[]{issuerCode,name,type,currency,latestYear,latestValue,latestGrowth,years[]}`. Banks and insurers return 400.
- **`GET /api/v2/revenue-sources/activities`** — public; param `activity`; response `activities[]{code,label,cnae,parent,constructionRevenue,comparable}`.

---

## 5. Legacy stock endpoints (still active, no removal date)

Sources: /docs/acoes, /docs/acoes/list, /docs/acoes/migracao-v2

**`GET /api/quote/{tickers}`**
- Params: `range`, `interval`, `startDate`, `endDate`, `dividends=true`, `includeRaw=true` (Pro), `modules`, `token`.
- The `fundamental` parameter is no longer documented **[UNVERIFIED]**.
- Modules: `summaryProfile`, `defaultKeyStatistics` (+`History`, +`HistoryQuarterly`), `financialData` (+`History`, +`HistoryQuarterly`), `balanceSheetHistory`, `incomeStatementHistory`, `cashflowHistory`, `valueAddedHistory` (each + `Quarterly`).
- Result adds fields v2 quote lacks: `priceEarnings`, `earningsPerShare`, `averageDailyVolume3Month`, `averageDailyVolume10Day`, `twoHundredDayAverage`, `twoHundredDayAverageChange`, `twoHundredDayAverageChangePercent`, `fiftyTwoWeekLowChange`, `fiftyTwoWeekHighChange`, `fiftyTwoWeekHighChangePercent`, `validRanges`, `validIntervals`, `dividendsSymbol`, `historicalSymbol`, and a top-level `guidance[]` suggesting v2 endpoints.
- `dividendsData` has the same three lists as v2. The FII docs say splits, bonuses and subscriptions for FIIs come from this endpoint (`dividendsData.stockDividends` and `.subscriptions`), since the v2 FII route has only cash.

**`GET /api/quote/list`** (no token)
- Params: `search`, `sortBy`, `sortOrder`, `limit`, `page`, `sector`, `subsector`, `type`, `subType`.
- Response: `indexes[]{stock,name}`, `stocks[]{stock,name,close,change,volume,market_cap,logo,sector,subsector,type,subType}`, `availableSectors`, `availableSubsectors`, `availableStockTypes`, `availableSubTypeTypes`, and pagination fields when `limit` is given.

**`GET /api/available`** — mentioned only as the list of index codes; not documented separately **[UNVERIFIED]**.

**Migration map** [DOC]

| Legacy | v2 |
|---|---|
| `/api/quote/list` | `/api/v2/tickers` |
| `/api/quote/X` | `/api/v2/stocks/quote?symbols=X` |
| `?range=&interval=` | `/api/v2/stocks/historical` |
| `?dividends=true` | `/api/v2/stocks/dividends` (not FIIs) |
| `summaryProfile` | `/stocks/profile` |
| `defaultKeyStatistics[History[Quarterly]]` | `/stocks/statistics?mode=&period=` |
| `financialData[History[Quarterly]]` | `/stocks/financial-data?mode=&period=` |
| `balanceSheetHistory[Quarterly]` | `/stocks/balance-sheet?period=` |
| `incomeStatementHistory[Quarterly]` | `/stocks/income-statement?period=` |
| `cashflowHistory[Quarterly]` | `/stocks/cash-flow?period=` |
| `valueAddedHistory[Quarterly]` | `/stocks/value-added?period=` |

Recommended call order: `/tickers` → `/tickers/resolve` → `/tickers/coverage` → the data endpoint.

---

## 6. FIIs (`/api/v2/fii/*`, Pro)

Source: /docs/fiis and subpages. All accept up to 20 `symbols`. The plain quote works on all plans. Not every "11" ticker is a FII: FI-Infra, Fiagro, FIDC and FIP are under `/funds`.

| Endpoint | Params | Response |
|---|---|---|
| `GET /fii/list` | `page`, `limit`, `sortBy` (`symbol,name,segmentoAtuacao,mandate,price,navPerShare,priceToNav,dividendYield12m,totalInvestors`), `sortOrder`, `symbols`, `cnpjs`, `search`, `segmentType` (`papel,tijolo,hibrido,fof`), `segmentoAtuacao`, `mandate`, `tipoGestao` (`Ativa,Definida`) | `fiis[]{symbol,name,cnpj,mandate,segmentoAtuacao,tipoGestao,administrator*,price,navPerShare,priceToNav,dividendYield12m,totalInvestors,segmentType}`, `pagination` |
| `GET /fii/indicators` | `symbols` | `fiis[]{symbol,name,cnpj,segmentType,segmentoAtuacao,tipoGestao,mandate,asOfDate,price,navPerShare,priceToNav,dividendYield12m,dividendYield1m,monthlyReturn,totalInvestors,sharesOutstanding,equity,totalAssets,administrator*}` |
| `GET /fii/indicators/history` | `symbols`, `startDate`, `endDate`, `sortBy`, `sortOrder` | `history[]{symbol,referenceDate,price,navPerShare,priceToNav,dividendYield12m,dividendYield1m,monthlyReturn,totalInvestors,sharesOutstanding,equity,totalAssets,segmentType}`. Monthly, since Sep 2016, default last 12 months |
| `GET /fii/historical` | `symbols`, `startDate`, `endDate`, `sortOrder` | `fiis[]{symbol,historicalDataPrice[]{date,open,high,low,close,volume,adjustedClose}}`. Daily, default last 12 months |
| `GET /fii/dividends` | `symbols`, `startDate` (default 12 months back), `endDate` (default open, includes announced future payments), `sortBy` (`paymentDate,lastDatePrior,approvedOn,rate,symbol`), `sortOrder` | `dividends[]{symbol,approvedOn,label,lastDatePrior,exDate,paymentDate,rate,relatedTo,isinCode,remarks}` plus `rawRate` described in text |
| `GET /fii/reports` | `symbols`, dates, `sortBy`, `sortOrder`, `page`, `limit`, `allVersions` | `reports[]` with `referenceDate`, `version`, `totalAssets`, `equity`, `sharesOutstanding`, `navPerShare`, `adminFeeRate`, `monthlyReturn`, `monthlyPatrimonialReturn`, `monthlyDividendYield`, `amortizationRate`, `totalInvestors`, `cash`, `governmentBonds`, `privateBonds`, `fixedIncomeFunds`, `totalInvested`, `realEstateAssets`, `cri`, `lci`, `fiiHoldings`, `receivables`, `rentalReceivables`, `distributionsPayable`, `adminFeesPayable`, `totalLiabilities`, and more |
| `GET /fii/properties` | `symbols`, `referenceDate`, `sortBy` (`revenueShare,area,vacancyRate,name`), `sortOrder`, `allVersions` | `fiis[]{symbol,cnpj,referenceDate,version,summary{count,totalArea,vacancyRate,averageVacancyRate,propertiesWithVacancy},properties[]{name,identifier,address,propertyClass,area,unitCount,vacancyRate,delinquencyRate,revenueShare,leasedRate,soldRate,constructionProgress*,constructionCost*,investedShare,confidential}}` |
| `GET /fii/properties/history` | `symbols`, dates, `sortBy`, `sortOrder`, `allVersions` | `history[]{symbol,cnpj,referenceDate,version,summary{...}}`, quarterly |
| `GET /fii/portfolio` | `symbols`, `referenceDate`, `include` (`allocations,properties,financialAssets,fundHoldings,lands,rights`), `allVersions` | `fiis[]{symbol,cnpj,referenceDate,version,summary,allocations[]{assetClass,count,value},properties[],financialAssets[]{assetClass,name,issuer,issuerCnpj,identifier,quantity,value,issue,series,ticker,maturityDate,confidential},fundHoldings[],lands[],rights[]}` |
| `GET /fii/portfolio/history` | `symbols`, dates, `sortBy`, `sortOrder`, `allVersions` | `history[]{...summary, allocations[]}`, quarterly |
| `GET /fii/financials` | `symbols`, `cnpjs`, `year`, dates, `sortBy`, `sortOrder`, `page`, `limit` | `financials[]{symbol,cnpj,year,referenceDate,documentType,fields{...}}`. Keys of `fields` are not enumerated in the docs |
| `GET /fii/annual-reports` | same plus `include` | `reports[]{symbol,cnpj,year,referenceDate,includeSections,fields}` |

FII dividend caveats [DOC]:
- `label` is `RENDIMENTO` or `AMORTIZAÇÃO`. Do not add amortisation into yield.
- `rate` is on the adjusted scale; `rawRate` is the amount actually paid.
- Source is CVM monthly reports plus administrator notices. When real dates are missing, `paymentDate` and `lastDatePrior` fall back to the monthly report reference date, and `remarks` says so (for example "backfilled from FiiMonthlyReports").
- Property and portfolio data is quarterly and published months late; always show `referenceDate`.
- Rates are decimals (0.0328 = 3.28%).

---

## 7. Funds and index composition (`/api/v2/funds/*`, `/api/v2/indexes/*`, Pro)

Source: /docs/fundos and subpages. Covers ETFs, FI-Infra, Fiagro, FIF/FI (open CVM funds, including those without a ticker, by CNPJ), FIDC and FIP. Query by `symbols` or `cnpjs` (max 20).

| Endpoint | Notes |
|---|---|
| `GET /funds/list` | Filters: `assetType` (`fii,fiagro,fiinfra,fif,fidc,fip,etf,other`), `etfCategory` (`fixed-income,equity,crypto,real-estate`), `status`, `search`, `sortBy`. Item: `symbol,cnpj,formattedCnpj,name,legalName,assetType,etfCategory,cvmClassType,cvmClassification,anbimaClassification,b3Classification,isin,administratorName,managerName,status,price,priceDate,navPerShare,rawNavPerShare,priceToNav,asOfDate,equity,totalAssets,totalInvestors,hasSubclasses,fees,updatedAt` |
| `GET /funds/screener` | `assetType` adds `unlisted`; filters `segmentType`, `segment`, `etfCategory`, `classification` (`renda-fixa,multimercado,acoes,cambial,fmp-fgts`), `manager`; `{key}Min/Max`; `limit` 0–200. Item adds `fund{cnpj,type,segmentType,segment,mandate,managementType,etfCategory,managerName,administratorName,reportDate,lastDividendDate}` and `metrics{averageDailyTradedValue,dividendYield,lastDividend,lastDividendYield,incomeMonths12m,navPerShare,priceToNav,equity,totalInvestors,priceChange12m,totalFeePercent,...}`. Screens FIIs too |
| `GET /funds/indicators` | `funds[]{symbol,cnpj,name,assetType,asOfDate,price,priceDate,navPerShare,rawNavPerShare,priceToNav,equity,totalAssets,totalInvestors,dailyApplications,dailyRedemptions,sharesOutstanding,monthlyReturn,patrimonialMonthlyReturn,dividendYieldMonthly,subclasses}` |
| `GET /funds/nav/history` | `history[]{symbol,cnpj,date,classOrSeries,subclassId,totalAssets,navPerShare,rawNavPerShare,equity,dailyApplications,dailyRedemptions,totalInvestors,monthlyReturn}`. Daily for FI/FIF, monthly for FIDC |
| `GET /funds/profile` | FI/FIF monthly profile: `investorBreakdown`, `risk`, `liquidity`, `concentration`, `privateCredit` |
| `GET /funds/dividends` | `assetType` filter (`etf,fiagro,fiinfra,fif,fidc,fip,other`); `dividends[]{symbol,cnpj,assetType,declaredDate,lastDatePrior,exDate,paymentDate,rate,label,isinCode}`. A FII ticker returns 400. Dates are never estimated. Reviewed monthly |
| `GET /funds/portfolio` | CVM CDA by bucket: `include` = `publicBonds,fundHoldings,creditAssets,listedSecurities,receivables,payables` |
| `GET /funds/holdings` | Look-through composition: `view` = `lookthrough|direct|tree`, `assetClass`, `limit` 1–500. `summary{holdingsCount,top10WeightPercent,assetClasses,countries,sectors,...}`, `holdings[]{rank,weightPercent,...}`. Since Nov 2026 look-through goes 5 levels deep with a 0.01% threshold |
| `GET /funds/exposure` | `positions=WRLD11:10000,IVVB11:30%` (up to 200) → consolidated exposure: `companies[]`, `countries`, `sectors`, `assetClasses`, `coverage`. A portfolio X-ray across ETFs and funds |
| `GET /funds/holders` | Which funds hold a stock or fund: `symbol` or `cnpj`, `scope` = `direct|indirect|all`, `include` = `movers,direct` |
| `GET /funds/crowding`, `/funds/crowding/history`, `/funds/crowding/timeline` | Aggregate fund money per company and sector, monthly flow, buyers and sellers. `region` = `all|brazil|foreign` |
| `GET /funds/holdings/history` | Monthly weight, value and quantity of one asset in one fund (default 24 months) |
| `GET /funds/fiagro/reports`, `/funds/fiagro/portfolio` | Fiagro monthly reports and allocations |
| `GET /funds/fidc/reports`, `/funds/fidc/portfolio` | FIDC reports, maturity, delinquency and risk buckets |
| `GET /funds/fip/reports` | FIP quarterly or four-monthly reports |
| `GET /indexes/list` | `search` → `indexes[]{symbol,name,trackingFund{symbol,name},referenceDate}` |
| `GET /indexes/composition` | `symbols` (e.g. `IBOV,SMLL`, max 20), `referenceDate`, `page`, `limit` 1–500 → `indexes[]{symbol,name,approximated,referenceDate,holdingsCount,trackingFund,holdings[]{rank,symbol,name,isin,assetClass,country,sector,weightPercent},summary{countries,sectors,sectorCoveragePercent},pagination}` |

Index composition is **approximate**: it is the portfolio of the largest tracking ETF from the CVM monthly filing, months late, not the official B3 portfolio.

---

## 8. Tesouro Direto (`/api/v2/treasury/*`, Pro)

Source: /docs/tesouro-direto and subpages. Data from the Tesouro Nacional public file, updated once a day. Covers Selic, Prefixado, IPCA+, IGP-M, Renda+ and Educa+. Symbol format: `tesouro-selic-01032031` (name plus maturity `DDMMYYYY`).

- **`GET /treasury/list`** — params: `page`, `limit`, `search`, `indexer` (`selic,prefixado,ipca,igpm`), `couponType` (`zero,semestral`), `sortBy` (`symbol,bondType,maturityDate,durationDays,baseDate,buyRate,sellRate,buyPrice,sellPrice,basePrice`), `sortOrder`.
- **`GET /treasury/indicators`** — `symbols` (max 20). Unknown codes are omitted.
- **`GET /treasury/indicators/history`** — `symbols`, `startDate` (default 12 months), `endDate`, `sortBy`, `sortOrder` → `results[]{symbol,bondType,indexer,couponType,maturityDate,rateInfo,history[]{baseDate,buyRate,sellRate,buyPrice,sellPrice,basePrice}}`.
- Item fields: `symbol`, `bondType`, `indexer`, `couponType`, `maturityDate`, `durationDays`, `baseDate`, `buyRate`, `sellRate`, `buyPrice`, `sellPrice`, `basePrice`, `rateInfo{rateType,rateUnit,description}`.
- Rates are % per year but mean different things: spread over Selic for Tesouro Selic, nominal for Prefixado, real for IPCA+ and IGP-M. Read `rateInfo`.
- History depth is not stated **[UNVERIFIED]**.

## 9. Debentures (`/api/v2/debentures/*`, Pro)

Source: /docs/debentures/listagem, /perfil. Public registry, updated daily. No market prices or PU.

- **`GET /debentures/list`** — params: `symbols`, `cnpjs`, `search`, `status` (`active|inactive`), `index` (`di,ipca,pre,igp-m,inpc,tr,usd,eur,none`), `incentivized`, `maturityFrom`, `maturityTo`, `sortBy` (`symbol,maturityDate,issueDate`), `sortOrder`, `page`, `limit` (1–100).
  - Item: `symbol`, `isin`, `issuerCnpj`, `issuerName`, `issuerTicker`, `status`, `series`, `issueNumber`, `issueDate`, `maturityDate`, `removedDate`, `removedReason`, `index`, `indexPercent`, `interestRate`, `nominalValueAtIssue`, `nominalValue`, `nominalValueDate`, `quantityIssued`, `quantityOutstanding`, `incentivized`, `guarantee`.
- **`GET /debentures/profile`** — `symbols` (max 20). Adds `quantityInTreasury`, `quantityRedeemed`, `quantityCancelled`, `profitabilityStartDate`, `cvmRegistration`, `cvmRegistrationDate`, `earlyRedemptionAllowed`, `interest{every,unit,dayCount}`, `amortization{every,unit,percent,method}`, `agents{trustee,paymentAgent,depositary,leadUnderwriter}`.

---

## 10. Macro, currency, crypto

**Macro** (Startup and above) — /docs/macro, /latest, /available
- `GET /api/v2/macro` — params: `symbols` (max 20), `startDate` (default 12 months), `endDate`, `sortOrder` (default `desc`), `limit` (**default 20 observations per series**; raise it for daily series).
  - Response: `results[]{series{slug,name,description,unit,frequency,category,startDate},observations[]{date,value}}`, plus `warnings` (alias used) and `errors` (unknown code).
- `GET /api/v2/macro/latest` — `symbols` optional (all if omitted) → `results[]{series,latest{date,value}}`.
- `GET /api/v2/macro/available` — public; params `q`, `category` (`interestRate,inflation,monetary,activity,labor,external`).
- 15 series: `selic`, `selicovernight`, `cdi`, `tr`, `ipca`, `ipca12m`, `inpc`, `igpm`, `igpdi`, `ibcbr`, `pibmensal`, `desemprego`, `m1`, `m4`, `reservas`.
- Units seen: `percentPerYear`, `percent`, `percentPerDay`. Whether `selic` and `cdi` come as annual or daily rates should be checked via `series.unit` on a live call.
- **Deprecated**: `/api/v2/prime-rate` (use `selic`) and `/api/v2/inflation` (use `ipca12m`), sunset 31/07/2026. Their parameters and country list are not in the current docs **[UNVERIFIED]**.

**Currency** (Startup and above) — /docs/moedas, /historico, /available
- `GET /api/v2/currency?currency=USD-BRL,EUR-BRL` → `currency[]{fromCurrency,toCurrency,name,high,low,bidVariation,percentageChange,bidPrice,askPrice,updatedAtTimestamp,updatedAtDate}`. Numbers are strings.
  - Source is PTAX: bulletins on business days from 10:00 to about 13:00; the value is frozen until the next business day. It is not the commercial dollar.
- `GET /api/v2/currency/historical` — params: `currency` (max 20), `startDate`, `endDate`, `sortOrder`, `limit` (default 365) → `results[]{pair,fromCurrency,toCurrency,observations[]{date,value}}`.
  - Direct pairs (X-BRL) on Startup and above; inverse and cross pairs on Pro and above.
  - Currencies: USD, EUR, GBP, JPY, CHF, CAD, AUD, DKK, NOK, SEK.
- `GET /api/v2/currency/available?search=` → `currencies[]{name,currency}`.

**Crypto** (Startup and above) — /docs/criptomoedas, /available
- `GET /api/v2/crypto` — params: `coin` (e.g. `BTC,ETH`), `currency` (default BRL), `range`, `interval`, `startDate`, `endDate`.
  - Response: `coins[]{currency,currencyRateFromUSD,coinName,coinImageUrl,coin,regularMarketChange,regularMarketPrice,regularMarketChangePercent,regularMarketDayLow,regularMarketDayHigh,regularMarketDayRange,regularMarketVolume,marketCap,regularMarketTime}` plus `historicalDataPrice`, `usedRange`, `usedInterval` when history is requested.
  - `marketCap` is always 0. Change and volume are a rolling 24 hours. Daily history is full UTC days.
  - An unknown coin fails the whole request with 400; 503 if the quote is unavailable.
- `GET /api/v2/crypto/available?search=` → `coins[]` (the example lists 16: BTC, ETH, ADA, BNB, USDT, XRP, DOGE, SOL, USDC, DOT1, UNI3, BCH, LTC, LINK, MATIC, AVAX; the full count is not stated).

---

## 11. News (`/api/v2/news*`, Pro)

Source: /docs/noticias and subpages.

- **`GET /api/v2/news`** (company news) — params: `tickers` (max 20; a stock ticker also returns other share classes), `eventTypes` (`earnings,dividends,guidance,mna,financing,buyback,rating,analyst,management,legal_regulatory,operations,market_move,macro,other`), `sentiment` (`positive,negative,neutral,mixed`), `minImportance` (1–5), `from`, `to`, `updatedSince`, `limit` (1–100, default 20), `cursor`, `includeArticle` (default `false`).
- **`GET /api/v2/news/market`** — same params without `tickers`.
- **`GET /api/v2/news/{id}`** — UUID or slug; adds `related[]` (up to 6).
- Item: `id`, `slug`, `url`, `title`, `description`, `summary`, `image{url,smallUrl,width,height,alt,source,credit,license,licenseUrl,sourceUrl}`, `keyPoints[]`, `article` (Markdown), `eventType`, `scope`, `sentiment{label,score}`, `importance`, `topics[]`, `assets[]{ticker,tickers,name,type,relevance,sentiment,reason}`, `sources[]{name,title,url,publishedAt}`, `publishedAt`, `updatedAt`, `articleWrittenAt`. Top level has `nextCursor`.
- Titles, summaries and articles are **AI-generated** from the listed sources, merging several outlets per event. No redistribution or licensing terms are stated in the docs.

---

## 12. Options and futures (Pro, end of day only)

**Stock, ETF and index options** — /docs/opcoes and subpages
- Data arrives about 21:00 Brasília. History since 2009 (about 12 months for DOL and WDO, which need `market=currency`).
- Symbol format: 4 letters + month letter (A–L calls, M–X puts) + strike id. The strike in BRL comes from the chain, not the symbol.

| Endpoint | Params | Response |
|---|---|---|
| `GET /api/v2/options/expirations` | `underlying`, `includeExpired` | `underlying`, `tradedOnly`, `expirations[]` |
| `GET /api/v2/options/strikes` | `underlying`, `expirationDate`, `side` (`call|put`) | `strikes[]` |
| `GET /api/v2/options/chain` | `underlying`, `expirationDate`, `date`, `side`, `minStrike`, `maxStrike` | `series[]{symbol,underlyingSymbol,side,market,optionStyle,strike,allocationRoundLot,expirationDate,firstTradeDate,lastTradeDate,openInterest,openInterestChange,openInterestDate,date,open,high,low,average,close,referencePrice,bid,ask,trades,volume,financialVolume}` |
| `GET /api/v2/options/historical` | `symbol`, `expirationDate`, `strike`, `startDate`, `endDate`, `sortOrder` | `option{..., history[]}` |
| `GET /api/v2/options/analytics` | chain params plus `limit` (1–500) | `analytics[]` adds `model`, `priceSource`, `underlyingPrice`, `optionPrice`, `riskFreeRate`, `dividendYield`, `timeToExpirationYears`, `impliedVolatility`, `delta`, `gamma`, `theta`, `vega`, `rho`, `confidence`, `nullReason` |
| `GET /api/v2/options/analytics/history` | as historical | `option{..., analytics[]}` |
| `GET /api/v2/options/iv-rank` | `underlying` (max 20), `history` | `results[]{underlying,date,iv,high,low,ivRank,ivPercentile,windowStart,windowDays,reason}` |
| `GET /api/v2/options/positions` | chain params | `positions[]{symbol,side,strike,openInterest,openInterestChange,openInterestDate,reportDate,coveredQuantity,blockedQuantity,uncoveredQuantity,totalPositionQuantity,reportedOpenInterest}` |
| `GET /api/v2/options/positions/history` | as historical | `option{..., positions[]}` |

- Greeks: binomial tree for American style, Black-Scholes-Merton for European, calculated on the close.
- Some pages refer to the chain as `/api/v2/options/series`, but the documented path is `/options/chain`.

**Futures** — /docs/futuros and subpages
- About 1 year of history, updated nightly. Contract code: `{ASSET}{MONTH_LETTER}{YY}` (e.g. `WINM26`, `DI1F27`).
- Assets mentioned: WIN, WDO, DI1, DAP, BGI, ICF, CCM, SJC, index and dollar.

| Endpoint | Params | Response |
|---|---|---|
| `GET /api/v2/futures/list` | `asset`, `segment` (`financial|agribusiness`), `includeExpired`, `page`, `limit` (1–100), `sortBy`, `sortOrder` | `futures[]{symbol,underlyingAsset,assetDescription,segment,quotationType,expirationDate,firstTradeDate,lastTradeDate,contractMultiplier,allocationRoundLot,tradingCurrency,deliveryType,exerciseType,isin,cficCode}` |
| `GET /api/v2/futures/specs` | `symbols` (max 20) | `specs[]` with the same fields |
| `GET /api/v2/futures/quote` | `symbols` (max 20) | `quotes[]` adds `date,open,high,low,average,close,settlement,settlementRate,referencePrice,oscillationPct,trades,volume,financialVolume` |
| `GET /api/v2/futures/historical` | `symbol` (single), `startDate`, `endDate`, `sortOrder` | `future{..., history[]}`; `open` is always null |
| `GET /api/v2/futures/term-structure` | `asset`, `includeExpired` | `contracts[]`, nearest first |

- For rate contracts (DI1, DAP), prices are % per year, `settlement` is in BRL and the rate is in `settlementRate`. The DI curve comes from `term-structure?asset=DI1`.

**Options on futures** — /docs/futuros/opcoes
- Eight endpoints mirroring the stock options set under `/api/v2/futures/options/`.
- `/futures/options/expirations` and `/futures/options/chain` are confirmed in the docs; `strikes`, `historical`, `analytics`, `analytics/history`, `positions` and `positions/history` are **[INFERRED]** from the page slugs. Confirm in `openapi.json`.
- About 12 months of history. Underlyings: BGI, ICF, CCM, SJC, and others with lower volume.

---

## 13. Bulk files (Pro annual or Business)

Source: /docs/arquivos-completos

- `GET /api/v2/bulk` lists the files.
- `GET /api/v2/bulk/daily-prices` returns metadata plus a temporary `url`. `cash-dividends` and `stock-dividends` presumably follow the same pattern **[INFERRED]**.
- Format: CSV, gzip, UTF-8. Generated every morning with the previous session.

| File | Columns |
|---|---|
| `daily-prices` | `symbol,date,open,high,low,close,volume,adjustedClose,rawOpen,rawHigh,rawLow,rawClose` (all B3 stocks, units, FIIs, ETFs, BDRs; no indices) |
| `cash-dividends` | `symbol,assetIssued,paymentDate,paymentDateIsDeadline,verified,rate,rawRate,relatedTo,approvedOn,isinCode,label,lastDatePrior,exDate,remarks,bdr` (includes FII rendimentos and amortisations) |
| `stock-dividends` | `symbol,assetIssued,factor,completeFactor,approvedOn,isinCode,label,lastDatePrior,exDate,remarks` |

- Link response: `generatedAt`, `dataThrough`, `dataset`, `format`, `rows`, `bytes`, `sha256`, `columns`, `url`, `expiresAt`.
- Each link request counts as one API request; maximum 20 links per file per 24 hours.
- The text says the link lasts 10 minutes, but the example shows a 100-minute gap; trust `expiresAt`.

---

## 14. MCP, SDKs, other

**MCP server** — /docs/mcp
- URL: `https://brapi.dev/api/mcp/mcp`, HTTP transport, OAuth scope `mcp:read`, read-only.
- 94 tools: 10 discovery tools need no login; the rest mirror the REST endpoints (for example `get_stock_quote`, `get_stock_dividends`, `get_fii_dividends`, `get_funds_exposure`, `get_treasury_indicators`, `get_account_capabilities`).
- Same quota and limits as REST.
- Error codes: `INVALID_ARGUMENT`, `AUTH_REQUIRED`, `AUTH_EXPIRED`, `AUTH_INVALID`, `FEATURE_NOT_AVAILABLE`, `PLAN_LIMIT`, `RATE_LIMITED`, `NO_DATA`, `UPSTREAM_ERROR`, `INTERNAL_ERROR`.

**SDKs** — /docs/sdks, /docs/sdks/typescript
- Official: TypeScript (`npm install brapi`) and Python (`pip install brapi`, 3.9+), generated from OpenAPI, MIT licence.
- TypeScript defaults: 2 retries (connection errors, 408, 409, 429, 5xx), 60 s timeout.
- The documented SDK surface is mostly legacy (`client.quote.retrieve`, `client.quote.list`) plus `client.v2.crypto`, `client.v2.currency`, `client.v2.macro`. Coverage of the newer v2 stock, FII and fund endpoints is not shown **[UNVERIFIED]**.
- There is **no .NET or Dart SDK**. The C# example page uses plain `HttpClient` with a Bearer header against legacy `/api/quote/{ticker}`.

**Logos**
- Returned as URLs in `logourl` (v2 quote and legacy), `logoUrl` (tickers, profile, screener), `logo` (legacy list) and `coinImageUrl` (crypto).
- The URL pattern and hosting are not documented **[UNVERIFIED]**.

**Not available** [DOC or absent from docs]
- No WebSocket, streaming or webhooks.
- No real-time data (at least 15 minutes delay on all plans).
- No order book or tick data.
- No US-listed stocks (only BDRs, with `bdrRatio` and the `bdr{}` dividend breakdown).
- No debenture prices.
- No official index portfolios.
- No public changelog page (`/changelog` returns 404). The only dated changes found: the two endpoint sunsets on 31/07/2026, and the funds look-through depth change in November 2026.

---

## 15. Open items to confirm with the Pro key or `openapi.json`

1. Exact Pro gating for `statistics?mode=history`, `financial-data`, `cash-flow` and `value-added`, and the real fundamentals start year (2009, 2010 or 2011).
2. `GET /api/v2/user/usage` response shape.
3. Whether fractional tickers (`PETR4F`) are accepted by quote and historical.
4. Whether `/api/v2/prime-rate` and `/api/v2/inflation` still respond after the sunset date.
5. Whether `/stocks/quote` and `/stocks/historical` fully serve FIIs, ETFs and BDRs (the docs say yes for quote; FIIs also have `/fii/historical`).
6. Whether JCP `rate` is gross or net of withholding tax.
7. Units of `selic` and `cdi` in macro (`percentPerYear` or `percentPerDay`).
8. Tesouro history depth.
9. Logo URL host and format, since the app proxies logos through `/api/market/logo/{ticker}`.
10. The remaining options-on-futures paths.
11. Coverage of new v2 endpoints in the SDKs (not relevant to the .NET backend, which would use `HttpClient`).
