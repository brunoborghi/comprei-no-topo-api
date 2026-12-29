# market-data-pipeline Specification

## Purpose

Define como os documentos de Fundos.NET, CVM e RI são coletados e revisados antes de virar dado publicado.

## Requirements

### Requirement: Operação das fontes oficiais
A coleta de Fundos.NET, CVM e RI SHALL preservar a última versão íntegra, identificar mudanças e bloquear promoção automática.

#### Scenario: Índice incompleto ou indisponível
- **WHEN** Índice incompleto ou indisponível
- **THEN** o ciclo falha e preserva a versão anterior

#### Scenario: Documentos novos, alterados ou cancelados
- **WHEN** Documentos novos, alterados ou cancelados
- **THEN** o manifesto identifica mudanças e exige aprovação pelo hash
