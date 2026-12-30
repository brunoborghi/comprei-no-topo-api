# Sondagem da API da BRAPI (D0.1)

Feita em 30/12/2026 **sem a chave**, com os tickers que a BRAPI libera para teste. `BRAPI_TOKEN` não existia no ambiente. As respostas estão em `tests/CompreiNoTopo.Tests/Fixtures/brapi/v2/`. O teste é `BrapiLiveProbeTests`.

| Ponto | Resultado | Prova |
|---|---|---|
| S1 · custo de um lote | **Em aberto** | Sem chave, 4 tickers em `/stocks/quote` baixaram `RateLimit-Remaining` em 1, o mesmo que um ticker. Falta medir 20 tickers na cota do mês |
| S2 · JCP bruto ou líquido | **Confirmado: bruto** | `rawRate` do JCP mensal de ITUB4: 0,01765 com alíquota de 15% e 0,018182 com 17,5% dão o mesmo líquido, cerca de 0,015 |
| S3 · `/stocks/*` serve FII, ETF, BDR e unit | **Em aberto** | `tickers/coverage` declara `quote` e `historical` para todos os 20 primeiros de cada tipo (13 units). Sem chave, MXRF11 deu 401 em `/stocks/quote`, `/stocks/historical` e `/stocks/dividends`. Falta a resposta real |
| S4 · fracionário | **Em aberto** | `tickers/coverage` declara `quote` e `historical` para PETR4F e nega `stockDividends`. A cotação deu 401 sem chave |
| S5 · `rawRate` igual ao valor reconstituído | **Confirmado desde 30/06/2008; descartado antes** | `cashDividends[].rate` × `stockDividends[].factor` contra `rawRate`, em ITUB4. Detalhe abaixo |
| S6 · unidade de `selic` e `cdi` | **Confirmado** | `unit` em `/macro/available`: `selic` em % ao ano, `cdi` e `selicovernight` em % ao dia |
| S7 · profundidade do Tesouro | **Em aberto** | Um título só (Selic 01/03/2031), pedido desde 2000: 473 dias, de 03/02/2025 a 28/12/2026. Não diz se o início é o do título ou o da base |
| S8 · `/user/usage` e `RateLimit-*` | **Em aberto** | `openapi.json` descreve `usage.planLimit`, `currentUsage`, `remainingUsage` e `usageWindow`. A rota deu 401 sem chave. Falta saber se `RateLimit-*` com chave descreve o mês |
| S9 · `logoUrl` | **Confirmado** | `https://icons.brapi.dev/icons/<TICKER>.svg` nos 2.511 ativos de `/tickers`. O host já está em `LogoPolicy` |
| S10 · início dos fundamentos | **Confirmado para PETR4: 2010** | `endDate` mais antigo: 31/12/2010 nas três demonstrações anuais. `cash-flow` e `financial-data` responderam sem chave para o ticker de teste. O acesso do plano a outros tickers fica em aberto |
| S11 · opções sobre futuros | **Confirmado** | Oito caminhos `/api/v2/futures/options/*` em `openapi.json`. `expirations?underlying=BGI` deu 200 |
| S12 · data preenchida pelo relatório mensal | **Em aberto** | Nos 249 rendimentos de MXRF11 e HGLG11, `remarks` é vazio e `exDate` é nulo. Nenhum caso visto; 16 vieram com `verified` falso, sem prova de que isso marque a data aproximada |

## Consequências

- **Critério de saída de D0.1 não atingido.** S1, S3, S4 e S8 pedem a rodada com a chave antes da Onda 1. O teto de D0.3 fica como está: nada indica cobrança por ticker.
- **1B, valores antigos.** Em ITUB4, a regra atual e o `rawRate` coincidem em 307 proventos. Nos 11 com registro entre 31/10/2007 e 30/05/2008 a regra dá 1,25 vez o `rawRate`; nos 175 anteriores, 2,5 vezes. Trocar para `rawRate` muda o valor e o identificador desses eventos.
- **1B, identificador.** Mesmo onde os valores coincidem, dois identificadores mudam na quarta casa decimal: 09/12/2025 (0,36975) e 21/11/2008 (0,38965). A 1B precisa ligar o identificador antigo ao novo. `BrapiRecordedDividendsTests` guarda os casos.
- **1B, roteamento.** FII em `/funds/dividends` dá 400 `FII_DIVIDENDS_MISUSE`. Para FI-Infra, Fiagro, FIP e FIDC a BRAPI recomenda `/funds/dividends`; para FII, `/fii/dividends`. As duas rotas podem devolver os eventos em ordem diferente da API antiga.
- **1C.** `/tickers` traz fracionários (356 dos primeiros 2.000 códigos terminam em F).

## Rodada com a chave

Com `BRAPI_TOKEN` só no ambiente do processo, o mesmo teste mede S1 e S8, consulta S3 por tipo sem gravar o ticker e grava as rotas fechadas de S4 e S6:

```
dotnet test tests/CompreiNoTopo.Tests -c Release --filter "FullyQualifiedName~BrapiLiveProbeTests.Keyed" --logger "console;verbosity=detailed"
```

Gasta perto de 40 requisições da cota.
