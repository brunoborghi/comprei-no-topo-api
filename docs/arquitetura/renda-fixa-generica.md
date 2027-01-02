# Renda fixa por contrato, não por produto

Desenho, com as fases 0, 1 e 2, a série mensal, a fase 3 e metade da fase 4 implementadas (seções 11 a 15). A seção 16 registra o que completou as fases 3 e 4: importações, imposto dos pagamentos, relatório fiscal, aviso de liquidez e nomes neutros. O restante não está implementado. Baseado na leitura estática da API em 28/12/2026 (worktree `previdencia-por-cotas`, sobre a main `2f02be3`). O cliente Flutter não foi lido.

## 1. Problema

O cadastro aceita qualquer renda fixa: categoria e instituição são texto livre, e a curva pode ser prefixada, % do CDI, CDI+ ou IPCA+. A restrição está depois do cadastro. Quatro comportamentos são escolhidos pelo **nome do ticker** em vez das características do papel:

| Comportamento | Regra atual | Onde |
|---|---|---|
| Render pela curva no TWR diário | Só ticker `RDB` ou `RDB-*`, e só `pct_cdi` (senão `rdb_curve`) | `DailyTwr.cs:159-167`, `ManagementScope.Deferred` |
| Ficar fora dos meses gerenciais | Mesmo teste de ticker; escopo publicado `portfolio_ex_rdb` | `ManagementScope.cs:25-30`, `ManagementComparison.cs:36` |
| IOF | Ticker começa com `RDB` ou `CDB` | `FixedIncomeYieldEngine.cs:312-314` |
| Isenção de IR | Expressão sobre ticker e nome (LCI, LCA, CRI, CRA, LIG, debênture incentivada) | `FixedIncomeYieldEngine.cs:47-52` |

Consequência prática: um CDB a 110% do CDI é avaliado certo no saldo (o motor de curva é genérico), mas no TWR diário cai no caminho de quantidade e preço, fica a custo (`ledger_cost`) e, sem quantidade, bloqueia o mês e os seguintes para a carteira inteira (`missing_units`).

Outras lacunas, independentes do nome:

1. **A curva do produto não chega à posição.** `AddTransactionUseCase` só confere id, titular e código do produto. A consolidação usa a curva do lançamento, da posição anterior ou extraída das notas (`PortfolioConsolidationEngine.cs:217-229`). Produto com curva e lançamento sem curva resulta em `missing_curve`.
2. **O TWR da classe trata toda taxa como % do CDI** (`PortfolioProfitabilityEngine.AssetClasses.cs:81-85`): faz a média ponderada de `RateValue` e aplica como `pct_cdi`. Um IPCA+6 entra como 6% do CDI.
3. **`TaxRegime` é gravado e devolvido, mas nenhum cálculo o lê.**
4. **Vencimento não é do contrato.** Só entra depois, por `PUT /assets/{ticker}/valuation?maturity=`. Liquidez não existe. Juros periódicos e amortização não reduzem o saldo rendido.
5. **CRI e CRA sem classe explícita caem em "Ações BR"** (`PortfolioConstants.cs:62-64`).
6. **Marcas de extrato bancário** exigem prefixo `RDB-NU-` e a fonte é fixada como "Nubank" (`TwrPrivateRelease.cs:37`, `OfficialMarketCollector.cs:274`).
7. Indexadores ausentes: Selic e IGP-M. `ipca_plus` fica fora do histórico mensal de curva e da curva diária gerencial (apontado pelo levantamento em `ObservedReturns.cs:336` e `ManagementInstruments.cs:211`; não conferi essas duas linhas).

## 2. Princípio

O cálculo pergunta **como o papel se comporta**, nunca como se chama. O nome (RDB, CDB, LCI, debênture) vira rótulo de exibição. Cada decisão passa a ler um atributo do contrato:

| Pergunta | Atributo |
|---|---|
| Como rende? | Indexador, forma e taxa |
| Tem preço de mercado ou só curva? | Marcação |
| Paga IR? Paga IOF? | Tributação |
| Quando vence? Posso resgatar antes? | Vencimento e liquidez |
| Paga juros ou amortiza no caminho? | Fluxo |

## 3. O contrato

`CustomProduct` já é o lugar do contrato. A proposta é completá-lo com campos **opcionais**, de modo que todo produto gravado hoje continue válido e com o mesmo resultado.

| Campo | Valores | Padrão quando ausente | Situação |
|---|---|---|---|
| `category` | texto livre | — | existe; passa a ser só rótulo |
| `institution` | texto livre | — | existe |
| `curveType` | `prefixado`, `pct_cdi`, `cdi_plus`, `ipca_plus`; depois `pct_selic`, `selic_plus`, `igpm_plus` | — | existe; lista cresce na fase 5 |
| `rateValue` | número | — | existe |
| `taxRegime` | `regressivo`, `isento` | inferido pelo nome, como hoje | existe como texto livre; passa a ser lido |
| `iof` | `true`, `false` | sem IOF se o contrato diz `isento`; senão a regra atual pelo ticker (`RDB`, `CDB`) | novo, implementado |
| `maturity` | data | sem vencimento | novo no produto (hoje só na avaliação) |
| `liquidity` | `diaria`, `vencimento`, ou data de carência | `diaria` | novo, informativo |
| `payments` | `bullet`, `juros_periodicos`, `amortizacao` | `bullet` | novo |
| `marking` | `curva`, `mercado` | `curva` | novo |

