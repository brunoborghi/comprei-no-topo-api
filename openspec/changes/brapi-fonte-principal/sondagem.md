# Sondagem da API da BRAPI (D0.1)

Feita em 30/12/2026 com os tickers que a BRAPI libera para teste: primeiro sem a chave, depois com a chave, rodada pelo titular. A rodada com chave não trouxe nada novo para S7, S10 e S12. As respostas estão em `tests/CompreiNoTopo.Tests/Fixtures/brapi/v2/`. O teste é `BrapiLiveProbeTests`.

| Ponto | Resultado | Prova |
|---|---|---|
| S1 · custo de um lote | **Em aberto** | Sem chave, 4 tickers em `/stocks/quote` baixaram `RateLimit-Remaining` em 1, o mesmo que um ticker. Com chave, o lote de 20 respondeu 200, mas o custo medido saiu só no console. Faltam as linhas `S1` da saída |
| S2 · JCP bruto ou líquido | **Confirmado: bruto** | `rawRate` do JCP mensal de ITUB4: 0,01765 com alíquota de 15% e 0,018182 com 17,5% dão o mesmo líquido, cerca de 0,015 |
| S3 · `/stocks/*` serve FII, ETF, BDR e unit | **Confirmado para FII; em aberto para os outros tipos** | Com chave, `regularMarketPrice` em `/stocks/quote` e `historicalDataPrice` com `rawClose` em `/stocks/historical`, para MXRF11. Unit, ETF, BDR, FI-Infra e Fiagro: `tickers/coverage` declara os dois; o resultado real saiu só no console. Faltam as linhas `S3` |
| S4 · fracionário | **Confirmado, com limite** | Com chave, `/stocks/quote` e `/stocks/historical` respondem a PETR4F com preço e volume próprios. No histórico, `rawOpen`, `rawHigh`, `rawLow` e `rawClose` vêm nulos. `tickers/coverage` nega `stockDividends` |
| S5 · `rawRate` igual ao valor reconstituído | **Confirmado desde 30/06/2008; descartado antes** | `cashDividends[].rate` × `stockDividends[].factor` contra `rawRate`, em ITUB4. Detalhe abaixo |
| S6 · unidade de `selic` e `cdi` | **Confirmado** | `series.unit` em `/macro`, com chave, igual a `/macro/available`: `selic` em % ao ano, `cdi` em % ao dia. `selicovernight` em % ao dia, só em `/macro/available` |
| S7 · profundidade do Tesouro | **Em aberto** | Um título só (Selic 01/03/2031), pedido desde 2000: 473 dias, de 03/02/2025 a 28/12/2026. Não diz se o início é o do título ou o da base |
| S8 · `/user/usage` e `RateLimit-*` | **Formato confirmado; período de `RateLimit-*` em aberto** | Com chave, `/user/usage` deu 200 com `usage.currentUsage`, `remainingUsage`, `planLimit` e `usageWindow.type`: o teste exige os quatro antes de gravar as rotas fechadas. Se `RateLimit-*` descreve o mês saiu só no console. Faltam as linhas `S8` |
| S9 · `logoUrl` | **Confirmado** | `https://icons.brapi.dev/icons/<TICKER>.svg` nos 2.511 ativos de `/tickers`. O host já está em `LogoPolicy` |
| S10 · início dos fundamentos | **Confirmado para PETR4: 2010** | `endDate` mais antigo: 31/12/2010 nas três demonstrações anuais. `cash-flow` e `financial-data` responderam sem chave para o ticker de teste. O acesso do plano a outros tickers fica em aberto |
| S11 · opções sobre futuros | **Confirmado** | Oito caminhos `/api/v2/futures/options/*` em `openapi.json`. `expirations?underlying=BGI` deu 200 |
| S12 · data preenchida pelo relatório mensal | **Em aberto** | Nos 249 rendimentos de MXRF11 e HGLG11, `remarks` é vazio e `exDate` é nulo. Nenhum caso visto; 16 vieram com `verified` falso, sem prova de que isso marque a data aproximada |

## Consequências

- **Critério de saída de D0.1 não atingido.** Faltam as linhas `S1`, `S3` e `S8` do console da rodada com chave. Até lá, o teto de D0.3 fica como está e a tarefa 0.2 segue aberta.
- **1A, IFIX.** Pedido como `IFIX`, volta como `IFIX.SA` em `symbol` e também em `requestedSymbol`. Quem casa a resposta com o pedido compara por `BrapiSymbols.Canonical`. As velas vêm só com fechamento, como o design previa.
- **1A, fracionário.** Sem preço bruto no histórico, PETR4F serve para cotação, não para fechamento bruto.
- **1B, valores antigos.** Em ITUB4, a regra atual e o `rawRate` coincidem em 307 proventos. Nos 11 com registro entre 31/10/2007 e 30/05/2008 a regra dá 1,25 vez o `rawRate`; nos 175 anteriores, 2,5 vezes. Trocar para `rawRate` muda o valor e o identificador desses eventos.
- **1B, identificador.** Mesmo onde os valores coincidem, dois identificadores mudam na quarta casa decimal: 09/12/2025 (0,36975) e 21/11/2008 (0,38965). A 1B precisa ligar o identificador antigo ao novo. `BrapiRecordedDividendsTests` guarda os casos.
- **1B, roteamento.** FII em `/funds/dividends` dá 400 `FII_DIVIDENDS_MISUSE`. Para FI-Infra, Fiagro, FIP e FIDC a BRAPI recomenda `/funds/dividends`; para FII, `/fii/dividends`. As duas rotas podem devolver os eventos em ordem diferente da API antiga.
- **1C.** `/tickers` traz fracionários (356 dos primeiros 2.000 códigos terminam em F).

## Rodada com a chave

Com `BRAPI_TOKEN` só no ambiente do processo, o teste mede S1 e S8 e consulta S3 por tipo. Esses resultados saem **só no console**; as respostas de S4 e S6 são gravadas:

```
dotnet test tests/CompreiNoTopo.Tests -c Release --filter "FullyQualifiedName~BrapiLiveProbeTests.Keyed" --logger "console;verbosity=detailed"
```

Gasta perto de 40 requisições da cota.
