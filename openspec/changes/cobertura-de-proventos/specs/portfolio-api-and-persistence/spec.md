## ADDED Requirements

### Requirement: Cobertura de proventos por ativo
O livro de proventos SHALL ser completo somente quando todo ativo que pode pagar provento e esteve em carteira tem os proventos confirmados por uma fonte. `incomeBook.gaps` SHALL listar cada ativo com falta, a classe e os motivos.

#### Scenario: Ativo que não paga provento
- **WHEN** as fontes respondem e nenhuma tem provento em dinheiro do ativo
- **THEN** o ativo não conta como falta

#### Scenario: Ativo fora da cobertura
- **WHEN** a BRAPI não cobre o ativo e a B3 recusa a consulta
- **THEN** o livro fica incompleto e o ativo aparece com o motivo `not_covered`

#### Scenario: Arquivo de proventos que concorda com a fonte
- **WHEN** o ativo está no arquivo de proventos e a fonte confirma os mesmos proventos
- **THEN** o ativo não conta como falta
- **AND** a série mensal confirmada mantém a própria regra de cobertura

#### Scenario: Provento do arquivo sem confirmação
- **WHEN** o arquivo tem um provento que a fonte não confirma e o ativo estava em carteira na data de direito
- **THEN** o ativo aparece com o motivo `unconfirmed_distribution`

#### Scenario: Data de direito ausente
- **WHEN** a fonte não informa a data de direito
- **THEN** o ativo só aparece, com o motivo `missing_record_date`, se a quantidade mudou até cinco dias antes ou depois da data ex

#### Scenario: Recebimento cancelado
- **WHEN** o extrato tem um recebimento cancelado
- **THEN** ele não é somado e não conta como falta

#### Scenario: Lista de direitos cortada
- **WHEN** há mais de 500 direitos e nenhum ativo tem falta
- **THEN** o livro é completo, com 500 direitos na lista e o total em `rightsTotal`
- **AND** a renda de 12 meses só é completa se o corte não alcança a janela

### Requirement: Motivos da cobertura de proventos
Os motivos de `incomeBook.gaps` SHALL vir de um conjunto fechado e SHALL NOT ser escritos em log com o ativo de uma carteira. Um livro gravado antes desta regra SHALL ser lido com `gaps` nulo.

#### Scenario: Conjunto de motivos
- **WHEN** um ativo tem falta
- **THEN** cada motivo é `source_unavailable`, `not_covered`, `invalid_event`, `unconfirmed_distribution`, `missing_record_date`, `missing_payment`, `missing_fx`, `review`, `receipt_mismatch` ou `invalid_receipt`

#### Scenario: Livro completo
- **WHEN** nenhum ativo tem falta
- **THEN** `complete` é verdadeiro e `gaps` é uma lista vazia