Notas:

- **`taxRegime` com valor fora da lista**: hoje é texto livre de até 32 caracteres, então podem existir valores gravados que não são nenhum dos dois. Esses continuam aceitos na leitura e tratados como ausentes (inferência pelo nome). A validação nova vale só para gravações novas. Antes de fechar, contar quantos produtos têm valor fora da lista.
- **`iof` e isenção são regra fiscal.** O padrão proposto reproduz o comportamento atual para RDB e CDB e estende a qualquer papel `regressivo`. Não verifiquei a regra de IOF para cada tipo de papel (debêntures, CRI, CRA); isso precisa de conferência antes de virar padrão, e por isso o campo é explícito e editável.
- **`marking: mercado`** é para papel com preço observável (debênture negociada, por exemplo). Fica fora do escopo de implementação inicial: o campo existe para não fechar a porta, e o padrão `curva` mantém o comportamento atual.

O lançamento continua podendo levar `yieldCurve`. A diferença está em quem manda.

### De onde vem a curva da posição

Ordem de precedência, da mais forte para a mais fraca:

1. Ajuste de avaliação feito pelo titular (`Pricing.Version > 0`), como hoje.
2. Curva do lançamento, como hoje.
3. **Curva do produto** (`CustomProductId`), nova.
4. Curva extraída das notas, como hoje.

O produto entra abaixo do lançamento para não mudar nenhuma posição existente: onde hoje há curva, ela continua valendo. Ele só preenche o caso que hoje resulta em `missing_curve`. `contract_conflict` continua valendo quando lançamento e produto divergem; hoje ele já acusa dois produtos ou duas curvas no mesmo ticker.

Isso exige que a consolidação receba os produtos do titular. `PortfolioSnapshot.CustomProducts` já existe e já é lido; falta passá-lo ao motor.

## 4. Seleção por comportamento

`ManagementScope.Deferred(key)` é substituído por uma pergunta sobre a posição, não sobre o texto do ticker:

```
RendePorCurva(posição) =
    classe é "Renda Fixa"
    e tem contrato válido (curva resolvida pela ordem acima)
    e marking é "curva"
```

Regra de transição: uma posição que hoje passa no teste de ticker (`RDB`, `RDB-*`) continua passando, mesmo sem contrato resolvido, e continua acusando `rdb_curve` se a curva faltar. Assim nenhuma posição existente muda de caminho.

### TWR diário

O trecho de `DailyTwr.cs:159-235` passa a:

- escolher o caminho por `RendePorCurva`;
- aceitar as quatro curvas, usando o mesmo fator diário que `FixedIncomeYieldEngine` já calcula (`ComputeCompoundFactor`, linhas 476-493), em vez de `RdbDaily.Close` só para % do CDI;
- não exigir quantidade nesses lançamentos (hoje `missing_units` vale para toda renda fixa que não é RDB).

`RdbDaily` é uma fórmula genérica de % do CDI com nome de produto. Vira o caso `pct_cdi` da função geral. O resultado para as posições atuais tem de ser idêntico: ver paridade, seção 7.

Para `ipca_plus` o IPCA é mensal e o fator diário é pro rata (`ResolveDailyIpcaFactor`). O mês corrente não tem IPCA publicado; a regra de estimativa precisa de um sinal próprio (`estimated_ipca`), no molde de `estimated_cdi`.

### Meses gerenciais

Investigado no histórico (28/12/2026). **Nenhum commit, nota de release ou comentário declara o motivo.** O que o histórico mostra:

- A exclusão nasceu em `ffaaa69` (PR 24, 24/12/2026), junto com a própria série gerencial mensal. A mensagem diz só "sem RDBs"; a nota em `docs/historico/release-24.md` manda rotular a série como "Integral estimada sem RDB" e traduzir `rdb_deferred` como "RDB adiado".
- No mesmo dia entrou `7956ea6` (PR 26), "prioriza TWR diário com RDB": o RDB passa a render pelo CDI no TWR diário, com saldos de referência privada, e o escopo dessa série é `portfolio_including_rdb`.
- A série mensal se apoia em fechamento de mercado. Quando não há fechamento, `ManagementBalances.cs:85` carrega renda fixa e previdência **a custo** (`ledger_cost`).

