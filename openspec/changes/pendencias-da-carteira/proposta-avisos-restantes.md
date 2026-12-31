# Proposta: os três avisos que restam em todos os meses

Estado: **aguardando decisão do titular**. Nada aqui está implementado. Se aprovada, a regra entra em `design.md` (D2.3), no spec delta e em `tasks.md`, com teste de aceite antes do código.

## Situação

Depois da tarefa 2.7, os 11 meses conferidos (02 a 12/2026) continuam `estimated`. Três códigos aparecem em todos eles: `investidor10_payments`, `rdb_gross_cdi` e um que o app mostra como "Outros dados do cálculo". Pelo código, este último é provavelmente `monthly_quote`.

Critério usado: um código fica em `estimates` só se o retorno do mês puder mudar quando o dado que falta chegar. Se ele só diz de onde veio o dado, vai para `evidence`.

## Recomendação

| Código | O que diz hoje | Proposta |
|---|---|---|
| `investidor10_payments` | O retorno do mês usa os pagamentos do arquivo importado | `evidence` no mês em que arquivo e carteira concordam; `estimates` no mês com diferença |
| `monthly_quote` | Algum dia do mês ficou sem cota da previdência | `evidence` com as cotas de fechamento do mês e do mês anterior; `estimates` se faltar uma |
| `rdb_gross_cdi` | O saldo do RDB vem da curva do CDI, sem imposto | Continua em `estimates`, menos para o RDB com saldo do extrato no fim do mês e no fim do mês anterior |

### 1. `investidor10_payments`

O código entra em todo mês dentro do período do arquivo, sem olhar o resultado da comparação. Com tudo casado, são duas fontes dizendo o mesmo, dentro da tolerância de D2.2. Isso é confirmação.

- **`evidence`:** `referenceOnly`, `bookOnly` e `differentAmount` iguais a zero, ou mês sem pagamento nos dois lados.
- **`estimates`:** qualquer um dos três acima de zero. O valor passa a ser a soma deles, e não mais 1.

O retorno continua usando os pagamentos do arquivo. Só muda onde o código aparece.

### 2. `monthly_quote`

O plano publica uma cota por mês, no último dia. O cálculo diário carrega a cota anterior nos outros dias, então o código entra em todo mês com posição. Com as duas cotas de fechamento, o retorno do plano no mês é exato, como já verifica `PlanQuoteTests`.

- **`evidence`:** cota publicada para o fim do mês e para o fim do mês anterior. No mês da primeira contribuição, basta a do próprio mês.
- **`estimates`:** falta uma das duas. É o caso do mês corrente e do mês cuja cota ainda não saiu.

Resta um efeito no retorno da carteira quando há aporte ou resgate em outro ativo no meio do mês, porque o plano entra com a cota antiga. Conta feita à parte, com a cota subindo em linha reta: plano com 10% da carteira, cota de +1% e aporte de 10% dão diferença de 0,0045 ponto percentual. Com 30%, +3% e 20%, a diferença sobe para 0,075 ponto, já visível em duas casas. O dado que a eliminaria não existe, porque o plano não publica cota diária.

### 3. `rdb_gross_cdi`

Este é uma aproximação de verdade. A curva é um cenário bruto, e os resgates são tratados como brutos. Um resgate lançado pelo valor líquido deixa saldo a mais e muda o retorno dos meses seguintes. A própria tela tem hoje um item "Resgate maior que o saldo registrado".

- **Sai de `estimates`:** o RDB com `bank_statement` no último dia do mês e no último dia do mês anterior. No mês da primeira aplicação, basta o do fim do mês.
- **Continua:** todos os outros, um por RDB por mês, como em D2.3.
- **Mesma regra para `contract_curve`**, que hoje conta por dia. Passa a contar um por papel por mês.

Não foi verificado se os extratos importados cobrem fins de mês. Sem isso, os 3 a 5 RDBs por mês continuam marcados.

## Efeito esperado

**Nenhum dos 11 meses conferidos viraria `verified`, mesmo com as três mudanças e todos os RDBs com extrato.** Sobra pelo menos um motivo em cada um:

| Mês de 2026 | O que ainda sobraria |
|---|---|
| 02 | última cotação disponível |
| 03 | um pagamento só no arquivo |
| 04 | última cotação disponível, conversão pela PTAX |
| 05, 06 | conversão pela PTAX |
| 07 | um ativo com `known_payments_only` |
| 08 | um pagamento só na carteira |
| 09 | última cotação disponível, um ativo com `known_payments_only` |
| 10 | um pagamento com valor diferente, conversão pela PTAX, arredondamento na saída, um ativo com `known_payments_only` |
| 11 | três diferenças nos pagamentos, conversão pela PTAX, custo no lugar de preço |
| 12 | vários, com CDI e cotações ainda por publicar |

O ganho é outro: o detalhe do mês passa a listar só o que ainda pode mudar o número, e cada linha vira algo a resolver. Janeiro e os meses antes de 2026 não foram abertos.

## Alternativas descartadas

- **Tirar os três de `estimates` sem condição.** Esconderia diferença real com o arquivo, cota que falta e o erro da curva do RDB.
- **Marcar `verified` por relevância**, por exemplo com menos de 1% do saldo aproximado. Exige medir o efeito de cada aviso no retorno e escolher um limite. Vale voltar a isso só se `verified` for um objetivo em si.

## Impacto

- **API:** `DailyTwr.cs`. Retornos, saldos e livro de proventos não mudam.
- **Contrato:** nenhum campo novo. `investidor10_payments`, `monthly_quote` e `rdb_gross_cdi` podem faltar em `estimates`. Os dois primeiros passam a poder vir em `evidence`. O valor de `investidor10_payments` em `estimates` deixa de ser sempre 1.
- **App:** precisa de texto para `monthly_quote`, já previsto em `previdencia-renda-fixa-e-sinais-twr`, e de mostrar `evidence` separado de `estimates`.
- **Testes que mudam:** `DailyTwrTests.ReferenceOnlyReplacesDailyIncomeAndLeavesOfficialScopeUnchanged` continua valendo, porque o caso tem valor diferente. `PlanQuoteTests` espera `monthly_quote` em `estimates` num mês com as duas cotas e muda. `NeutralNamesTests` precisa ser conferido.
- **Reversão:** reverter o commit e reconciliar.

## Decisão pedida

1. Aprovar as três regras juntas (recomendado).
2. Aprovar só `investidor10_payments` e `monthly_quote`, e deixar o RDB como está.
3. Não mudar.
