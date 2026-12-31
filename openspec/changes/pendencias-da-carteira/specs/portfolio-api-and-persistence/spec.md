# Spec Delta: portfolio-api-and-persistence

## ADDED Requirements

### Requirement: Parcelas de mesmo valor são direitos distintos
O livro de proventos MUST manter um direito para cada parcela de um provento, mesmo quando duas parcelas têm a mesma data ex e o mesmo valor por unidade e só diferem na data de pagamento.

#### Scenario: Duas parcelas iguais
- **GIVEN** um provento anunciado em duas parcelas de mesmo valor, com a mesma data ex e datas de pagamento em meses diferentes
- **WHEN** a carteira é reconciliada
- **THEN** o livro traz dois direitos pagos, um em cada mês

#### Scenario: Histórico salvo com o identificador antigo
- **GIVEN** um histórico salvo com a primeira parcela no identificador sem data de pagamento
- **WHEN** uma coleta nova traz as duas parcelas
- **THEN** o livro traz dois direitos, sem repetir a primeira

### Requirement: Provento pelo valor pago na época
O valor por unidade de um provento MUST ser o pago na data, e não o valor dividido por desdobramento ou bonificação posterior. A reposição MUST ser aplicada uma única vez por evento de quantidade.

#### Scenario: Bonificação posterior ao provento
- **GIVEN** um provento cuja fonte divide o valor por uma bonificação posterior
- **WHEN** a carteira é reconciliada
- **THEN** o direito usa a quantidade da época e o valor pago na época

#### Scenario: Bonificação presente em duas fontes
- **GIVEN** a mesma bonificação informada pela fonte de proventos e pelo feed de mercado
- **WHEN** a carteira é reconciliada
- **THEN** o valor é reposto uma única vez

### Requirement: Data de pagamento por evidência
Um direito sem data de pagamento na fonte MUST receber a data do catálogo de evidências ou, na falta dela, a de um pagamento do arquivo importado do titular, com o código de estimativa correspondente. O valor do direito MUST continuar sendo o calculado pela quantidade e pelo valor por unidade.

#### Scenario: Evento em dólar com evidência
- **GIVEN** um dividendo em dólar sem data de pagamento na fonte e com evidência documentada do mesmo evento
- **WHEN** a carteira é reconciliada
- **THEN** o direito fica pago na data da evidência, com o código `payment_date_evidence`

#### Scenario: Evento confirmado só pelo arquivo importado
- **GIVEN** um provento sem data de pagamento e sem evidência, com um pagamento do mesmo ativo no arquivo importado até 90 dias depois da data ex
- **WHEN** a carteira é reconciliada
- **THEN** o direito recebe a data do arquivo, com o código `reference_payment_date`, e mantém o valor calculado

#### Scenario: Sem nenhuma das fontes
- **GIVEN** um provento sem data de pagamento, sem evidência e sem pagamento no arquivo importado
- **WHEN** a carteira é reconciliada
- **THEN** o direito continua em `missing_payment`

### Requirement: Direitos não resolvidos do histórico inteiro
A resposta da carteira MUST trazer em `incomeBook.unresolved` os direitos não resolvidos de todo o histórico e em `incomeBook.rightsTotal` a quantidade de direitos antes do corte de `rights`.

#### Scenario: Histórico maior que o corte
- **GIVEN** uma carteira com mais de 500 direitos e um direito não resolvido mais antigo que o corte
- **WHEN** a carteira é lida
- **THEN** o direito antigo aparece em `incomeBook.unresolved` e `rightsTotal` é maior que 500

### Requirement: Estimativa só onde há aproximação
Os mapas `estimates` MUST conter apenas códigos de aproximação. Dia sem pregão, o dia corrente sem fechamento e evidência documental MUST NOT rebaixar a qualidade de um mês.

#### Scenario: Fim de semana
- **GIVEN** um mês em que todo dia de pregão tem preço
- **WHEN** o retorno diário é calculado
- **THEN** o mês não traz `carried_price`

#### Scenario: Mês sem aproximação
- **GIVEN** um mês sem nenhum código de estimativa e sem bloqueio
- **WHEN** o retorno diário é calculado
- **THEN** a qualidade do mês é `verified`

#### Scenario: Provento isento
- **GIVEN** um rendimento com alíquota estimada de 0%
- **WHEN** o resumo gerencial é calculado
- **THEN** o mês não traz o código `tax`