Leitura (inferência, não fato registrado): "adiado" significa o que diz. O RDB não foi excluído por ser RDB nem pela origem dos dados; ele foi deixado para depois porque a série mensal não tinha como avaliá-lo, e foi atendido no mesmo dia pelo TWR diário. O teste de ticker era o jeito disponível de reconhecer "renda fixa de curva" naquela carteira.

Correção (28/12/2026, ao implementar): a afirmação original desta seção, de que o CDB "entra a custo", era ampla demais. A série mensal por ativo (`ObservedReturns.cs`, trecho `contract_curve`) já avaliava pela curva toda renda fixa com uma única curva válida que não fosse IPCA+. O custo só entrava quando não havia saldo de curva: sem contrato, IPCA+, saldo digitado, ou curvas divergentes. O que foi feito está na seção 13.

## 5. Tributação, vencimento e fluxo

- **IR**: `ResolveRegressiveIrRatePct` recebe a isenção do contrato; a expressão sobre o nome vira só o padrão quando `taxRegime` está ausente.
- **IOF**: `applyIof` lê `iof` do contrato; a regra de prefixo vira o padrão.
- **Vencimento**: `maturity` do produto alimenta `Pricing.Maturity` quando a avaliação não o define. No vencimento o saldo continua retido como `matured`, como hoje. Criar o resgate automaticamente não entra: é um lançamento financeiro que só o titular confirma.
- **Liquidez**: informativa. Uma venda antes da data registra um aviso, não uma recusa: o extrato do banco é quem manda.
- **Juros e amortização**: dois tipos de lançamento ligados ao produto. `Rendimento` (já existe como provento) passa a reduzir o saldo rendido do lote quando o contrato é `juros_periodicos`; `Amortização` é novo e reduz o principal. Sem isso, papel com cupom fica superavaliado. Isso é inferência da leitura do motor (`FixedIncomeYieldEngine.cs:244-274` só trata compra, aporte, venda e retirada); não testei.

## 6. Correções pequenas e independentes

Podem entrar antes de qualquer fase, cada uma com seu teste:

1. `cri` e `cra` normalizam para "Renda Fixa".
2. TWR da classe: somar o rendimento por posição, cada uma com sua curva, em vez da média de `RateValue` como % do CDI. **Muda números publicados** para quem tem curvas diferentes de % do CDI na classe; para carteira só com % do CDI o resultado deve ser igual, a menos de arredondamento.
3. `PrivateMetrics` (`OfficialMarketCollector.cs:327`) devolve `contract_required` para curvas que não são % do CDI.

## 7. Paridade e dados existentes

O que não pode mudar sem decisão explícita:

- **Posições atuais**: saldo, IR, IOF e TWR de toda posição existente têm de sair iguais antes e depois de cada fase. Teste de paridade sobre a captura existente, e uma comparação somente de leitura na sua carteira antes de qualquer publicação.
- **Manifesto privado**: `TwrPrivateRelease` valida prefixos (`RDB-NU-`, `RDB`, `RDB-*`) e resumos por instrumento. Generalizar as marcas de banco significa aceitar outros prefixos **além** dos atuais; os manifestos já emitidos continuam válidos sem regeneração. Os resumos não são recalculados.
- **Nomes publicados**: `portfolio_ex_rdb`, `portfolio_including_rdb`, `DeferredRdb`, `rdb_deferred`, `rdb_curve`, `rdb_gross_cdi`, `rdb_excess_redemption`, `InvestorRdbBalances`. Os que aparecem em respostas são contrato com o Flutter. Trocar o valor de um texto publicado quebra quem compara com ele. Ver decisão B.
- **Sem migração de dados**: todos os campos novos são opcionais com padrão igual ao comportamento atual. Nenhum documento precisa ser reescrito.

## 8. Fases

| Fase | Entrega | Muda contrato | Muda números existentes |
|---|---|---|---|
| 0 | Correções da seção 6 | Não | Item 2 pode mudar o TWR da classe |
| 1 | Curva do produto chega à posição; `taxRegime` e `iof` lidos, com padrão atual | Campo `iof` novo, opcional | Não |
| 2 | Seleção por comportamento no TWR diário, quatro curvas, sem exigir quantidade | Não | Só para renda fixa que hoje fica a custo ou bloqueia |
| 3 | `maturity`, `liquidity`, `payments` no produto; juros e amortização | Campos e um tipo de lançamento novos | Só para papéis com cupom |
| 4 | Nomes neutros no contrato publicado; marcas de banco de qualquer instituição | Sim, coordenado com o OpenSpec | Não |
| 5 | Selic e IGP-M | Valores novos de `curveType` | Não |

A fase 2 é a que resolve a queixa original: qualquer renda fixa de curva passa a ter TWR diário. As fases 0 e 1 são pequenas e a preparam. A fase 5 exige duas séries novas do BCB; frequência, páginas e documentos lidos precisam ser medidos conforme a regra de leituras novas.

Cada fase segue o molde usado na previdência: teste de aceitação primeiro, paridade, suítes com emulador, e nenhuma gravação nos seus dados sem pedido explícito.

