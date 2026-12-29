# domestic-reconciliation Specification

## Purpose

Define como cada parcela de provento nacional é ligada ao instrumento, à posição e à data de pagamento, com proveniência.

## Requirements

### Requirement: Reconciliação nacional
O reconciliador SHALL vincular cada parcela por instrumento, natureza, posição e data de pagamento com proveniência.

#### Scenario: Há parcelas simultâneas
- **WHEN** Há parcelas simultâneas
- **THEN** a chave inclui identificação oficial da parcela e impede associação por valor aproximado

#### Scenario: O comunicado retifica a remuneração
- **WHEN** O comunicado retifica a remuneração
- **THEN** a revisão preserva o original e recalcula apenas os períodos afetados
