## ADDED Requirements

### Requirement: CDI mensal ao lado do retorno
A API SHALL publicar em cada mês da série de retornos o CDI composto dos dias úteis do período e SHALL dizer em `cdiState` quando ele é estimado ou ainda não existe.

#### Scenario: Taxa ainda não publicada
- **WHEN** faltam taxas só em dias úteis posteriores à última publicada, a até sete dias corridos dela
- **THEN** repetir a última taxa nesses dias e marcar o mês com `carried_cdi`
- **AND** manter a qualidade do retorno do ativo, da classe e da carteira

#### Scenario: Buraco na série
- **WHEN** falta a taxa de um dia útil anterior à última publicada, ou a mais de sete dias corridos dela
- **THEN** deixar o CDI do mês sem valor e sem `cdiState`

#### Scenario: Mês sem dia útil decorrido
- **WHEN** nenhum dia útil do período passou até a data do relatório
- **THEN** deixar o mês sem valor, com `no_business_day`
- **AND** preservar o CDI e os acumulados dos meses anteriores

#### Scenario: Mês da primeira compra
- **WHEN** a primeira compra do ativo não foi no primeiro dia do mês
- **THEN** compor o CDI do dia da compra até o fim do mês ou a data do relatório
- **AND** usar na classe e na carteira a compra mais antiga entre os ativos

#### Scenario: Mês completo
- **WHEN** todas as taxas estão publicadas e a série já existia no primeiro dia do mês
- **THEN** o CDI do mês é o composto de todos os dias úteis, sem `cdiState`

#### Scenario: Índice de Sharpe
- **WHEN** o risco é calculado
- **THEN** usar o mês da primeira compra com o CDI desde a compra
- **AND** deixar de fora o mês com `carried_cdi` até a taxa ser publicada

## MODIFIED Requirements

### Requirement: Leitura gerencial por indicador
A API SHALL publicar cada indicador utilizável com sua qualidade, independentemente da paridade com uma plataforma externa. Estimativas gerenciais SHALL preservar o histórico e os critérios fiscais.

#### Scenario: Atraso na publicação dos índices
- **WHEN** o último CDI está disponível há até sete dias corridos e falta a taxa de um dia útil posterior
- **THEN** identificar a estimativa gerencial e distinguir datas ausentes de produtos afetados
- **AND** manter a série diária observada do índice sem preenchimento artificial
- **AND** marcar com `cdiState` o CDI mensal que usa a taxa repetida

#### Scenario: Duas fontes de pagamentos ou conversões
- **WHEN** a referência privada corresponde ao titular e ao histórico
- **THEN** comparar pagamentos na janela sem duplicar recebimentos e aplicar somente pares de conversão explícitos e válidos no cenário diário
- **AND** preservar as movimentações originais e o livro oficial