## 9. Decisões que são suas

**A. Meses gerenciais.** Decidido e implementado (seção 13): renda fixa é avaliada pela curva ou fica fora, nunca a custo. Resta decidir se o RDB, hoje adiado pelo nome, deve entrar pela curva como os demais.

**B. Nomes publicados.** Três caminhos: (1) manter os nomes com `rdb` e só mudar o comportamento; (2) publicar nomes neutros ao lado dos atuais por um período; (3) trocar de uma vez, junto com o Flutter. Decidido e implementado o caminho (2), sem mudar a revisão dos retornos (seção 16). Falta decidir quando os nomes antigos saem, o que depende do Flutter.

**C. Padrão fiscal.** Quando `taxRegime` está ausente e o nome não diz nada, o padrão hoje é tributar pela tabela regressiva. Manter, ou exigir o campo em produto novo?

**D. Ordem.** Renda fixa antes ou depois da etapa 3 da previdência (migração dos seus lançamentos em reais para cotas).

## 10. O que este desenho não cobre

- O formulário do Flutter. Se ele só oferece RDB, é uma causa separada e não foi verificada.
- Importação de extrato bancário de renda fixa. Os identificadores `nubank-rdb:` são consumidos pela API, mas não são gerados em `src`; a origem deles não foi localizada. As rotas `/statements/*` criadas para a previdência poderiam receber um leitor de extrato de banco, mas o formato intermediário atual é de plano por cotas e não serve como está.
- Marcação a mercado de papéis negociados.
- Tesouro Direto, que tem classe e precificação próprias.

## 11. Estado das fases 0 e 1 (implementadas, não commitadas)

| Item | O que mudou | Onde |
|---|---|---|
| CRI, CRA, debênture | Normalizam para "Renda Fixa" | `PortfolioConstants.NormalizeAssetClass` |
| TWR da classe | Classe com alguma curva que não é % do CDI: cada posição rende pela própria curva e a cota da classe é encadeada em cada dia com movimento. Classe só com % do CDI: cálculo anterior, sem alteração | `PortfolioProfitabilityEngine.ComputeFixedIncomeClassTwrPct` |
| Curva do produto | Posição sem curva própria recebe a do produto, abaixo da curva do lançamento e acima da extraída das notas | `PortfolioConsolidationEngine.ConsolidatePositions` |
| Tributação | `taxRegime` `isento` ou `regressivo` passa a valer no IR; `iof` novo no produto | `FixedIncomeYieldEngine.ContractTax` |
| Transporte | Os produtos do titular seguem com o livro em todos os pontos de recálculo | `PlanQuoteBook.Attach`, `ConsolidationMarketContext.Products` |

Regras que protegem o que já existe:

- O contrato só vale para o ticker sob o qual foi cadastrado, do mesmo titular, e quando é o único com aquele id. Curva que o motor não aceita é ignorada.
- Contrato calado não muda nada: sem `iof` e com `taxRegime` ausente ou em palavras que o motor não conhece (por exemplo `IR`, que aparece nos testes existentes), o resultado é idêntico ao anterior. Há teste de paridade para isso.
- `iof` só é gravado no Firestore quando informado, e fica fora da assinatura da tentativa quando ausente. Um produto antigo e uma repetição de pedido antigo continuam iguais.
- Os contratos nunca criam um contexto de mercado. Na exclusão de lançamento e na leitura de reserva, que podem recalcular sem dados de mercado, nada muda; a posição mantém a curva que já tinha.

Diferenças em relação ao desenho original:

- **Validação de `taxRegime` não foi apertada.** O campo continua texto livre de até 32 caracteres. Restringir a dois valores poderia recusar o que o aplicativo publicado envia hoje, e isso não foi verificado no Flutter.
- **`contract_conflict` não ganhou caso novo.** Lançamento com curva diferente da do produto continua valendo a do lançamento, sem reter o valor.
- **Métricas privadas (`PrivateMetrics`) não foram alteradas.** Aceitar outras curvas ali exige publicar indicadores novos, o que é mudança de contrato e não conserto.

O que pode mudar números já publicados:

- TWR da classe "Renda Fixa" de quem tem posição com curva que não é % do CDI.
- IR de uma posição cujo produto declara `isento` ou `regressivo` em sentido contrário ao que o nome sugere.
- Posição hoje retida como `missing_curve` que tem produto com curva passa a ter valor.
- Lançamento com classe `cri` ou `cra` passa de "Ações BR" para "Renda Fixa" na próxima reconciliação.

Nada disso foi medido na sua carteira: não houve leitura de produção nesta etapa.

Contrato: `iof` (booleano opcional) em `CreateCustomProduct` e `CustomProduct`. Nenhuma rota nova. Regras do Firestore sem alteração: o acesso direto do cliente continua negado.

Testes: `FixedIncomeContractTests` (8, com cinco mutações conferidas) e `ProductContractTests` (emulador).

