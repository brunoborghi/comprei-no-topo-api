# Proposal: Pendências da carteira (API)

A tela Pendências está na mudança de mesmo nome em `comprei-no-topo-app`.

## Why

A tela Pendências da carteira de produção foi refeita à mão, em 28/12/2026, com a mesma regra do app (`PortfolioIssues`) sobre a resposta de `GET /api/v1/portfolio`, de `GET /api/v1/portfolio/income-evidence` e de `GET /api/market/events`. Ela mostra um item a conferir e seis grupos automáticos que somam mais de duzentas linhas. Quase todas são rótulo ou excesso de auditoria. Os erros de cálculo encontrados na mesma leitura não aparecem na tela.

"Confirmado" significa observado em produção e lido no código da API em `main`. "A confirmar" depende do diagnóstico da Onda 1.

### Problemas reais de cálculo

| # | Sintoma | Causa | Estado |
|---|---|---|---|
| P1 | Provento pago em duas parcelas de mesmo valor e mesma data ex aparece uma vez só | O identificador do evento do brapi (`{ticker}_{tipo}_{dataEx}_{valor}`) não leva a data de pagamento; as duas parcelas ficam com o mesmo identificador. O feed devolve as duas. | Confirmado. O descarte ocorre em `CorporateDividendCanonicalizer`, que agrupa por identificador e parcela (ver `diagnostico.md`) |
| P2 | Provento de uma ação com bonificação posterior sai menor que o recebido, na proporção da bonificação | O brapi divide os valores antigos por todo evento de quantidade posterior. A API desfaz isso desde `fix/proventos-valor-nominal`, mas só em coleta nova: o histórico salvo antes é servido como está. | Sintoma confirmado; causa provável, falta a resposta do brapi |
| P3 | Seis ações da B3 só têm eventos do Yahoo, sem data de pagamento | A conta do brapi está no plano gratuito (1.000 requisições em 30 dias) e a cota está esgotada. A falha do brapi não fica registrada, e o resultado é salvo como completo. | Confirmado |
| P4 | Nenhum dividendo em dólar fica como pago no livro | O Yahoo só publica a data ex e o livro não tem outra fonte de data de pagamento. O catálogo de evidências da própria API já traz a data de pagamento da maioria desses eventos e não é usado no livro. | Confirmado |
| P5 | Título do Tesouro e cripto sem preço diário depois do corte do arquivo de preços | A extensão diária (`TwrMarketRefresh`) só cobre ações, FIIs, ETFs, BDRs e ações dos EUA. O CSV do Tesouro Transparente é baixado, mas só o último preço do mês é guardado. | Confirmado por leitura |
| P6 | A tela só enxerga proventos recentes | `incomeBook.rights` sai cortado em 500 itens; o que é mais antigo não vira pendência nem é conferido. | Confirmado |

### Excesso de auditoria

| # | Sintoma | Causa | Estado |
|---|---|---|---|
| A1 | Todo mês da carteira tem "preço carregado" | `carried_price` conta sábado, domingo e feriado, por ativo e por dia de calendário. | Confirmado |
| A2 | "CDI não publicado", "cotações em atualização" e "último preço disponível" aparecem todo dia | O dia corrente nunca tem CDI nem fechamento; a regra não dá prazo de publicação. | Confirmado |
| A3 | Diferença de proventos em quase todos os meses | A comparação com o arquivo importado exige a mesma data e diferença de até R$ 0,01. Um dia de diferença vira um item "só no arquivo" e outro "só na carteira". | Confirmado |
| A4 | Ativo em dólar marcado como estimado para sempre | Uma compra convertida pela PTAX rotula todos os meses seguintes. | Lido no código |

### Erros conceituais do produto

| # | Sintoma | Causa | Estado |
|---|---|---|---|
| E1 | "Proventos sem data de pagamento" lista eventos de dois anos atrás com o texto "a fonte ainda não confirmou" | A fonte nunca vai confirmar: ela não publica essa data. Quase todos já foram recebidos, segundo o arquivo importado. | Confirmado |
| E2 | Nenhum mês pode ser verificado | O retorno diário nasce `estimated` e `known_payments_only` é fixo em todo mês. | Confirmado |
| E3 | `income_coverage` bloqueia a série estrita de quase todo ativo | Exige data de registro em todo evento do histórico, inclusive antes da posição; só a B3 oficial preenche. O brapi já devolve `lastDatePrior`, que é lido e não é guardado como data de registro. Um ticker do arquivo de proventos liga o bloqueio para a carteira inteira. | Lido no código |
| E4 | Rótulos que dizem o contrário | `income_proof` marca prova encontrada; `tax` marca provento com imposto de 0%; `bank_statement` marca saldo vindo do extrato; `closed_position` marca posição zerada. Todos rebaixam para estimado. | Lido no código |
| E5 | `lastPtaxDate` parece atrasado um mês | O campo guarda a PTAX da última compra em dólar, não o fim da série. | Lido no código |

## What Changes

Duas ondas. A primeira corrige dinheiro e rentabilidade; a segunda faz a tela dizer só o que é pendência.

- **Onda 1, proventos e preços que faltam (API):** diagnóstico curto dos itens "a confirmar"; parcelas de mesmo valor preservadas; histórico salvo reposto pelo valor da época; brapi consultado no máximo uma vez por ativo por dia, com a falha registrada; data de registro do brapi guardada; data de pagamento dos eventos em dólar vinda do catálogo de evidências; lista de direitos não resolvidos sem corte; preço diário de Tesouro e cripto.
- **Onda 2, pendências honestas:** dia sem pregão e dia corrente deixam de contar; comparação de proventos com tolerância de data e de valor; rótulos que não são estimativa saem de `estimates`; mês sem estimativa vira `verified`; `income_coverage` por ticker e só no período com posição.

## Impact

- **API:** `MarketProxyService.Dividends.cs`, `MarketProxyService.CorporateEvents.cs`, `PortfolioProfitabilityEngine.Income.cs`, `CorporateDividendCanonicalizer.cs`, `DailyTwr.cs`, `TwrPayments.cs`, `TwrMarketRefresh.cs`, `TreasuryPriceService.cs`, `ObservedReturns.cs`, `ManagementIncome.cs`, `ManagementBalances.cs`, `ReconcilePortfolioUseCase.cs`.
- **Contrato:** `incomeBook.unresolved` e `incomeBook.rightsTotal` (novos); novos códigos de estimativa `payment_date_evidence` e `reference_payment_date`; `dailyTwr.months[].quality` passa a aceitar `verified`; `dailyTwr.lastPtaxDate` passa a ser o fim da série; `income_proof`, `bank_statement` e `closed_position` saem de `estimates`.
- **Fora de escopo:** nova fonte paga; lançar no livro o valor do arquivo importado (só a data é usada); mudar o método do retorno; o resgate de RDB maior que o saldo, que depende do extrato do titular.
