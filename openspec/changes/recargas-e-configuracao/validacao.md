# Validação: Recargas e configuração pela plataforma (API)

## Reserva de CDI e IPCA (tarefa 1E.3)

Leitura de código em 31/12/2026, sobre `afac825`. Só caminhos e condições: nada foi medido em produção e nenhum valor de carteira aparece aqui.

A reserva é uma taxa anual fixa: 12,15% de CDI e 4,50% de IPCA. O cálculo diário usa primeiro as séries do Banco Central (SGS 12 para o CDI, SGS 433 para o IPCA). A taxa anual só entra nos dias que a série não cobre. Ela vem da taxa atual do macro e, quando o macro não a tem, da reserva.

### Onde a reserva entra

| # | Caminho | Condição | Origem depois da 1E |
|---|---|---|---|
| 1 | `TreasuryPriceService.GetReferenceRatesAsync`, usado por `ConsolidationContextHelper.BuildAsync` em recálculo, lançamento novo, importações e avaliação manual | Fonte fora do ar: o macro falha, ou responde sem CDI ou sem IPCA de 12 meses (nulo ou zero). Cada taxa cai sozinha | Configuração |
| 2 | `GetPortfolioUseCase`, leitura da carteira | Carteira com lançamentos e sem resumo gravado. O cálculo é feito sem dado de mercado: o saldo do papel que segue CDI ou IPCA fica retido, e a reserva vale, no período inteiro, para a rentabilidade da classe Renda Fixa | Configuração |
| 3 | `WealthHistoryBackfill`, recuperação do histórico mensal | Relatório antigo sem saldo de fechamento. O contexto leva a série do CDI e não leva a do IPCA: a reserva de IPCA vale para todo papel IPCA+. A de CDI vale para RDB nos dias sem publicação | Configuração |
| 4 | `TaxContracts.Payments`, imposto de papel com juros periódicos ou amortização | Papel sem pagamento gravado na posição, em geral já encerrado. Sem série: a reserva vale para o período inteiro. Só reparte o pagamento entre os aportes | Constante do código |
| 5 | `ManagementInstruments.DailyCurve`, cota mensal de papel com uma curva só | Dias depois da última publicação do CDI, ou série vazia. Não usa a taxa do contexto, mesmo quando existe. Papel IPCA+ não passa aqui | Constante do código |
| 6 | `ConsolidationContextHelper.BuildAsync` sem provedor | Só em teste. O serviço sempre registra o provedor | Constante do código |

### Como o motor usa a taxa que recebe

Vale para a taxa atual e para a reserva, em `FixedIncomeYieldEngine.ComputeCompoundFactor` e `DailyTwr`:

- série do CDI vazia: período inteiro;
- dias anteriores ao primeiro dia da série (2018);
- dias úteis depois da última publicação, em geral hoje e o dia anterior;
- papel IPCA+ em mês sem IPCA publicado;
- RDB em `DailyTwr`: até 7 dias depois da última publicação do CDI.

**O que é publicado.** O motor calcula com a reserva, mas `AssetPricing.Evaluate` decide se o saldo da posição sai:

- papel que segue o CDI com dia útil sem taxa, ou papel IPCA+ com algum mês sem IPCA: o saldo é retido, com o motivo `missing_rate`;
- série do CDI presente: os dias depois da última publicação são aceitos até 7 dias, como estimativa;
- a rentabilidade da classe Renda Fixa (`ComputeFixedIncomeClassTwrPct`) não passa por essa conferência e é publicada com a reserva mesmo quando o saldo está retido.

**Ativo sem referência gravada.** Papel de renda fixa sem curva gravada, sem curva no contrato e sem taxa no nome é calculado a 100% do CDI. Nele a reserva entra nas mesmas condições acima. Prefixado não usa CDI nem IPCA.

### Onde a reserva não chega

- `OfficialMarketCollector`, saldo estimado de renda fixa: só calcula com a série cobrindo do primeiro lançamento à última publicação, e para nela.
- `ObservedReturns`, saldo do mês pela curva: exige CDI em cada dia útil. O IPCA do contexto entra só no mês ainda não publicado.
- Conferência de quantidade antes de uma venda (`AddTransactionUseCase`): calcula, mas só lê a quantidade.
- `FixedIncomeYieldEngine.ComputeAccruedBalance` e `ComputeCumulativeCdiPctByMonth`: sem chamador no serviço.

### Por que os casos 4 e 5 ficam na constante

- Caso 4: trocar a reserva na tela mudaria a repartição do imposto de anos já declarados.
- Caso 5: o contexto não separa taxa atual de reserva. Passar a do contexto mudaria a série mensal também quando a fonte responde.

Enquanto ninguém mudar as duas chaves, nenhum cálculo muda: os padrões são os mesmos valores, agora declarados uma vez só.
