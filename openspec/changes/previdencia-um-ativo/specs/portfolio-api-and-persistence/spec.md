# Delta: portfolio-api-and-persistence

## ADDED Requirements

### Requirement: Um plano de previdência é um ativo
A API SHALL gravar o extrato de um plano cujos perfis compartilham um ticker como um único ativo, e SHALL registrar a troca de perfil como uma alteração da quantidade de cotas, sem valor em reais.

#### Scenario: Extrato com troca de perfil
- **GIVEN** um extrato com contribuições em dois perfis e uma troca entre eles
- **WHEN** o titular importa o extrato
- **THEN** todos os lançamentos e cotas usam o mesmo ticker e não há lançamento de `Conversão`
- **AND** a quantidade, o saldo e o custo do ativo são os do extrato
- **AND** a rentabilidade do ativo é a das cotas desde a primeira contribuição, através dos dois perfis

#### Scenario: Mês da troca
- **WHEN** a competência traz o perfil antigo e o novo
- **THEN** o mês rende pela cota do perfil antigo, o mês seguinte pela do novo, e a troca não gera retorno

#### Scenario: Livro gravado com um ativo por perfil
- **GIVEN** lançamentos do plano gravados no formato anterior
- **WHEN** o titular pede a prévia ou a importação
- **THEN** a resposta traz `stale_rows` e nada é gravado
