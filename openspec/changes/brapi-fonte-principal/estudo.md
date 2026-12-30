# Estudo: BRAPI Pro como fonte principal da B3

Levantado em 30/12/2026, sobre `origin/main` da API (`17b978c`) e do app (`de9c309f`). Este arquivo é a base das três mudanças `brapi-fonte-principal`, `brapi-fundamentos` e `brapi-acompanhamento`. A referência dos endpoints está em `referencia-brapi.md`, nesta pasta; a fonte exata de enums e schemas é `https://brapi.dev/openapi.json`.

## 1. O plano contratado

Lido no painel da conta em 30/12/2026.

| Item | Pro |
|---|---|
| Requisições por mês | 500.000 (renova no dia 30) |
| Ativos por requisição | 20 |
| Requisições simultâneas por conta | 16 |
| Atualização do dado | a cada 5 minutos, com pelo menos 15 minutos de atraso |
| Histórico diário | mais de 10 anos, com preço bruto e ajustado |
| Intraday (1m a 90m) | últimos 7 dias |
| Fundamentos | anuais e trimestrais |
| Só no Pro | FIIs (relatórios, imóveis, carteira), fundos e composição, Tesouro, debêntures, notícias, opções, futuros, administradores, acionistas |
| Arquivos completos (CSV) | o painel lista no Pro; a documentação diz só no Pro anual. Não usados neste plano |

Não existe tempo real, WebSocket nem ações listadas nos EUA (só BDRs). Não há API documentada para criar alertas: os alertas do painel (100 por conta) são da conta, não de cada titular.

## 2. O que a API usa hoje

A BRAPI é reserva, racionada como plano gratuito: 30 requisições por dia com a chave, 5 delas para cotação, perfil e índice; um ticker por requisição; cotação uma vez por dia e perfil a cada 7 dias (`MarketProxyService.Brapi.cs`). Velas de ações e FIIs vêm só do Yahoo. A lista (`/api/quote/list`) é chamada sem a chave.

| Dado | Fonte principal hoje | Reservas |
|---|---|---|
| Cotação B3 | Yahoo chart | BRAPI (1/dia), último valor guardado |
| Velas B3 | Yahoo chart | BRAPI só para IFIX |
| Fechamento mensal | B3 COTAHIST | Yahoo |
| Fechamento diário de ação | Yahoo (ajustado por desdobramento) | nenhuma |
| Proventos e JCP | B3 (listados) | BRAPI, Yahoo, CVM (FII) |
| Desdobramento e bonificação | Yahoo | rótulos da BRAPI só para desfazer ajuste |
| Catálogo, busca, setor | BRAPI lista (sem chave) | Yahoo search, presets |
| Perfil | BRAPI (semanal) + Yahoo 5 anos | indicadores oficiais e raspagem |
| Indicadores | cálculo CVM+B3 | Fundamentus, Investidor10, Status Invest (raspagem) |
| Demonstrações | nenhuma: `/financials/{ticker}` devolve 404 | |
| Vacância de FII | manual para um fundo (`appsettings.json`) | raspagem |
| IFIX mensal | maisretorno (raspagem) | BRAPI |
| Tesouro | Tesouro Transparente | tabela fixa no código (`reference`) |
| Curva de juros | nenhuma: `YieldCurves` vazia | |
| Agenda de resultados | Yahoo `calendarEvents` | |
| Notícias | Google News RSS + Yahoo | |
| Logos | icons.brapi.dev, coincap, FMP, favicon | |
| Macro, Focus, PTAX | BCB | |
| EUA, cripto, índices de fora, dólar ao vivo | Yahoo, SEC, Mercado Bitcoin | |

## 3. O que a BRAPI Pro substitui