Fora das fases 0 e 1: a série mensal e o relatório fiscal (`TaxReport`), que não leem a curva do produto.

## 12. Estado da fase 2 (implementada, não commitada)

O TWR diário (`DailyTwr.Build`) passa a escolher a renda fixa de curva pelo contrato.

Uma posição entra no caminho de curva quando, no primeiro lançamento:

- a classe do lançamento é "Renda Fixa";
- há termos válidos: a curva do lançamento, ou a do produto cadastrado sob aquele ticker;
- o ticker não tem preço diário de mercado;
- o lançamento não é perna de conversão, e a posição ainda não é mantida em unidades.

Nesse caminho ela rende todo dia pela curva, em qualquer das quatro formas, sem exigir quantidade. O calendário é o do motor de avaliação: dias em que o CDI foi publicado e, depois da última publicação, dias úteis.

| Situação | Resultado |
|---|---|
| CDI ainda não publicado, até 7 dias | Usa o último publicado; sinais `missing_cdi` e `carried_cdi` |
| IPCA do mês ainda não publicado | Usa a taxa anual de referência; sinal `estimated_ipca` |
| Dois conjuntos de termos na mesma posição aberta | Bloqueio `curve_conflict` |
| Resgate maior que o saldo rendido | Saldo zerado; sinal `curve_excess_redemption` |
| Posição resgatada por inteiro e reaberta com outros termos | Aceita |

O que não mudou:

- **RDB pelo nome.** Ticker `RDB` ou `RDB-*` segue pelo trecho antigo, intocado: exige % do CDI em cada lançamento (`rdb_curve`), usa os saldos de referência privada e as marcas de banco, e mantém os sinais `rdb_gross_cdi` e `rdb_excess_redemption`. A curva do produto não vale para ele.
- **Papel com unidades e preço de mercado** continua marcado a mercado.
- **Outras classes** com curva (previdência, por exemplo) não entram.
- **Renda fixa sem termos** continua como antes: `missing_units` sem quantidade, custo com quantidade.

Paridade conferida por teste: o mesmo contrato a % do CDI, com aporte e resgate, dá retornos e saldos mensais idênticos com ticker de RDB e com qualquer outro nome. As quatro curvas fecham com o motor de avaliação na primeira casa decimal do retorno acumulado.

Limites conhecidos:

- Um aporte entra na base do dia e começa a render no dia seguinte, o que custa um dia de rendimento sobre o valor aportado. É a mesma convenção do RDB hoje; não foi alterada.
- Marcas de extrato bancário e saldos de referência privada continuam só para RDB (fase 4).
- A série mensal (`ManagementScope`, `ManagementBalances`) não foi alterada: renda fixa fora de RDB continua entrando nela a custo. Depende da decisão A.
- Sinais novos publicados nos meses do TWR diário: `contract_curve`, `curve_conflict`, `curve_excess_redemption`, `estimated_ipca`. São chaves de dicionário, não campos do esquema, então o contrato capturado não mudou; o Flutter precisa saber traduzi-los.

O que muda em números já publicados: o TWR diário de quem tem renda fixa de curva fora de RDB. Hoje essa posição fica a custo ou bloqueia o mês; passa a render pela curva. Não foi medido na sua carteira.

Testes: `DailyTwrContractTests` (8, com sete mutações conferidas).

## 13. Série mensal (implementada, não commitada)

Duas mudanças, ambas pequenas porque a curva mensal já existia:

1. **IPCA+ entra pela curva.** A exclusão explícita saiu de `ObservedReturns`. O IPCA do mês só é publicado no mês seguinte: enquanto falta, o contrato rende pela taxa anual de referência e o mês leva o sinal `estimated_ipca`. Um mês sem IPCA antes do último publicado, ou nenhum IPCA disponível, é dado ausente e não estimativa: o saldo não é calculado.
2. **Renda fixa sem saldo de curva deixa de entrar a custo.** Em `ManagementScope.Build`, a renda fixa que em algum mês só poderia ser carregada a custo fica fora da série inteira e é contada em `deferredRdb`, como o RDB. O instrumento sai por inteiro, e não mês a mês, porque tirar meses isolados transformaria a entrada e a saída do saldo em retorno.

O que não mudou:

- RDB continua adiado pelo nome.
- Previdência em reais continua entrando a custo. Só a renda fixa mudou.
- `ManagementBalances` e a visão por ativo (`ManagementInstruments`) não foram alterados: na visão individual, a posição sem curva continua aparecendo a custo, com o sinal `ledger_cost`.

Efeitos além da série gerencial:

- A série por ativo de `ObservedReturns` também alimenta o retorno observado da carteira. Uma posição IPCA+ que antes deixava o mês sem saldo passa a ter saldo, então meses antes indisponíveis podem passar a ter taxa.
- `deferredRdb` passa a contar renda fixa que não é RDB. O nome do campo fica para a fase 4.

