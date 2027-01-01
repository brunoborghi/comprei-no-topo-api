# Delta: portfolio-api-and-persistence

## ADDED Requirements

### Requirement: Virada do ano na coleta oficial
Sem anos no pedido, a coleta oficial SHALL ler o ano corrente e também o anterior, em janeiro no COTAHIST e de janeiro a março na CVM e no PTAX. Um arquivo do ano corrente ainda não publicado SHALL aparecer em `partitions` sem ir para `pending` até 09/01 no COTAHIST e até o fim de fevereiro na CVM. Toda outra falha SHALL continuar em `pending`.

#### Scenario: Arquivo do ano novo ainda não publicado
- **GIVEN** a coleta de 2 de janeiro, sem anos no pedido
- **WHEN** o arquivo do ano corrente responde `404` e o do ano anterior é lido
- **THEN** a partição do ano corrente traz `status` `not_published`, e `pending` fica vazio
- **AND** os dados do ano anterior são gravados

#### Scenario: Prazo vencido
- **GIVEN** a coleta de 10 de janeiro
- **WHEN** o COTAHIST do ano corrente responde `404`
- **THEN** `pending` traz `cotahist/{ano}`

#### Scenario: Outra falha dentro do prazo
- **GIVEN** a coleta de 2 de janeiro
- **WHEN** o arquivo do ano corrente responde `503`, ou o do ano anterior responde `404`
- **THEN** o ano dessa falha vai para `pending`

#### Scenario: CVM sem informes dos fundos pedidos
- **GIVEN** a coleta de fevereiro, com o arquivo do ano corrente já publicado
- **WHEN** ele ainda não traz nenhum dos fundos pedidos
- **THEN** a partição traz `status` `no_reports`, e `pending` não recebe a CVM do ano corrente