| Dado | Endpoint BRAPI | Depois | Mudança |
|---|---|---|---|
| Cotação B3 | `/api/v2/stocks/quote` (20 por chamada) | BRAPI, depois Yahoo, depois guardado | fonte-principal 1A |
| Velas B3 diárias e intraday | `/api/v2/stocks/historical` com `includeRaw=true` | BRAPI, depois Yahoo | fonte-principal 1A |
| Índices B3 (`^BVSP`, IFIX, IDIV, SMLL) | idem | BRAPI, depois Yahoo e maisretorno | fonte-principal 1A e 2 |
| Fechamento diário e mensal | idem, `rawClose` e `adjustedClose` | BRAPI, com COTAHIST como conferência | fonte-principal 2 |
| Proventos de ações, units e BDRs | `/api/v2/stocks/dividends` com `includeRaw=true` | BRAPI, depois B3, Yahoo, CVM | fonte-principal 1B |
| Rendimentos de FII | `/api/v2/fii/dividends` | BRAPI, depois B3, CVM | fonte-principal 1B |
| Proventos de ETF, FI-Infra, Fiagro | `/api/v2/funds/dividends` | BRAPI, depois B3 | fonte-principal 1B |
| Desdobramento, grupamento, bonificação | `stockDividends` | BRAPI, depois Yahoo | fonte-principal 1B |
| Catálogo, classe, setor, ISIN, logo | `/api/v2/tickers` (sem cota) | BRAPI | fonte-principal 1C |
| Troca de código | `/api/v2/tickers/renames` (sem cota) | BRAPI confere `TickerSuccessions` | fonte-principal 1C |
| Perfil | `/stocks/profile`, `/statistics`, `/financial-data` | BRAPI, depois cálculo próprio | fonte-principal 1C |
| Feriados e pregão | `/api/v2/market/calendar`, `/status` (sem cota) | BRAPI | fonte-principal 2 |
| Tesouro (reserva) | `/api/v2/treasury/indicators` | Tesouro Transparente, depois BRAPI; sai a tabela fixa | fonte-principal 2 |
| Indicadores | `/stocks/screener` em lote, `/statistics`, `/financial-data` | BRAPI, cálculo próprio confere; raspagem desligada | fundamentos |
| Demonstrações | `/income-statement`, `/balance-sheet`, `/cash-flow` | BRAPI (reativa a rota 404) | fundamentos |
| FII: vacância, imóveis, carteira | `/api/v2/fii/*` | BRAPI | fundamentos |
| Buscador | `/stocks/screener`, `/funds/screener` | BRAPI | fundamentos |
| Composição de ETF e fundo | `/funds/holdings` | BRAPI | fundamentos |
| Notícias | `/api/v2/news` | BRAPI, depois Google e Yahoo | acompanhamento |
| Agenda de resultados | `/stocks/earnings-calendar` | BRAPI, depois Yahoo | acompanhamento |
| Administradores e acionistas | `/insider-transactions`, `/shareholders` | BRAPI (novo) | acompanhamento |
| Opções | `/api/v2/options/*` | BRAPI (novo) | acompanhamento |
| Curva DI | `/futures/term-structure?asset=DI1` | BRAPI (preenche `YieldCurves`) | acompanhamento |

## 4. O que não muda de fonte

- **EUA, cripto, índices de fora, ouro, petróleo, dólar ao vivo**: Yahoo, SEC e Mercado Bitcoin. A BRAPI não cobre ações dos EUA, e a cripto dela não traz valor de mercado.
- **PTAX, Selic, CDI, IPCA, Focus**: BCB. É a fonte oficial e gratuita; a moeda e a macro da BRAPI são as mesmas séries com um dia de atraso.
- **Fluxo de investidores**: B3 BDI. A BRAPI não tem.
- **Tesouro**: Tesouro Transparente continua na frente; a BRAPI entra no lugar da tabela fixa.
- **Histórico de proventos já conciliado**: fica como está (decisão do titular em 30/12/2026).
- **IA**: Gemini. O assistente da BRAPI não entra.

## 5. Decisões do titular (30/12/2026)

1. Proventos: BRAPI na frente para eventos novos e ativos sem conciliação; janela conciliada não muda sozinha; divergência vira pendência.
2. Raspagem: rodar em paralelo por duas semanas, gerar relatório de divergência, desligar.
3. Intraday da B3: BRAPI em tudo, Yahoo de reserva.
4. Alertas: avaliados no servidor, com push e caixa de avisos.
5. Leituras novas aprovadas: resultados trimestrais e de 10 anos, Raio-X de FII, buscador no servidor, exposição real, notícias por ativo, alertas, agenda de resultados e administradores, opções e curva DI.

## 6. Orçamento de requisições

Estimativa, a conferir com `GET /api/v2/user/usage` depois de cada onda. Base: 300 tickers distintos em uso, 22 pregões no mês.

| Uso | Conta | Por mês |
|---|---|---|
| Cotações | 15 lotes a cada 2 min, 8 h de pregão | 80.000 |
| Velas e fechamentos | 1.000 por dia | 30.000 |
| Proventos | 15 lotes, 3 rotas, 1 vez por dia | 1.500 |
| Indicadores em lote (screener) | 12 páginas, 4 vezes por dia | 1.500 |
| Perfil e demonstrações sob demanda | 7 chamadas por ativo aberto, guardadas 24 h | 10.000 |
| FII (indicadores, imóveis, carteira) | sob demanda, guardado 24 h | 5.000 |
| Composição de fundos | 1 por fundo por mês | 500 |
| Notícias | 15 lotes a cada 30 min | 22.000 |
| Agenda, administradores, acionistas | diário e sob demanda | 3.000 |
| Opções e futuros | sob demanda, guardado até 21h do dia seguinte | 5.000 |
| **Total** | | **cerca de 160.000 de 500.000** |