#### Scenario: Saldo do extrato
- **GIVEN** um RDB com saldo vindo do extrato bancário
- **WHEN** o retorno diário é calculado
- **THEN** `bank_statement` aparece em `evidence`, e não em `estimates`

#### Scenario: Proventos conhecidos
- **GIVEN** um mês em que os ativos em carteira têm coleta de proventos sem falha e nenhum direito não resolvido
- **WHEN** o retorno diário é calculado
- **THEN** o mês não traz `known_payments_only`

#### Scenario: Arquivo de proventos que concorda com a fonte
- **GIVEN** um ativo cuja fonte respondeu e cujas linhas no arquivo de proventos são iguais aos eventos da fonte, ou só completam a data de pagamento
- **WHEN** o retorno diário é calculado
- **THEN** nenhum mês traz `known_payments_only` por causa desse ativo

#### Scenario: Provento que só o arquivo tem
- **GIVEN** um ativo cuja fonte respondeu e uma linha do arquivo de proventos que a fonte não tem ou traz com outro valor
- **WHEN** o retorno diário é calculado
- **THEN** só o mês do pagamento dessa linha traz `known_payments_only`, e só se havia posição na data de registro

#### Scenario: Arquivo importado que concorda com o livro
- **GIVEN** um mês dentro do período do arquivo importado, com todos os pagamentos casados
- **WHEN** o retorno diário é calculado
- **THEN** `investidor10_payments` aparece em `evidence`, e não em `estimates`

#### Scenario: Arquivo importado com diferença
- **GIVEN** um mês com um pagamento de valor diferente e um pagamento só no livro
- **WHEN** o retorno diário é calculado
- **THEN** `investidor10_payments` aparece em `estimates` com o valor 2

#### Scenario: Cotas de fechamento da previdência
- **GIVEN** um plano com a cota do fim do mês e a do fim do mês anterior
- **WHEN** o retorno diário é calculado
- **THEN** `monthly_quote` aparece em `evidence`, e não em `estimates`

#### Scenario: Cota de fechamento que falta
- **GIVEN** um plano sem a cota do fim de um mês
- **WHEN** o retorno diário é calculado
- **THEN** `monthly_quote` aparece em `estimates` nesse mês e no seguinte

#### Scenario: Renda fixa entre dois extratos
- **GIVEN** um papel de renda fixa com saldo do extrato no fim do mês e no fim do mês anterior
- **WHEN** o retorno diário é calculado
- **THEN** o papel não conta em `rdb_gross_cdi` nem em `contract_curve` nesse mês

#### Scenario: Última PTAX
- **GIVEN** uma série da PTAX carregada até a véspera e nenhuma conversão recente na carteira
- **WHEN** o retorno diário é calculado
- **THEN** `lastPtaxDate` é a véspera

### Requirement: Cobertura de proventos por ativo
A falta de cobertura de proventos MUST bloquear só o ativo afetado. A data de registro MUST ser exigida só de evento com data ex dentro de um período com posição, e MUST NOT ser exigida quando a data de pagamento veio de evidência ou do arquivo importado.

#### Scenario: Coleta em falha de um ativo
- **GIVEN** dois ativos em carteira e a coleta de proventos em falha em um deles
- **WHEN** as séries de retorno são calculadas
- **THEN** só o ativo afetado traz `income_coverage`

#### Scenario: Evento fora do período com posição
- **GIVEN** um evento sem data de registro com data ex anterior à primeira compra
- **WHEN** as séries de retorno são calculadas
- **THEN** o evento não bloqueia o ativo

### Requirement: Comparação de proventos com tolerância
A comparação entre o arquivo importado e o livro MUST casar pagamentos do mesmo ativo dentro de 5 dias corridos e com tolerância de valor do maior entre R$ 0,05 e 2% em reais, e de 5% em dólar.

#### Scenario: Crédito um dia depois
- **GIVEN** um pagamento no livro e o mesmo pagamento no arquivo com a data do dia seguinte
- **WHEN** a comparação é feita
- **THEN** o par conta como `matched`

#### Scenario: Valor diferente
- **GIVEN** um pagamento no arquivo com valor 10% maior que o do livro, na mesma data
- **WHEN** a comparação é feita
- **THEN** o par conta como `differentAmount`
