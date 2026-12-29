# dividend-coverage Specification

## Purpose

Define como a cobertura histórica de proventos de fundos imobiliários é comprovada por ISIN e por intervalo.

## Requirements

### Requirement: Cobertura histórica de FIIs
Cada intervalo SHALL separar cobertura documental, continuidade e comprovação financeira por ISIN.

#### Scenario: Há XML ausente ou revisão pendente
- **WHEN** Há XML ausente ou revisão pendente
- **THEN** a cobertura permanece bloqueada

#### Scenario: O intervalo contém meses sem crédito
- **WHEN** O intervalo contém meses sem crédito
- **THEN** somente uma declaração explícita pode comprovar ausência de distribuição
