# Levantamento de 31/12/2026 (API)

Leitura de código em `origin/main` (`01e3d6d`; conferido que `a280687` não mudou os arquivos citados). Nada foi medido em produção. As contagens por rota são deduzidas do código. Linhas podem ter andado: confirme antes de editar.

Abreviações: Infra = `src/CompreiNoTopo.Infrastructure`, App = `src/CompreiNoTopo.Application`, Api = `src/CompreiNoTopo.Api`, SCE = `Infra/.../ServiceCollectionExtensions.cs`.

## 1. O que pesa no consumo

| # | Fato | Onde |
|---|---|---|
| 1 | Cotação B3: 120 s aberto, 30 min fechado, resposta nula 120 s. Por instância, sem trava | `Infra/Market/MarketProxyService.BrapiPrices.cs:16,45-49,91` |
| 2 | Velas, inclusive diárias: os mesmos 120 s / 30 min. Último bom 24 h | `MarketProxyService.BrapiPrices.cs:260-261` |
| 3 | Pregão: seg–sex, 10h–18h, sem feriado | `MarketProxyService.BrapiPrices.cs:15,38-43` |
| 4 | `/quotes`: máximo 105 tickers, fatias de 35; o lote da BRAPI é 20, então cada fatia vira 20 + 15 | `App/UseCases/Market/QueryMarketQuotes.cs:14`; `Infra/Market/Brapi/BrapiBatcher.cs:11-13` |
| 5 | Sparkline: 1 h; 15 min com menos de 2 fechamentos | `MarketProxyService.BrapiPrices.cs:113` |
| 6 | Proventos BRAPI: rota antiga, 1 ticker por requisição, 1 vez por dia UTC | `MarketProxyService.Brapi.cs:383-424` |
| 7 | Histórico diário da carteira: 1 requisição por ticker, cache de 1 h. Roda em reconcile, nova transação, importações e avaliação manual | `TwrMarketRefresh.cs:46-58` e casos de uso |
| 8 | Perfil de ação com cache frio: cerca de 7 requisições. Cotação e velas em paralelo, sem trava | `AssetProfile.cs:29,134`; `Profile.cs:15,65-66,104` |
| 9 | Cotação Yahoo: 12 s. Velas Yahoo: 12 s intraday, 60 s demais. Não contam na cota | `Quotes.cs:73,266` |

`/quotes` com 105 tickers da B3 e cache frio: até 12 requisições (6 de cotação, 6 de sparkline). Aquecido: 6 a cada 120 s.

## 2. Prazos de guarda hoje (todos constantes)

| Dado | Prazo | Onde |
|---|---|---|
| Proventos | 6 h; falha 10 min; Firestore 24 h | `CorporateEvents.cs:299,313,381` |
| Perfil | 10 min; empresa 24 h (Firestore), 1 h memória | `AssetProfile.cs`, `Profile.cs` |
| Catálogo | 1 vez por dia UTC; falha 15 min | `BrapiCatalog.cs:17,33-37` |
| Demonstrativos | memória 24 h, Firestore 7 dias | `BrapiFinancialsReader.cs:20` |
| FII | indicadores 24 h, imóveis 7 dias | `BrapiFiiReader.cs:18,107-111` |
| Buscador | 15 min | `BrapiScreenerReader.cs:20-25` |
| Notícias BRAPI | 30 min por lote | `BrapiNewsReader.cs:20,27` |
| RSS e Yahoo news | 5 min | `NewsAndLogoService.cs:66` |
| Macro | 15 min; curva 6 h; SGS 30 min | `DadosDeMercadoService.Macro.cs:52,57,80,194` |
| Agenda | 6 h; subscrições 24 h | `MarketCalendarService.cs:51,140-174,477` |
| Logo | 24 h; falha 1 h | `NewsAndLogoService.cs:71-72` |
| Índices de comparação | 6 h | `BenchmarkHistory.cs:81-82` |

`IMemoryCache` com `SizeLimit = 512` (SCE:64). Sem cache distribuído.

## 3. Orçamento da BRAPI

`Infra/Market/Brapi/BrapiBudget.cs:15-47`. Variáveis e padrão: `BRAPI_DAILY_BUDGET` 12.000, `BRAPI_QUOTE_DAILY_BUDGET` 6.000, `BRAPI_RECONCILE_BUDGET` 200, `BRAPI_MONTHLY_QUOTA` 500.000, `BRAPI_MAX_CONCURRENCY` 8, `BRAPI_BATCH_SIZE` 20. Os diários e o lote são lidos a cada uso. Mensal e concorrência são lidos no construtor. O dia é UTC. O contador fica em `market/shared/usage/brapi` e reinicia por dia.

## 4. Administração hoje

- Acesso: `ALLOWED_EMAILS` e `ADMIN_EMAILS`, lidas na partida (`OAuthPkceService.cs:80-115`). O administrador precisa estar nas duas.
- Rotas de admin em `Api/Endpoints/AdminEndpoints.cs`; regra em `Api/Security/access.csv` (`AdminInvestor,admin:write,current`).
- `GET /api/v1/admin/system/status` já mostra o consumo do dia da BRAPI.
- `GetSystemConfigAsync` lê `system/config` (`FirestoreSharedMarketRepository.cs:256`). `SystemConfigSnapshot` tem `SchemaVersion`, `MaintenanceMode`, `UpdatedBy`, `UpdatedAt` (`Domain/Entities/PortfolioEntities.cs:300`). Sem chamador.
- Chaves por ambiente: `MARKET_B3_PRIMARY`, `MARKET_CATALOG_MODE`, `DISABLED_FUNDAMENTALS`, `DISABLED_MARKET_ADAPTERS`, `Market:BdiEnabled`, `Fundamentals:Enabled`, `CNT_DISABLE_RISK`, `CNT_DISABLE_FIRE`, `Portfolio:Maintenance`, `Portfolio:PauseImports`, `Portfolio:PauseTransactions` e as de migração.

## 5. IA

`Infra/Ai/GeminiAiService.cs`: modelos por `GEMINI_PRIMARY_MODEL` (padrão `gemini-4-hydrogen`) e `GEMINI_FALLBACK_MODEL` (`gemini-3.5-flash-lite`), l.43-48. Pausa de 5 min (l.26). Entrada: 12 manchetes de 180 caracteres, 20 tickers, 8 planilhas, 40 colunas (l.291-293). Sem contagem de uso.

## 6. Limites

SCE:394-418, por minuto: global 2.400; por usuário api 240, oauth 30, ai 30. Montados na partida.

## 7. Listas e valores fixos

- 17 ativos de descoberta: `MarketProxyService.cs:41`.
- Consultas de notícias: `NewsAndLogoService.cs:207-209`.
- CDI 12,15 e IPCA 4,50 de reserva: `FixedIncomeYieldEngine.cs:34-35`. Feriados nacionais: `IsBusinessDay` (l.146).

## 8. Estimativa

Carteira de 50 tickers da B3, pregão de 8 h, uma instância, tela aberta o tempo todo:

| | Requisições de cotação por dia |
|---|---|
| Hoje (app em lotes de 25, guarda de 120 s) | 4 a cada 2 min = 960 |
| Proposto (lote de 20, janela de 5 min) | 3 a cada 5 min = 288 |

É uma conta, não uma medição. A tarefa 2.2 mede em produção.