Tetos no código: 12.000 por dia para tudo, 6.000 por dia para cotação. Abaixo de 10% da cota do mês, param notícias, opções e detalhe de FII; abaixo de 3%, só cotação e proventos.

## 7. Riscos e pontos a provar na sondagem (Onda 0)

| # | Ponto | Por que importa |
|---|---|---|
| S1 | Uma requisição com 20 tickers conta 1 ou 20 na cota | Muda o orçamento inteiro |
| S2 | `rate` de JCP é bruto ou líquido | O livro conta JCP bruto e calcula o imposto |
| S3 | `/stocks/quote` e `/stocks/historical` servem FII, ETF, BDR e unit | Roteamento de 1A |
| S4 | Fracionário (`PETR4F`) é aceito | Hoje é ignorado no catálogo |
| S5 | `rawRate` de um provento anterior a uma bonificação é igual ao valor que a regra atual reconstitui | O identificador do evento não pode mudar |
| S6 | Unidade de `selic` e `cdi` em `/macro` | Só se a BRAPI virar reserva de macro |
| S7 | Profundidade do histórico do Tesouro | Reserva de preço diário |
| S8 | Formato de `GET /api/v2/user/usage` e dos cabeçalhos `RateLimit-*` | Teto por cota restante |
| S9 | Host e formato de `logoUrl` | Lista de hosts permitidos do proxy de logos |
| S10 | Início real dos fundamentos (2009, 2010 ou 2011) e bloqueios de `cash-flow` e `financial-data` | Aba Resultados |
| S11 | Caminhos das opções sobre futuros | Só se entrarem depois |
| S12 | Datas de rendimento de FII preenchidas pelo relatório mensal (`remarks`) | Regra de data aproximada em 1B |

Outros riscos:

- **Frescor.** A cotação da BRAPI muda a cada 5 minutos. A regra "cotação com mais de 30 minutos não reprecifica" continua valendo e passa a ser satisfeita.
- **Notícias geradas por IA.** Títulos e resumos da BRAPI são escritos por IA a partir de fontes citadas, e a documentação não traz termos de redistribuição. O app mostra resumo, fontes e link; não mostra o artigo inteiro.
- **Composição de índice é aproximada**: vem da carteira do maior ETF, com meses de atraso. Sempre mostrar a data de referência.
- **Dado de FII trimestral chega com meses de atraso.** Sempre mostrar a data de referência.
- **Chave.** `BRAPI_TOKEN` já falhou uma vez por caractere inválido. A Onda 0 confere a chave em produção por `GET /api/v1/admin/system/status`, sem imprimir o valor.

## 8. Ordem de execução entre as três mudanças

Cada onda é um PR. Ondas na mesma etapa rodam em paralelo, uma sessão por onda. Arquivos compartilhados têm dono na coluna "Dono".

| Etapa | Onda | Repo | Dono de arquivo compartilhado |
|---|---|---|---|
| 1 | fonte-principal 0 (fundação) | API | tudo |
| 2 | fonte-principal 1A (cotações e velas) | API | `MarketProxyService.cs` (cotação e vela) |
| 2 | fonte-principal 1B (proventos e eventos) | API | `MarketProxyService.Dividends.cs`, canonicalizador |
| 2 | fonte-principal 1C (catálogo, perfil, logos) | API | `MarketProxyService.Catalog.cs`, `CatalogWindow.cs`, `NewsAndLogoService.cs` (logos) |
| 2 | fundamentos 0 (contrato e rotas vazias) | API e app | `access.csv`, `contracts.runtime.json`, `openapi.yaml`, `ServiceCollectionExtensions.cs` |
| 3 | acompanhamento 0 (contrato e rotas vazias) | API e app | os mesmos, depois de fundamentos 0 |
| 4 | fonte-principal 2 (fechamentos, índices, Tesouro, calendário) | API | `TwrMarketRefresh.cs`, `BenchmarkHistory.cs`, `OfficialMarketCollector.cs` |
| 4 | fundamentos 1 a 5 | API, depois app | um arquivo novo por onda; ver cada `design.md` |
| 4 | acompanhamento 1 a 4 | API, depois app | idem |
| 5 | fonte-principal 3 (limpeza) | API e app | tudo que restou do plano gratuito |
| 5 | fundamentos 6 (desligar raspagem) | API | depois de 14 dias de relatório |

Dependência externa: a Onda 1B só começa depois de `pendencias-da-carteira` Onda 2 publicada, porque as duas mexem no canonicalizador e na comparação de proventos. As demais ondas não dependem dela.