O que muda em números já publicados: meses gerenciais de quem tem renda fixa sem contrato, com saldo digitado ou com curvas divergentes (a posição sai e a taxa deixa de ser diluída) e de quem tem IPCA+ (a posição passa a render). Não foi medido na sua carteira.

Testes: `ManagementCurveTests` (4, com cinco mutações conferidas).

## 14. Estado da fase 3 (implementada)

Entraram os três campos do contrato, o vencimento, os juros periódicos e a amortização.

| Campo | Valores aceitos | Efeito |
|---|---|---|
| `maturity` | data `yyyy-MM-dd` | A partir dessa data o saldo fica retido como `matured`, e a data é publicada em `pricing.maturity`. Uma data definida pelo titular na avaliação prevalece |
| `liquidity` | `diaria`, `vencimento` (exige `maturity`) ou uma data até o vencimento | Aviso na leitura da carteira enquanto o resgate não é possível (seção 16). Nada é bloqueado |
| `payments` | `bullet`, `juros_periodicos`, `amortizacao` | Com `juros_periodicos`, um lançamento `Rendimento` do papel sai do saldo rendido. Com `amortizacao`, também, e um lançamento `Amortização` devolve principal |

Como os juros são tratados, quando o contrato diz `juros_periodicos` ou `amortizacao`:

- **Saldo.** Cada lote cede a sua parte do valor pago. Principal e datas de aquisição não mudam, então o lucro e o IR estimado caem junto com o saldo.
- **TWR diário.** O pagamento sai do saldo e entra como provento, uma vez só. O retorno acumulado do papel é igual ao do mesmo contrato sem pagamento. Antes, o lançamento bloqueava o mês (`unsupported_flow`).
- **Série mensal.** O mês do pagamento fecha com o saldo menor e a renda maior. O retorno do mês fica até 0,03 ponto abaixo do contrato sem pagamento no teste, porque a fórmula mensal não rende o valor pago no resto do mês.
- **TWR da classe.** Não precisou de alteração: ele nunca considerou lançamentos de renda no saldo, então o pagamento não aparece como perda. Há teste.

Como a amortização é tratada, quando o contrato diz `amortizacao`:

- **Lançamento.** Tipo novo `Amortização`, grupo "Evento corporativo", valor em `totalBrl`. É aceito por `POST /transactions` e pelas importações (seção 16), para classe "Renda Fixa", em ticker que já tem posição e cujo contrato amortiza. Fora disso o lançamento é recusado.
- **Saldo e custo.** Cada lote devolve a sua parte do principal: saldo e custo caem pelo mesmo valor, e o ganho acumulado fica. Um resgate do mesmo valor deixa o mesmo saldo, mas entrega parte do ganho.
- **TWR diário e série mensal.** É dinheiro que sai, como um resgate: não é retorno nem provento. O retorno acumulado é igual ao do mesmo contrato sem amortização.
- **Fluxo mensal da classe.** Entra como saída.
- **Amortização maior que o principal**: o excedente é rendimento pago junto (seção 16). O valor só fica retido (`unmatched_withdrawal`) quando o pagamento passa do saldo inteiro.

O que protege o que já existe:

- Sem `payments`, com `bullet`, sem contrato, ou com contrato de outro titular ou de outro ticker, um `Rendimento` continua sendo só provento: saldo, custo, líquido e IR idênticos aos de antes. Há teste de paridade.
- Os três campos só são gravados no Firestore quando informados, e ficam fora da assinatura da tentativa quando ausentes.
- O lançamento de `Rendimento` não precisa repetir o produto nem a curva: vale o contrato sob o qual a posição foi aberta.
- O vencimento do contrato só vale para a classe "Renda Fixa".

Limites e pontos de atenção:

- **FIIs e ações.** Nada mudou: o tipo é recusado fora da renda fixa, e a regra fiscal de amortização de FII (redução de custo por unidade) não foi tocada.
- **Sem contrato que amortiza**, uma linha `Amortização` que exista no livro é ignorada no saldo e deixa o mês sem retorno nas séries (`unsupported_flow` no TWR diário), como qualquer tipo desconhecido.
- **Juros maiores que o saldo** esvaziam a posição e ela some da carteira, como já acontece com um resgate maior que o saldo.
- **RDB pelo nome** segue no trecho antigo do TWR diário; juros e amortização não valem para ele ali.
- **Um vencimento de contrato já passado** retém o saldo de uma posição que hoje aparece com valor. Só acontece em produto novo, porque nenhum produto gravado tem o campo.
- Um `Rendimento` lançado em qualquer outro ativo continua bloqueando o mês no TWR diário. Não foi alterado.

Contrato: `maturity`, `liquidity` e `payments` (texto opcional) em `CreateCustomProduct` e `CustomProduct`. Nenhuma rota nova. `Amortização` é um valor novo de `type` em `POST /transactions`, que no esquema é texto livre. A captura `contracts.runtime.json` mudou só nesses seis pontos. O OpenSpec do Flutter não foi revisado.

O que muda em números já publicados: nada, enquanto nenhum produto declarar os campos novos. Não houve leitura de produção.

## 15. Estado da fase 4 (implementada; os nomes neutros estão na seção 16)

### Marcas de banco de qualquer instituição (implementado, não commitado)

| O que mudou | Antes | Agora | Onde |
|---|---|---|---|
| Manifesto privado | Marca só para ticker `RDB-NU-*` | Qualquer ticker não vazio, do titular do arquivo | `TwrPrivateRelease` |
| TWR diário | Marca só valia no trecho do RDB | Também substitui o saldo de curva de qualquer contrato, no dia da marca, com o sinal `bank_statement` | `DailyTwr.Build` |
| Indicadores privados | Fonte fixa "Nubank" e rótulo "Nubank statement" | Emissor do contrato da posição. Ticker `RDB-NU-*` sem contrato continua "Nubank". Sem contrato e sem esse prefixo: "bank" | `OfficialMarketCollector.StatementSource` |

O motor de avaliação e a série mensal já aplicavam marcas a qualquer ticker; não mudaram.

O que não mudou:

- Os manifestos já emitidos continuam válidos: a regra nova aceita tudo o que a antiga aceitava.
- A validação da marca (titular, dia, bruto e líquido, resumo dos lançamentos, uma por ticker e dia) e a do extrato anexo não mudaram.
- **Saldos de referência do Investidor10** continuam restritos a `RDB` e `RDB-*`, e só valem no trecho do RDB.
- **Tolerância de um centavo** em histórico vindo só de extrato (`BlocksValuation`) continua restrita a `RDB-NU-*` com identificador `nubank-rdb:`. Não foi generalizada porque nada em `src` gera esses identificadores, e não há outro formato de origem para servir de regra.
- **Estimativa do CDI ainda não publicado** no trecho do RDB continua escolhida pelo identificador `nubank-rdb:`.
- Nenhum leitor de extrato bancário foi criado. A marca continua chegando só pelo manifesto privado.

O que muda em números já publicados: nada para quem só tem marcas em `RDB-NU-*`. Uma posição com contrato cadastrado em nome de outro emissor passaria a mostrar esse emissor no lugar de "Nubank"; hoje isso só é possível para ticker `RDB-NU-*` com produto cadastrado. Não foi medido na sua carteira.

Testes: `TwrPrivateReleaseTests.AStatementOfAnyBankMarksItsOwnPaper`, `DailyTwrContractTests.ABankStatementReplacesTheCurveValueOfAnyContract` e as conferências de `StatementSource` em `OfficialIndicatorTests`.

### Nomes neutros: o problema

Os nomes com `rdb` no contrato publicado são de dois tipos, e nenhum dos dois é só troca de texto. A solução adotada está na seção 16.

| Tipo | Nomes | O que impede a troca simples |
|---|---|---|
| Campos e valores de escopo | `deferredRdb`, `rdbSource`, `portfolio_ex_rdb`, `portfolio_including_rdb` | Publicar um nome neutro ao lado muda o conteúdo do relatório de retornos, e com isso a revisão (`returns.revision`) de todos os livros na próxima reconciliação. O Flutter precisa passar a ler o nome novo antes de o antigo sair |
| Sinais em dicionário | `rdb_deferred`, `rdb_curve`, `rdb_gross_cdi`, `rdb_excess_redemption` | Só o trecho antigo do RDB os emite. O caminho de contrato já publica os equivalentes neutros (`contract_curve`, `curve_conflict`, `curve_excess_redemption`). Eles somem quando o RDB passar pelo caminho de contrato, o que muda números (decisão A) |

Decisão pendente: o resto da A (RDB pela curva como os demais).

## 16. O que completou as fases 3 e 4 (implementado)

### Importação de `Amortização`

A regra do lançamento manual foi para um lugar só (`AmortizationRule`) e vale nos três caminhos: `POST /transactions`, importação da carteira e importação em lote. A linha precisa ser de "Renda Fixa", com valor positivo, em ticker com compra ou aporte não cancelado e contrato que amortiza. A compra pode vir no mesmo arquivo, em qualquer ordem. Uma linha recusada recusa o arquivo inteiro, com o número da linha.

A importação por IA (`GeminiAiService`) não oferece o tipo: ela rotularia amortização de FII, que a regra recusa.

### IR e IOF do que o contrato paga

Cada pagamento de um contrato com `juros_periodicos` ou `amortizacao` gera um registro em `fixedIncome.payments`: valor pago, principal, rendimento, alíquota média, IR, IOF e líquido estimados.

- **O que é rendimento.** Um `Rendimento` é rendimento por inteiro. Uma `Amortização` devolve primeiro o principal, que não é tributado; só o que passa do principal ainda devido é rendimento pago junto. Quem recebe os dois no mesmo dia deve lançar cada parte com o seu tipo.
- **Alíquota.** Cada lote paga pela idade que tem no dia do pagamento, contada da aquisição. O IOF (dias 1 a 29) sai antes do IR. `taxRegime` e `iof` do contrato valem como no resgate.
- **Base legal.** O art. 46 da IN RFB 1.585/2015 prevê a retenção no pagamento do rendimento periódico, com a alíquota contada da aplicação ou aquisição (§§ 4º e 5º), e a base líquida de IOF (§ 1º). Leitura feita em [cópia não oficial](https://www.normaslegais.com.br/legislacao/instrucao-normativa-1585-2015.htm). Ela não traz regra própria para amortização: a ordem "principal primeiro" é interpretação deste desenho.
- **O imposto do saldo** continua sendo só o do rendimento que resta. O do pagamento fica no registro do pagamento e não é somado a ele.

### Relatório fiscal e conferência

- As linhas de `Rendimento` e de `Amortização` desses contratos levam a estimativa em `payment` e no texto. O principal devolvido não entra como rendimento.
- O papel deixa de aparecer como "Histórico insuficiente" só por ter amortização ou por não ter quantidade. A situação diz se o principal voltou em parte ou por inteiro.
- Um pagamento lançado sem contrato é ligado ao único contrato do ticker, quando esse contrato paga ao longo do prazo.
- A conferência com o informe aceita, para esses contratos, valor lançado bruto ou líquido, e amortização que traz rendimento.
- É estimativa para conferência. O informe da fonte pagadora continua prevalecendo.

### Aviso de liquidez

`GET /portfolio` devolve `liquidityNotices` quando há posição que ainda não pode ser resgatada: `ticker`, `contractId`, `reason` (`maturity`, só no vencimento; `grace_period`, a partir de uma data) e `redeemableFrom`. É calculado no dia da leitura, com dados já lidos, e não é gravado: some sozinho quando a data chega. Nenhuma leitura ou venda é bloqueada, e não há aviso sobre venda antecipada já lançada.

### Nomes neutros

| Nome antigo (mantido) | Nome neutro ao lado |
|---|---|
| `dailyTwr.rdbSource` | `dailyTwr.fixedIncomeSource` |
| `scope` em `dailyTwr`, `managementScope` e `primaryManagement` | `neutralScope` |
| mês de `managementScope`: `deferredRdb` | `deferredFixedIncome` |
| `estimate` das métricas de risco | `neutralEstimate` |
| `portfolio_ex_rdb` | `portfolio_ex_deferred_fixed_income` |
| `portfolio_including_rdb` | `portfolio_including_fixed_income` |
| `daily_twr_with_rdb` | `daily_twr` |

Os sinais em dicionário (`rdb_deferred`, `rdb_curve`, `rdb_gross_cdi`, `rdb_excess_redemption`) continuam com a chave antiga apenas. Uma segunda chave faria quem soma os contadores contar duas vezes. A tradução vai em `returns.neutralSignals`.

**A revisão dos retornos não muda.** Os nomes neutros repetem um valor já publicado e ficam fora do cálculo de `returns.revision`. Um teste fixa a revisão capturada no código anterior.

### O que muda em números já publicados

Nada para carteira sem contrato com `juros_periodicos` ou `amortizacao`. Com um deles:

- a revisão dos retornos só muda se houver amortização acima do principal, que antes retinha o valor da posição e agora é aceita;
- um papel com o principal todo devolvido fica com custo zero e sai da carteira quando não resta saldo;
- o relatório fiscal muda como descrito acima.

Não houve leitura de produção, então o efeito em carteiras reais não foi medido.

### Contrato

A captura `contracts.runtime.json` só ganhou itens: os esquemas `LiquidityNotice` e `FixedIncomePayment`, `liquidityNotices` na carteira, `payments` em `FixedIncomeLedger` e os nomes neutros. Nenhuma rota, política ou campo existente mudou. O relatório fiscal não tem esquema na captura, então `payment` não aparece nela. O OpenSpec e a cópia do contrato no Flutter não foram revisados e precisam ser sincronizados.

### Limites

- Os valores lançados são tratados como brutos. Juros lançados pelo líquido deixam o saldo alto e o IR estimado baixo.
- Quem comprou o papel entre dois pagamentos (mercado secundário) não tem o ajuste de custo do § 6º do art. 46.
- A retenção lida de extrato bancário só se liga a `Venda`; não substitui a estimativa de um pagamento.
- Um contrato que paga ao longo do prazo e teve venda sem quantidade continua como "Histórico insuficiente" no relatório.
- O aviso de liquidez não está em `GET /portfolio/positions`.
- RDB pelo nome segue no trecho antigo do TWR diário (decisão A).

### Reversão

Reverter o PR basta. Não há migração. Posições gravadas depois da publicação podem levar o campo `payments` em `fixedIncome`, que o código anterior ignora. Lançamentos `Amortização` já importados continuam no livro e seguem a regra da fase 3.
